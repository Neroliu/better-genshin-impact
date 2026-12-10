using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using BetterGenshinImpact;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.Core.Plugins.Pluggables;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.I18n;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.Headless.CdpCloud;
using BetterGenshinImpact.Headless.Runtime;
using BetterGenshinImpact.Headless.Server;
using BetterGenshinImpact.HeadlessCompat;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Infrastructure.Cache;
using BetterGenshinImpact.Infrastructure.Network;
using BetterGenshinImpact.Infrastructure.Network.Download;
using BetterGenshinImpact.Infrastructure.Storage;
using BetterGenshinImpact.Infrastructure.Temp;
using BetterGenshinImpact.Pulonia.Executors;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.ExternalAccess;
using BetterGenshinImpact.Service.ExternalAccess.Logging;
using BetterGenshinImpact.Service.ExternalAccess.Mcp;
using BetterGenshinImpact.Service.I18n;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notifier;
using BetterGenshinImpact.ViewModel.Pages;
using LazyCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Serilog;
using Serilog.Events;

// 1. 解析命令行与环境变量（对齐 okww / ok-nte / m7a / CloudGameManager 参数约定）
var host = Environment.GetEnvironmentVariable("BGI_HOST") ?? "0.0.0.0";
var port = int.TryParse(Environment.GetEnvironmentVariable("BGI_PORT"), out var envPort) ? envPort : 5078;
var dataDir = Environment.GetEnvironmentVariable("BGI_DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data");
var logsDir = Environment.GetEnvironmentVariable("BGI_LOGS_DIR") ?? string.Empty;
var noScheduler = string.Equals(Environment.GetEnvironmentVariable("BGI_NO_SCHEDULER"), "true", StringComparison.OrdinalIgnoreCase);

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--host" when i + 1 < args.Length:
            host = args[++i];
            break;
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
            port = p;
            i++;
            break;
        case "--data-dir" when i + 1 < args.Length:
            dataDir = args[++i];
            break;
        case "--logs-dir" when i + 1 < args.Length:
            logsDir = args[++i];
            break;
        case "--token" when i + 1 < args.Length:
            Environment.SetEnvironmentVariable("BGI_ACCESS_TOKEN", args[++i]);
            break;
        case "--no-scheduler":
            noScheduler = true;
            break;
    }
}

dataDir = Path.GetFullPath(dataDir);
Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(Path.Combine(dataDir, "User"));
Directory.CreateDirectory(Path.Combine(dataDir, "Data"));
var effectiveLogDir = string.IsNullOrWhiteSpace(logsDir) ? Path.Combine(dataDir, "log") : Path.GetFullPath(logsDir);
Directory.CreateDirectory(effectiveLogDir);

// 将默认 User/ 模板文件在首次启动时补全到可写 dataDir/User
SeedDefaultUserFiles(Path.Combine(AppContext.BaseDirectory, "User"), Path.Combine(dataDir, "User"));

Global.StartUpPath = AppContext.BaseDirectory;
Global.DataPath = dataDir;

// 2. 初始化日志中心（Console + 滚动文件 + SSE HeadlessLogHub + ExternalLogHub）
var headlessLogHub = new HeadlessLogHub(2000);
var externalLogHub = new ExternalLogHub();
var instanceIdentity = $"Headless:P{Environment.ProcessId}";

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Warning)
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        Path.Combine(effectiveLogDir, "better-genshin-impact.log"),
        outputTemplate: "[{Timestamp:HH:mm:ss.fff}] [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14)
    .WriteTo.Sink(headlessLogHub, LogEventLevel.Debug)
    .WriteTo.Sink(new ExternalLogSink(externalLogHub, instanceIdentity), LogEventLevel.Information)
    .CreateLogger();

// 3. 构建 ASP.NET Core + BetterGI 无头 DI 容器
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = Array.Empty<string>(),
    ContentRootPath = AppContext.BaseDirectory,
    EnvironmentName = Environments.Production
});

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(Log.Logger, dispose: false);
builder.WebHost.ConfigureKestrel(options =>
{
    if (IPAddress.TryParse(host, out var ip))
    {
        options.Listen(ip, port);
    }
    else
    {
        options.ListenAnyIP(port);
    }
});

var services = builder.Services;
services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});
services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

// BetterGI 核心配置与网络
var configService = new ConfigService();
services.AddSingleton<IConfigService>(configService);
var allConfig = configService.Get();
// 无头 Linux 环境固定强制使用 ONNX CPU 推理，避免 DirectML/Ncnn 探测失败
allConfig.HardwareAccelerationConfig ??= new();
allConfig.HardwareAccelerationConfig.InferenceDevice = InferenceDeviceType.Cpu;
allConfig.HardwareAccelerationConfig.Ncnn ??= new();
allConfig.HardwareAccelerationConfig.Ncnn.UseOcr = false;
allConfig.HardwareAccelerationConfig.Ncnn.UseYolo = false;
services.AddSingleton(allConfig);

var appWebProxy = new AppWebProxy(allConfig.NetworkConfig, HttpClient.DefaultProxy);
HttpClient.DefaultProxy = appWebProxy;
services.AddBgiHttpClients(appWebProxy);

// 推理与 OCR
var inferenceStartupStatus = InferenceRuntimeService.PrepareStartup(allConfig.HardwareAccelerationConfig, true);
services.AddSingleton(inferenceStartupStatus);
var onnxRuntimeLoader = new OnnxRuntimeLoader(allConfig.HardwareAccelerationConfig, AppContext.BaseDirectory);
services.AddSingleton(onnxRuntimeLoader);
services.AddSingleton<IOnnxRuntimeSelection>(onnxRuntimeLoader);
services.AddSingleton<IInferenceDeviceDiscovery, InferenceDeviceDiscovery>();
services.AddSingleton<BgiOnnxFactory>();
services.AddTransient(sp => sp.GetRequiredService<BgiOnnxFactory>().ForCurrentRuntime());
services.AddSingleton<OcrFactory>();

// 语言与缓存基础设施
services.AddSingleton(GameTextService.Instance);
I18nService.Instance.ChangeLanguage("zh-Hans");
services.AddSingleton(I18nService.Instance);
services.AddSingleton(InstanceBootstrap.Current);
services.AddSingleton<InstanceService>();
services.AddSingleton(TimeProvider.System);
services.AddSingleton<IServerTimeProvider, ServerTimeProvider>();
services.AddMemoryCache();
services.AddSingleton<IAppCache, CachingService>();
services.AddSingleton(sp => new TempFileService($"headless-{Environment.ProcessId}", sp.GetRequiredService<ILogger<TempFileService>>()));
services.AddSingleton<ITempFileService>(sp => sp.GetRequiredService<TempFileService>());
services.AddSingleton(sp => new DownloadService(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.Download),
    AppPaths.Downloads,
    sp.GetRequiredService<ILogger<DownloadService>>()));
services.AddSingleton<IDownloadService>(sp => sp.GetRequiredService<DownloadService>());
services.AddSingleton(sp => new FileCache(AppPaths.FileCache, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<FileCache>>()));
services.AddSingleton<IFileCache>(sp => sp.GetRequiredService<FileCache>());

// 无头遮罩、运行时与任务系统
services.AddSingleton<IMaskWindowDrawingBoard, NoOpMaskWindowDrawingBoard>();
services.AddSingleton<IMaskWindowHost, NoOpMaskWindowHost>();
services.AddSingleton<IMaskWindowMapState, NoOpMaskWindowMapState>();
services.AddSingleton<WindowsNotificationSuppressionService>();
services.AddSingleton<OverlayMetricsService>();
services.AddSingleton<TaskStopService>();
services.AddSingleton<TaskTriggerDispatcher>();
services.AddSingleton<GameScreenshotService>();
services.AddSingleton<TaskSettingsPageViewModel>();

// 云原神 CDP 浏览器与运行环境提供者
var settingsStore = new HeadlessSettingsStore(dataDir);
services.AddSingleton(settingsStore);
services.AddSingleton(headlessLogHub);
services.AddSingleton(externalLogHub);
services.AddSingleton<CdpBrowserSession>();
services.AddSingleton<CloudGenshinLoginService>();
services.AddSingleton<RemoteOperatorService>();
services.AddSingleton<IGameRuntimeProvider>(sp => new CdpRuntimeProvider(
    sp.GetRequiredService<CdpBrowserSession>(),
    sp.GetRequiredService<CloudGenshinLoginService>(),
    sp.GetRequiredService<IMaskWindowDrawingBoard>(),
    sp.GetRequiredService<IMaskWindowMapState>(),
    sp.GetRequiredService<ILogger<CdpRuntimeProvider>>(),
    dataDir));
services.AddSingleton<GameRuntimeService>();

// 可插拔能力、独立任务与 Pulonia 编排
allConfig.PluginConfig ??= new();
var pluggables = new PluggableRegistry(new[] { typeof(App).Assembly }, allConfig.PluginConfig);
services.AddSingleton(pluggables);
pluggables.RegisterProxies(services);
services.AddSingleton(_ => new SoloTaskRegistry(new[] { typeof(App).Assembly }));
services.AddSingleton<SoloTaskExecutionService>();
services.AddSingleton<IScriptService, ScriptService>();
services.AddSingleton<NotifierManager>();
services.AddSingleton<NotificationService>();
services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());

services.AddSingleton<PuloniaTaskStore>();
services.AddSingleton<IPuloniaInstanceKeyProvider>(sp =>
    PuloniaInstanceKeyProvider.FromContext(sp.GetRequiredService<InstanceBootstrap>().Context));
services.AddSingleton<IPuloniaAccountService, PuloniaAccountService>();
services.AddSingleton<PuloniaTaskBuilder>();
services.AddSingleton<PuloniaCSharpTaskRegistry>();
services.AddSingleton<PuloniaGameTaskCoordinator>();
services.AddSingleton<IPuloniaTaskExecutor, PuloniaCSharpTaskExecutor>();
services.AddSingleton<IPuloniaTaskExecutor, PuloniaShellTaskExecutor>();
services.AddSingleton<IPuloniaTaskExecutor, PuloniaPathingTaskExecutor>();
services.AddSingleton<IPuloniaTaskExecutor, PuloniaJavaScriptTaskExecutor>();
services.AddSingleton<IPuloniaTaskExecutor, PuloniaSoloTaskExecutor>();
services.AddSingleton<PuloniaTaskResourceCatalog>();
services.AddSingleton(_ => BetterGenshinImpact.Core.Script.Repositories.ScriptRepositoryStore.Shared);
services.AddSingleton<IPuloniaTaskService>(sp => new PuloniaTaskService(
    sp.GetRequiredService<PuloniaTaskStore>(),
    sp.GetRequiredService<PuloniaTaskBuilder>(),
    sp.GetServices<IPuloniaTaskExecutor>(),
    sp.GetRequiredService<PuloniaGameTaskCoordinator>(),
    sp.GetRequiredService<TaskStopService>(),
    sp.GetRequiredService<TimeProvider>(),
    accountSwitcher: null,
    sp.GetRequiredService<ILogger<PuloniaTaskService>>(),
    sp.GetRequiredService<IPuloniaAccountService>()));

// 原生 ExternalAccess 能力 + MCP + HeadlessRuntime
services.AddSingleton<IBgiExternalCapabilityService, BgiExternalCapabilityService>();
services.AddSingleton<ExternalLogWebSocketHandler>();
services.AddSingleton(sp => new HeadlessRuntime(
    dataDir,
    sp.GetRequiredService<HeadlessSettingsStore>(),
    sp.GetRequiredService<HeadlessLogHub>(),
    sp.GetRequiredService<CdpBrowserSession>(),
    sp.GetRequiredService<CloudGenshinLoginService>(),
    sp.GetRequiredService<RemoteOperatorService>(),
    sp.GetRequiredService<IConfigService>(),
    sp.GetRequiredService<SoloTaskRegistry>(),
    sp.GetRequiredService<SoloTaskExecutionService>(),
    sp.GetRequiredService<IPuloniaTaskService>(),
    sp.GetRequiredService<PuloniaTaskStore>(),
    sp.GetRequiredService<GameRuntimeService>(),
    sp.GetRequiredService<TaskStopService>(),
    sp.GetRequiredService<NotificationService>(),
    sp.GetRequiredService<ILogger<HeadlessRuntime>>()));

services.AddHostedService(sp => new HeadlessScheduler(
    sp.GetRequiredService<HeadlessSettingsStore>(),
    (taskId, accountTag) =>
    {
        sp.GetRequiredService<HeadlessRuntime>().StartTasks(new[] { taskId }, accountTag, exitBrowserAfter: true);
        return Task.CompletedTask;
    },
    sp.GetRequiredService<ILogger<HeadlessScheduler>>(),
    disabled: noScheduler));

services.AddMcpServer()
    .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools<BgiMcpTools>();

var app = builder.Build();
App.InitializeServices(app.Services);
ServerTimeHelper.Initialize(app.Services.GetRequiredService<IServerTimeProvider>());
CultureInfo.CurrentUICulture = new CultureInfo("zh-Hans");

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

var headlessRuntime = app.Services.GetRequiredService<HeadlessRuntime>();
var capabilityService = app.Services.GetRequiredService<IBgiExternalCapabilityService>();
HeadlessApiEndpoints.MapAll(app, headlessRuntime, capabilityService);
app.Map("/ws/v1/logs", app.Services.GetRequiredService<ExternalLogWebSocketHandler>().HandleAsync);
app.MapMcp("/mcp");

Log.Information("BetterGI Headless Server 启动监听 http://{Host}:{Port} (dataDir={DataDir}, cdp={CdpMode})",
    host, port, dataDir, headlessRuntime.BrowserSession.IsSharedCdpMode ? headlessRuntime.BrowserSession.ActiveCdpUrl : "standalone");

await app.RunAsync().ConfigureAwait(false);

static void SeedDefaultUserFiles(string srcUserDir, string dstUserDir)
{
    if (!Directory.Exists(srcUserDir)) return;
    if (Path.GetFullPath(srcUserDir).Equals(Path.GetFullPath(dstUserDir), StringComparison.OrdinalIgnoreCase)) return;

    foreach (var srcFile in Directory.GetFiles(srcUserDir, "*", SearchOption.AllDirectories))
    {
        var rel = Path.GetRelativePath(srcUserDir, srcFile);
        var dstFile = Path.Combine(dstUserDir, rel);
        if (File.Exists(dstFile)) continue;
        Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
        File.Copy(srcFile, dstFile, overwrite: false);
    }
}
