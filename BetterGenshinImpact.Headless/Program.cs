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
using BetterGenshinImpact.GameTask.ResinPlan;
using BetterGenshinImpact.GameTask.ResinPlan.Calendar;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.Headless.CdpCloud;
using BetterGenshinImpact.Headless.NativeCloud;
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
using BetterGenshinImpact.Service.AccountRecords;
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
var selfTest = false;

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
        case "--self-test":
            selfTest = true;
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
Global.LogsPath = effectiveLogDir;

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
services.AddSingleton<IInferenceBenchmarkLeaseProvider>(sp => new InferenceBenchmarkCoordinator(
    BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore,
    () => sp.GetRequiredService<TaskTriggerDispatcher>().PauseForInference()));
services.AddSingleton<InferenceModelDiagnostics>();
services.AddSingleton<IInferenceModelDiagnostics>(sp => sp.GetRequiredService<InferenceModelDiagnostics>());
services.AddSingleton<InferenceRuntimeService>();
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

// 云原神 CDP 浏览器与运行环境提供者（支持 task / login 双共享浏览器池隔离）
var settingsStore = new HeadlessSettingsStore(dataDir);
services.AddSingleton(settingsStore);
services.AddSingleton(headlessLogHub);
services.AddSingleton(externalLogHub);
services.AddSingleton(sp => new CdpBrowserSession(
    sp.GetRequiredService<ILogger<CdpBrowserSession>>(),
    CdpBrowserSession.ResolveConfiguredCdpUrl,
    "task"));
services.AddSingleton<CloudGenshinLoginService>();
services.AddSingleton<LoginBrowserHolder>();
services.AddSingleton<RemoteOperatorService>();
services.AddSingleton<MihoyoGenshinCloudHttpClient>();
services.AddSingleton(sp => new CdpRuntimeProvider(
    sp.GetRequiredService<CdpBrowserSession>(),
    sp.GetRequiredService<CloudGenshinLoginService>(),
    sp.GetRequiredService<IMaskWindowDrawingBoard>(),
    sp.GetRequiredService<IMaskWindowMapState>(),
    sp.GetRequiredService<ILogger<CdpRuntimeProvider>>(),
    dataDir));
services.AddSingleton(sp => new NativeRuntimeProvider(
    sp.GetRequiredService<CdpRuntimeProvider>(),
    sp.GetRequiredService<MihoyoGenshinCloudHttpClient>(),
    sp.GetRequiredService<IMaskWindowDrawingBoard>(),
    sp.GetRequiredService<IMaskWindowMapState>(),
    sp.GetRequiredService<ILogger<NativeRuntimeProvider>>(),
    dataDir));
services.AddSingleton<IGameRuntimeProvider>(sp => sp.GetRequiredService<NativeRuntimeProvider>());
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
services.AddSingleton<InventoryCatalog>();
services.AddSingleton<InventoryStore>();
services.AddSingleton<ResinEventCalendarService>();
services.AddSingleton<ResinPlanClock>();
services.AddSingleton<IPuloniaInstanceKeyProvider>(sp =>
    PuloniaInstanceKeyProvider.FromContext(sp.GetRequiredService<InstanceBootstrap>().Context));
services.AddSingleton<IPuloniaAccountService, PuloniaAccountService>();
services.AddSingleton<PuloniaTaskBuilder>();
services.AddSingleton<PuloniaGameTaskCoordinator>();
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
    sp.GetRequiredService<LoginBrowserHolder>(),
    sp.GetRequiredService<RemoteOperatorService>(),
    sp.GetRequiredService<IConfigService>(),
    sp.GetRequiredService<SoloTaskRegistry>(),
    sp.GetRequiredService<SoloTaskExecutionService>(),
    sp.GetRequiredService<IPuloniaTaskService>(),
    sp.GetRequiredService<PuloniaTaskStore>(),
    sp.GetRequiredService<GameRuntimeService>(),
    sp.GetRequiredService<TaskStopService>(),
    sp.GetRequiredService<NotificationService>(),
    sp.GetRequiredService<ILogger<HeadlessRuntime>>(),
    sp.GetRequiredService<NativeRuntimeProvider>()));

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

var inferenceRuntime = app.Services.GetRequiredService<InferenceRuntimeService>();
await inferenceRuntime.InitializeAsync().ConfigureAwait(false);

if (selfTest)
{
    RunSelfTest(app.Services);
    await inferenceRuntime.StopAsync().ConfigureAwait(false);
    return;
}

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

var headlessRuntime = app.Services.GetRequiredService<HeadlessRuntime>();
var capabilityService = app.Services.GetRequiredService<IBgiExternalCapabilityService>();
HeadlessApiEndpoints.MapAll(app, headlessRuntime, capabilityService);
app.Map("/ws/v1/logs", app.Services.GetRequiredService<ExternalLogWebSocketHandler>().HandleAsync);
app.MapMcp("/mcp");

Log.Information("BetterGI Headless Server 启动监听 http://{Host}:{Port} (dataDir={DataDir}, logsDir={LogsDir}, transport={TransportMode}, nativeSidecar={NativeSidecar}, cdp={CdpMode}, loginCdp={LoginCdpMode})",
    host, port, dataDir, effectiveLogDir,
    NativeRuntimeProvider.ResolveTransportMode(),
    NativeRuntimeProvider.ResolveSidecarUrl() ?? "disabled",
    CdpBrowserSession.ResolveConfiguredCdpUrl() ?? "standalone",
    CdpBrowserSession.ResolveConfiguredLoginCdpUrl() ?? "shared-with-task");

try
{
    await app.RunAsync().ConfigureAwait(false);
}
finally
{
    try { await inferenceRuntime.StopAsync().ConfigureAwait(false); } catch { }
}

static void RunSelfTest(IServiceProvider sp)
{
    // 1. OpenCV native library load + ImEncode/ImDecode + QRCodeDetector + SIFT + SURF + CvDnn
    using var mat = new OpenCvSharp.Mat(64, 64, OpenCvSharp.MatType.CV_8UC3, new OpenCvSharp.Scalar(32, 64, 128));
    var png = mat.ImEncode(".png");
    using var decoded = OpenCvSharp.Cv2.ImDecode(png, OpenCvSharp.ImreadModes.Color);
    if (decoded.Empty() || decoded.Width != 64 || decoded.Height != 64)
        throw new InvalidOperationException("OpenCV ImDecode self-test failed");
    using (var qr = new OpenCvSharp.QRCodeDetector())
    {
        _ = qr.DetectAndDecode(decoded, out _);
    }
    using (var sift = OpenCvSharp.Features2D.SIFT.Create())
    {
        _ = sift.Detect(decoded);
    }
    using (var surf = OpenCvSharp.XFeatures2D.SURF.Create(100, 4, 3, false, true))
    {
        _ = surf.Detect(decoded);
    }
    using (var blob = OpenCvSharp.Dnn.CvDnn.BlobFromImage(decoded, 1.0 / 255.0))
    {
        if (blob.Empty()) throw new InvalidOperationException("OpenCV CvDnn.BlobFromImage self-test failed");
    }

    // 2. ONNX InferenceRuntimeService + BgiOnnxFactory + OcrFactory DI resolution
    var inferenceRuntime = sp.GetRequiredService<InferenceRuntimeService>();
    if (!inferenceRuntime.IsReady)
        throw new InvalidOperationException("InferenceRuntimeService is not ready");
    var onnxFactory = sp.GetRequiredService<BgiOnnxFactory>();
    var sessionFactory = sp.GetRequiredService<BgiOnnxSessionFactory>();
    var ocrFactory = sp.GetRequiredService<OcrFactory>();
    _ = onnxFactory;
    _ = sessionFactory.Runtime;
    _ = ocrFactory.ActiveModelName;

    // 3. HeadlessRuntime config read/write round-trip (System.Text.Json) & log path check
    var runtime = sp.GetRequiredService<HeadlessRuntime>();
    var cfg = runtime.ReadConfig("config", maskSecrets: true);
    if (cfg is not System.Text.Json.Nodes.JsonObject cfgObj || cfgObj["autoDomainConfig"] is null)
        throw new InvalidOperationException("ReadConfig(\"config\") missing camelCase autoDomainConfig");
    var logPath = Global.Absolute(@"log\selftest.txt");
    if (!Path.GetFullPath(logPath).StartsWith(Path.GetFullPath(Global.LogsPath!), StringComparison.Ordinal))
        throw new InvalidOperationException($"Global.Absolute(log) did not redirect to LogsPath: {logPath}");

    // 4. Dual-browser login CDP URL resolution & SanitizeAccountTag self-check
    if (CdpBrowserSession.SanitizeAccountTag("user..1") != "user_1"
        || CdpBrowserSession.SanitizeAccountTag("a中文b") != "a_b"
        || CdpBrowserSession.SanitizeAccountTag("___") != "default")
        throw new InvalidOperationException("CdpBrowserSession.SanitizeAccountTag self-test failed");

    var origBgiLogin = Environment.GetEnvironmentVariable("BGI_LOGIN_CDP_URL");
    var origCgmLogin = Environment.GetEnvironmentVariable("CGM_LOGIN_BROWSER_CDP_URL");
    var origBgiTask = Environment.GetEnvironmentVariable("BGI_CDP_URL");
    try
    {
        Environment.SetEnvironmentVariable("BGI_CDP_URL", "http://127.0.0.1:9222");
        Environment.SetEnvironmentVariable("CGM_LOGIN_BROWSER_CDP_URL", "http://127.0.0.1:9223");
        Environment.SetEnvironmentVariable("BGI_LOGIN_CDP_URL", "");
        if (CdpBrowserSession.ResolveConfiguredLoginCdpUrl() is not null || CdpBrowserSession.HasDedicatedLoginCdpUrl())
            throw new InvalidOperationException("Explicit empty BGI_LOGIN_CDP_URL must disable login CDP without falling through");

        Environment.SetEnvironmentVariable("BGI_LOGIN_CDP_URL", null);
        if (CdpBrowserSession.ResolveConfiguredLoginCdpUrl() != "http://127.0.0.1:9223" || !CdpBrowserSession.HasDedicatedLoginCdpUrl())
            throw new InvalidOperationException("CGM_LOGIN_BROWSER_CDP_URL fallback self-test failed");

        Environment.SetEnvironmentVariable("BGI_LOGIN_CDP_URL", "http://127.0.0.1:9222/");
        if (CdpBrowserSession.HasDedicatedLoginCdpUrl())
            throw new InvalidOperationException("Same task/login CDP URL must not allocate dedicated login session");

        Environment.SetEnvironmentVariable("BGI_LOGIN_CDP_URL", "http://127.0.0.1:9229/");
        if (CdpBrowserSession.ResolveConfiguredLoginCdpUrl() != "http://127.0.0.1:9229" || !CdpBrowserSession.HasDedicatedLoginCdpUrl())
            throw new InvalidOperationException("BGI_LOGIN_CDP_URL override self-test failed");
    }
    finally
    {
        Environment.SetEnvironmentVariable("BGI_LOGIN_CDP_URL", origBgiLogin);
        Environment.SetEnvironmentVariable("CGM_LOGIN_BROWSER_CDP_URL", origCgmLogin);
        Environment.SetEnvironmentVariable("BGI_CDP_URL", origBgiTask);
    }

    // 5. Unified CloudQuotaInfo parser + zero-false-positive + snake_case JSON self-check
    var qPass = CloudQuotaInfo.ParseFromText("畅玩卡 剩余18天\n免费时长 120分钟\n米云币 5分钟");
    if (!qPass.Supported || !qPass.Checked || qPass.HasPass != true || qPass.PassDaysLeft != 18
        || qPass.RemainingMinutes != 125 || qPass.FreeMinutes != 120 || qPass.PaidMinutes != 5
        || qPass.RemainingText != "2小时5分钟" || qPass.CanPlay != true || qPass.Exhausted)
        throw new InvalidOperationException("CloudQuotaInfo active pass self-test failed");

    var qPassZero = CloudQuotaInfo.ParseFromText("畅玩卡 剩余3天\n免费时长 0分钟\n米云币 0分钟");
    if (qPassZero.HasPass != true || qPassZero.Exhausted || qPassZero.CanPlay != true)
        throw new InvalidOperationException("CloudQuotaInfo pass with 0/0 must not be exhausted");

    var qZero = CloudQuotaInfo.ParseFromText("畅玩卡 未开通\n免费时长 0分钟\n米云币 0分钟");
    if (!qZero.Checked || qZero.HasPass != false || qZero.RemainingMinutes != 0 || !qZero.Exhausted || qZero.CanPlay != false)
        throw new InvalidOperationException("CloudQuotaInfo zero playtime self-test failed");

    var qEmpty = CloudQuotaInfo.ParseFromText(string.Empty);
    if (qEmpty.Checked || qEmpty.Exhausted || qEmpty.HasPass is not null)
        throw new InvalidOperationException("CloudQuotaInfo empty text must stay unchecked & non-exhausted");

    var qPartial = CloudQuotaInfo.ParseFromText("畅玩卡 未开通\n免费时长 0分钟");
    if (qPartial.Exhausted || qPartial.RemainingMinutes is not null)
        throw new InvalidOperationException("CloudQuotaInfo partial text must not falsely set exhausted");

    var qDlg = CloudQuotaInfo.ParseFromText(string.Empty, dialogText: "温馨提示：米云币时长不足，无法消耗免费时长");
    if (!qDlg.Checked || !qDlg.Exhausted || qDlg.CanPlay != false)
        throw new InvalidOperationException("CloudQuotaInfo explicit zero-duration dialog self-test failed");

    var serialized = JsonSerializer.Serialize(qPass, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    foreach (var expectedKey in new[]
    {
        "\"supported\"", "\"checked\"", "\"has_pass\"", "\"pass_name\"", "\"pass_days_left\"",
        "\"pass_expire_text\"", "\"remaining_minutes\"", "\"free_minutes\"", "\"paid_minutes\"",
        "\"remaining_text\"", "\"can_play\"", "\"exhausted\"", "\"raw_summary\""
    })
    {
        if (!serialized.Contains(expectedKey, StringComparison.Ordinal))
            throw new InvalidOperationException($"CloudQuotaInfo JSON missing expected snake_case key {expectedKey}: {serialized}");
    }

    var taskStatus = runtime.GetTaskStatus();
    if (!taskStatus.ContainsKey("cloud_quota") || !taskStatus.ContainsKey("last_result"))
        throw new InvalidOperationException("HeadlessRuntime.GetTaskStatus missing cloud_quota or last_result");

    // 6. Session-cookie persistence & SPA auth-hydration state machine self-checks (:9223 -> :9222 survival)
    if (!CdpBrowserSession.IsMihoyoCookieDomain(".mihoyo.com")
        || !CdpBrowserSession.IsMihoyoCookieDomain("ys.mihoyo.com")
        || !CdpBrowserSession.IsMihoyoCookieDomain(".miyoushe.com")
        || !CdpBrowserSession.IsMihoyoCookieDomain("api-cloudgame.mihoyo.com")
        || CdpBrowserSession.IsMihoyoCookieDomain("evilmihoyo.com")
        || CdpBrowserSession.IsMihoyoCookieDomain("example.com"))
        throw new InvalidOperationException("CdpBrowserSession.IsMihoyoCookieDomain self-test failed");

    var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var targetExp = nowUnix + 30L * 86400;
    var sampleCookies = System.Text.Json.Nodes.JsonNode.Parse("""
        [
          {"name":"cookie_token_v2","value":"v2_tok","domain":".mihoyo.com","path":"/","expires":-1,"session":true,"httpOnly":true,"secure":true,"sameSite":"None"},
          {"name":"cg_session","value":"abc","domain":"ys.mihoyo.com","path":"/cloud","expires":0,"session":true,"httpOnly":false,"secure":true,"sameSite":"Lax"},
          {"name":"__Host-sid","value":"host_val","domain":"ys.mihoyo.com","path":"/","expires":-1,"session":true,"httpOnly":true,"secure":true},
          {"name":"already_persistent","value":"keep","domain":".mihoyo.com","path":"/","expires":1999999999,"session":false,"httpOnly":true,"secure":true},
          {"name":"empty_sentinel","value":"","domain":".mihoyo.com","path":"/","expires":-1,"session":true,"httpOnly":false,"secure":true},
          {"name":"other_site","value":"x","domain":".example.com","path":"/","expires":-1,"session":true,"httpOnly":false,"secure":true}
        ]
        """) as System.Text.Json.Nodes.JsonArray;
    var (promoted, promotedNames) = CdpBrowserSession.BuildSessionCookiePromotionPayloads(sampleCookies, nowUnix, targetExp);
    if (promoted.Count != 3 || !promotedNames.Contains("cookie_token_v2") || !promotedNames.Contains("cg_session") || !promotedNames.Contains("__Host-sid"))
        throw new InvalidOperationException($"Session cookie promotion self-test count/names mismatch: count={promoted.Count}, names={string.Join(",", promotedNames)}");
    var domainCookie = promoted[0]!.AsObject();
    if (domainCookie["domain"]?.GetValue<string>() != ".mihoyo.com" || domainCookie["url"] is not null || domainCookie["expires"]?.GetValue<long>() != targetExp)
        throw new InvalidOperationException("Domain session cookie promotion payload invalid");
    var hostCookie = promoted[1]!.AsObject();
    if (hostCookie["domain"] is not null || hostCookie["url"]?.GetValue<string>() != "https://ys.mihoyo.com/cloud")
        throw new InvalidOperationException("Host-only session cookie promotion must use url without domain");
    var hostPrefixCookie = promoted[2]!.AsObject();
    if (hostPrefixCookie["domain"] is not null || hostPrefixCookie["url"]?.GetValue<string>() != "https://ys.mihoyo.com/" || hostPrefixCookie["path"]?.GetValue<string>() != "/" || hostPrefixCookie["secure"]?.GetValue<bool>() != true)
        throw new InvalidOperationException("__Host- session cookie promotion payload invalid");
    if (!CdpBrowserSession.HasMihoyoAuthCookieInArray(sampleCookies, nowUnix))
        throw new InvalidOperationException("HasMihoyoAuthCookieInArray failed to detect miHoYo session auth cookie");
    var expiredOnly = System.Text.Json.Nodes.JsonNode.Parse("""
        [{"name":"cookie_token_v2","value":"old","domain":".mihoyo.com","path":"/","expires":1000,"session":false}]
        """) as System.Text.Json.Nodes.JsonArray;
    if (CdpBrowserSession.HasMihoyoAuthCookieInArray(expiredOnly, nowUnix))
        throw new InvalidOperationException("HasMihoyoAuthCookieInArray must ignore expired persistent cookies");

    var tracker = new EnterGameHydrationTracker(waitTimeoutMs: 120_000);
    if (tracker.Evaluate("lobby", loggedIn: false, elapsedSinceNavMs: 500) != EnterGameHydrationAction.WaitHydration)
        throw new InvalidOperationException("Unhydrated lobby must wait during hydration grace window");
    if (tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 1_000) != EnterGameHydrationAction.WaitHydration)
        throw new InvalidOperationException("Single transient login iframe must not abort immediately");
    if (tracker.Evaluate("signed_in_lobby", loggedIn: true, elapsedSinceNavMs: 2_000) != EnterGameHydrationAction.ClickEnter || tracker.ConsecutiveLoginCount != 0)
        throw new InvalidOperationException("Hydrated signed_in_lobby must immediately proceed and reset login streak");
    if (tracker.Evaluate("lobby", loggedIn: false, elapsedSinceNavMs: 9_000) != EnterGameHydrationAction.ClickEnter)
        throw new InvalidOperationException("Unhydrated lobby past grace window must allow one probe click");
    tracker.MarkUnhydratedLobbyClicked();
    if (tracker.Evaluate("lobby", loggedIn: false, elapsedSinceNavMs: 11_000) != EnterGameHydrationAction.WaitHydration)
        throw new InvalidOperationException("Unhydrated lobby must not spam-click after first probe click");
    if (tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 7_000) != EnterGameHydrationAction.WaitHydration
        || tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 9_000) != EnterGameHydrationAction.WaitHydration
        || tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 11_000) != EnterGameHydrationAction.CheckAuthCookiesForLogin)
        throw new InvalidOperationException("Confirmed login state must request auth-cookie check before abort");
    tracker.MarkReloaded();
    if (tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 1_000) != EnterGameHydrationAction.WaitHydration
        || tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 4_000) != EnterGameHydrationAction.WaitHydration
        || tracker.Evaluate("login", loggedIn: false, elapsedSinceNavMs: 6_500) != EnterGameHydrationAction.AbortLoginRequired)
        throw new InvalidOperationException("Post-reload confirmed login state must abort with LOGIN_REQUIRED");

    // 7. Task catalog + Chinese structured fields schema + zero [object Object] + round-trip self-checks
    static bool ContainsCjk(string? s)
        => !string.IsNullOrWhiteSpace(s) && s.Any(ch => ch is >= '\u4e00' and <= '\u9fff');

    var taskCatalog = runtime.ListTasks() as System.Collections.Generic.Dictionary<string, object?>
                      ?? throw new InvalidOperationException("ListTasks did not return dictionary");
    var listedTasks = taskCatalog["tasks"] as System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object?>>
                      ?? throw new InvalidOperationException("ListTasks missing tasks list");
    foreach (var requiredId in new[] { "one_dragon", "claim_daily_rewards" })
    {
        var item = listedTasks.FirstOrDefault(t => string.Equals(t["id"]?.ToString(), requiredId, StringComparison.Ordinal))
                   ?? throw new InvalidOperationException($"ListTasks missing {requiredId}");
        if (!ContainsCjk(item["name"]?.ToString()) || !ContainsCjk(item["description"]?.ToString()))
            throw new InvalidOperationException($"ListTasks entry {requiredId} missing Chinese name/description");
    }

    var auditedTaskIds = new[]
    {
        "one_dragon", "one_dragon:默认配置", "claim_daily_rewards", "craft_condensed_resin", "serenitea_pot_rewards",
        "auto_domain", "auto_fight", "auto_boss", "auto_ley_line_outcrop", "auto_stygian_onslaught",
        "auto_wood", "auto_fishing", "auto_artifact_salvage", "auto_genius_invokation", "auto_cook"
    };
    foreach (var tid in auditedTaskIds)
    {
        var taskCfg = runtime.GetTaskConfig(tid);
        if (!ContainsCjk(taskCfg["name"]?.GetValue<string>()))
            throw new InvalidOperationException($"GetTaskConfig({tid}) missing Chinese task name");
        if (taskCfg["config"] is not System.Text.Json.Nodes.JsonObject cfgMap)
            throw new InvalidOperationException($"GetTaskConfig({tid}) missing config object");
        if (taskCfg["fields"] is not System.Text.Json.Nodes.JsonArray fieldsArr || fieldsArr.Count == 0)
            throw new InvalidOperationException($"GetTaskConfig({tid}) returned empty fields array");

        foreach (var node in fieldsArr)
        {
            var fObj = node as System.Text.Json.Nodes.JsonObject
                       ?? throw new InvalidOperationException($"GetTaskConfig({tid}) has non-object field");
            var fKey = fObj["key"]?.GetValue<string>() ?? string.Empty;
            var fLabel = fObj["label"]?.GetValue<string>() ?? string.Empty;
            var fKind = fObj["kind"]?.GetValue<string>() ?? string.Empty;
            var fType = fObj["type"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(fKey) || !ContainsCjk(fLabel))
                throw new InvalidOperationException($"GetTaskConfig({tid}) field '{fKey}' missing Chinese label: '{fLabel}'");
            if (string.IsNullOrWhiteSpace(fKind) || fKind != fType)
                throw new InvalidOperationException($"GetTaskConfig({tid}) field '{fKey}' invalid kind/type: '{fKind}'/'{fType}'");
            if (!cfgMap.ContainsKey(fKey))
                throw new InvalidOperationException($"GetTaskConfig({tid}) config missing field key '{fKey}'");

            if (fObj["options"] is System.Text.Json.Nodes.JsonArray optsArr)
            {
                var optLabels = fObj["option_labels"] as System.Text.Json.Nodes.JsonObject
                                ?? throw new InvalidOperationException($"GetTaskConfig({tid}) field '{fKey}' missing option_labels");
                foreach (var opt in optsArr)
                {
                    if (opt is not System.Text.Json.Nodes.JsonValue optVal)
                        throw new InvalidOperationException($"GetTaskConfig({tid}) field '{fKey}' has non-primitive option (would render [object Object])");
                    var optKey = optVal.TryGetValue<string>(out var os) ? os : optVal.ToJsonString();
                    if (!optLabels.TryGetPropertyValue(optKey, out var lblNode) || !ContainsCjk(lblNode?.GetValue<string>()))
                        throw new InvalidOperationException($"GetTaskConfig({tid}) field '{fKey}' option '{optKey}' missing Chinese option_label");
                }
            }

            if (fKey is "targetItems" or "defaultCharacterCardRects" && fKind != "json")
                throw new InvalidOperationException($"GetTaskConfig({tid}) object-array field '{fKey}' must use kind='json', got '{fKind}'");
            if (fObj["value"] is System.Text.Json.Nodes.JsonArray valArr
                && valArr.Any(el => el is System.Text.Json.Nodes.JsonObject or System.Text.Json.Nodes.JsonArray)
                && fKind != "json")
                throw new InvalidOperationException($"GetTaskConfig({tid}) nested object array '{fKey}' must use kind='json'");
        }
    }

    // Round-trip: claim_daily_rewards
    var origDaily = runtime.GetTaskConfig("claim_daily_rewards")["config"]!.AsObject().DeepClone().AsObject();
    try
    {
        var updatedDaily = runtime.UpdateTaskConfig("claim_daily_rewards", new System.Text.Json.Nodes.JsonObject
        {
            ["country"] = "枫丹",
            ["party_name"] = "好感测试队"
        });
        if (updatedDaily["config"]?["country"]?.GetValue<string>() != "枫丹"
            || updatedDaily["config"]?["party_name"]?.GetValue<string>() != "好感测试队")
            throw new InvalidOperationException("claim_daily_rewards UpdateTaskConfig round-trip failed");
    }
    finally
    {
        runtime.UpdateTaskConfig("claim_daily_rewards", origDaily);
    }

    // Round-trip: one_dragon:<name> (isolated temp config file cleaned up afterward)
    var tmpOdName = "__selftest_od_tmp";
    var tmpOdPath = OneDragonFlowConfigStore.GetFilePath(tmpOdName);
    try
    {
        var updatedOd = runtime.UpdateTaskConfig($"one_dragon:{tmpOdName}", new System.Text.Json.Nodes.JsonObject
        {
            ["CraftingBenchCountry"] = "蒙德",
            ["EnabledTasks"] = new System.Text.Json.Nodes.JsonArray("领取邮件", "领取每日奖励"),
            ["SecretTreasureObjects"] = new System.Text.Json.Nodes.JsonArray("须臾树脂", "星期一")
        });
        var odCfgObj = updatedOd["config"]!.AsObject();
        if (odCfgObj["CraftingBenchCountry"]?.GetValue<string>() != "蒙德")
            throw new InvalidOperationException("one_dragon CraftingBenchCountry round-trip failed");
        var stOut = odCfgObj["SecretTreasureObjects"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        if (stOut.Length != 2 || stOut[0] != "星期一" || stOut[1] != "须臾树脂")
            throw new InvalidOperationException($"one_dragon SecretTreasureObjects schedule ordering failed: {string.Join(",", stOut)}");
        var loadedFlow = OneDragonFlowConfigStore.Load(tmpOdName)
                         ?? throw new InvalidOperationException("OneDragonFlowConfigStore.Load failed on saved temp config");
        var (_, enabledAfter) = HeadlessTaskConfigSchema.ExtractOneDragonTasks(loadedFlow);
        if (enabledAfter.Count != 2 || !enabledAfter.Contains("领取邮件") || !enabledAfter.Contains("领取每日奖励"))
            throw new InvalidOperationException($"one_dragon EnabledTasks round-trip mismatch: {string.Join(",", enabledAfter)}");
    }
    finally
    {
        try { if (File.Exists(tmpOdPath)) File.Delete(tmpOdPath); } catch { }
    }

    // 8. CloudGenshinLoginService QR iframe parsing, viewport coordinates, data-URL decoding & borderless QR DecodeQrUrl self-checks
    var sampleFrameTree = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "frameTree": {
            "frame": { "id": "MAIN_FRAME", "name": "", "url": "https://ys.mihoyo.com/cloud/" },
            "childFrames": [
              { "frame": { "id": "OTHER_FRAME", "name": "ads", "url": "https://example.com/widget" } },
              {
                "frame": {
                  "id": "LOGIN_FRAME_42",
                  "name": "mihoyo-login-platform-iframe",
                  "url": "https://user.mihoyo.com/login-platform/index.html?theme=ys#/login/captcha"
                }
              }
            ]
          }
        }
        """);
    if (CloudGenshinLoginService.FindLoginFrameIdFromFrameTree(sampleFrameTree) != "LOGIN_FRAME_42")
        throw new InvalidOperationException("FindLoginFrameIdFromFrameTree failed to locate mihoyo-login-platform-iframe");

    var urlOnlyFrameTree = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "frameTree": {
            "frame": { "id": "MAIN", "url": "https://ys.mihoyo.com/cloud/" },
            "childFrames": [
              { "frame": { "id": "PASSPORT_99", "name": "", "url": "https://passport.mihoyo.com/login" } }
            ]
          }
        }
        """);
    if (CloudGenshinLoginService.FindLoginFrameIdFromFrameTree(urlOnlyFrameTree) != "PASSPORT_99")
        throw new InvalidOperationException("FindLoginFrameIdFromFrameTree failed on URL-matched login iframe");

    var clickCenter = CloudGenshinLoginService.ComputeViewportClickCenter((0, 0, 1920, 1080), (748, 307, 32, 32));
    if (clickCenter is null || Math.Abs(clickCenter.Value.X - 764) > 0.01 || Math.Abs(clickCenter.Value.Y - 323) > 0.01)
        throw new InvalidOperationException($"ComputeViewportClickCenter returned unexpected point: {clickCenter}");

    var clipRect = CloudGenshinLoginService.ComputeViewportClipRect((10, 20, 1920, 1080), (880, 452, 160, 160));
    if (clipRect is null || Math.Abs(clipRect.Value.X - 890) > 0.01 || Math.Abs(clipRect.Value.Y - 472) > 0.01
        || Math.Abs(clipRect.Value.Width - 160) > 0.01 || Math.Abs(clipRect.Value.Height - 160) > 0.01)
        throw new InvalidOperationException($"ComputeViewportClipRect returned unexpected rect: {clipRect}");

    const string testQrPayload = "https://user.mihoyo.com/login-platform/mobile.html?expire=1797831104&tk=selftest#/login/qr";
    // 37x37 borderless (zero quiet-zone) QR matrix encoding testQrPayload, scaled to 260x260 to mirror live img.qr-loaded
    const string borderlessQr37B64 =
        "iVBORw0KGgoAAAANSUhEUgAAACUAAAAlCAAAAADg9X/fAAABXElEQVQ4ETXBgWGEABAEIab/ojenfiCf0TItE6PllTmtNTlDa5rmlMWa0zQtRqzFymItltG0nNFiZbGm0TStNa21WJnTsjyGjExzymettdZaa621vJqfmNaaDM1PHgtrsabls9Zaa61lrbUwGZoWy2SteYRl8ljLylom1lpDc2KyFsuaE5O1JiNntaY5jZa1WHOarKFlOWvIhLUsGjFaI0PTWhNTa1osc5qWM1msrDUNmabRtKbJmtYaTR7LZFkjwjKyTNNitKZRTGuN1jQtZ7IWeYyYV5YzTaM1xHIm8xPWSMsQa5pHQ8s0ah6ZjNaylrWsRSxDExNrrWlaa1mLacQQy2NNZFlrTZbljJYzimmx1sI0YXlN84k5LZO1jIZ8ljMxMVprTTKnoWk0WWuNhizWmkYsk39rsljLxJoWa03LksVaa8LIxJoWMqe1lmV5LUymfBZrWdOIaXn8Afo/ZCm4z5AkAAAAAElFTkSuQmCC";
    using (var rawQr = OpenCvSharp.Cv2.ImDecode(Convert.FromBase64String(borderlessQr37B64), OpenCvSharp.ImreadModes.Grayscale))
    using (var scaledQr = new OpenCvSharp.Mat())
    {
        OpenCvSharp.Cv2.Resize(rawQr, scaledQr, new OpenCvSharp.Size(260, 260), 0, 0, OpenCvSharp.InterpolationFlags.Nearest);
        var borderlessQrPng = scaledQr.ImEncode(".png");
        var dataUrl = "data:image/png;base64," + Convert.ToBase64String(borderlessQrPng);
        var roundTripBytes = CloudGenshinLoginService.TryDecodeDataUrlImage(dataUrl);
        if (roundTripBytes is null || roundTripBytes.Length != borderlessQrPng.Length)
            throw new InvalidOperationException("TryDecodeDataUrlImage failed to decode base64 PNG data URL");
        if (CloudGenshinLoginService.TryDecodeDataUrlImage("https://user.mihoyo.com/logo.png") is not null)
            throw new InvalidOperationException("TryDecodeDataUrlImage must ignore non-data URLs");
        var decodedQr = CloudGenshinLoginService.DecodeQrUrl(roundTripBytes);
        if (!string.Equals(decodedQr, testQrPayload, StringComparison.Ordinal))
            throw new InvalidOperationException($"DecodeQrUrl failed on borderless QR PNG: expected '{testQrPayload}', got '{decodedQr}'");
    }

    // 9. CloudGenshinLoginService agreement modal probe parsing & click eligibility self-checks
    var mainInvokeJs = CloudGenshinLoginService.BuildInspectAgreementModalInvocation(isLoginIframe: false);
    var iframeInvokeJs = CloudGenshinLoginService.BuildInspectAgreementModalInvocation(isLoginIframe: true);
    if (!mainInvokeJs.EndsWith("(false)", StringComparison.Ordinal) || !iframeInvokeJs.EndsWith("(true)", StringComparison.Ordinal)
        || !mainInvokeJs.Contains("user-agreement-dialog", StringComparison.Ordinal)
        || !mainInvokeJs.Contains("el-message-box", StringComparison.Ordinal))
        throw new InvalidOperationException("BuildInspectAgreementModalInvocation self-test failed");

    var emptyProbe = CloudGenshinLoginService.ParseAgreementModalProbe(null);
    if (emptyProbe.Found || CloudGenshinLoginService.ShouldClickAgreementProbe(emptyProbe))
        throw new InvalidOperationException("Empty agreement probe must not be clickable");

    var comboProbeJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "found": true,
          "kind": "combo_agreement_dialog",
          "title": "用户协议和隐私政策提示",
          "snippet": "感谢您使用本游戏，您使用本游戏前应当阅读并同意《用户协议》、《隐私政策》",
          "scrolled": false,
          "checkbox_clicked": false,
          "button_text": "接受",
          "button_base_text": "接受",
          "disabled": false,
          "countdown": false,
          "button_rect": { "x": 968, "y": 592, "width": 166, "height": 44 }
        }
        """) as System.Text.Json.Nodes.JsonObject;
    var comboProbe = CloudGenshinLoginService.ParseAgreementModalProbe(comboProbeJson);
    if (!comboProbe.Found || comboProbe.Kind != "combo_agreement_dialog" || comboProbe.ButtonText != "接受"
        || !CloudGenshinLoginService.ShouldClickAgreementProbe(comboProbe))
        throw new InvalidOperationException("Combo agreement probe must be parsed and clickable");

    var countdownProbeJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "found": true,
          "kind": "generic_agreement_dialog",
          "title": "用户协议更新",
          "snippet": "请阅读并同意用户协议",
          "scrolled": true,
          "checkbox_clicked": true,
          "button_text": "同意(3s)",
          "button_base_text": "同意",
          "disabled": false,
          "countdown": true,
          "button_rect": { "x": 900, "y": 600, "width": 140, "height": 40 }
        }
        """) as System.Text.Json.Nodes.JsonObject;
    var countdownProbe = CloudGenshinLoginService.ParseAgreementModalProbe(countdownProbeJson);
    if (!countdownProbe.Found || !countdownProbe.Countdown || !countdownProbe.Scrolled || !countdownProbe.CheckboxClicked
        || CloudGenshinLoginService.ShouldClickAgreementProbe(countdownProbe))
        throw new InvalidOperationException("Countdown agreement probe must not be clickable");

    var disabledProbeJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "found": true,
          "kind": "login_iframe_agreement_dialog",
          "title": "用户协议和隐私政策",
          "snippet": "请您阅读并同意《米哈游用户协议》《米哈游隐私政策》",
          "scrolled": false,
          "checkbox_clicked": false,
          "button_text": "同意",
          "button_base_text": "同意",
          "disabled": true,
          "countdown": false,
          "button_rect": { "x": 300, "y": 240, "width": 100, "height": 36 }
        }
        """) as System.Text.Json.Nodes.JsonObject;
    var disabledProbe = CloudGenshinLoginService.ParseAgreementModalProbe(disabledProbeJson);
    if (!disabledProbe.Found || !disabledProbe.Disabled || CloudGenshinLoginService.ShouldClickAgreementProbe(disabledProbe))
        throw new InvalidOperationException("Disabled agreement probe must not be clickable");

    // 10. Cloud locale/localStorage bootstrap & cloud overlay dismissal probe self-checks
    var bootstrapJs = CdpBrowserSession.CloudLocaleAndSettingsBootstrapJs;
    if (!bootstrapJs.Contains("clgm_web_app_settings_hk4e_cn", StringComparison.Ordinal)
        || !bootstrapJs.Contains("gameLang: 'zh-CN'", StringComparison.Ordinal)
        || !bootstrapJs.Contains("showGameMenuSettingGuide: false", StringComparison.Ordinal)
        || !bootstrapJs.Contains("showGameMenuSettingGuideMigratedFromUseConfig: true", StringComparison.Ordinal)
        || !bootstrapJs.Contains("clgm_web_app_client_store_config", StringComparison.Ordinal)
        || !bootstrapJs.Contains("showGameMenuGuide: false", StringComparison.Ordinal))
        throw new InvalidOperationException("CloudLocaleAndSettingsBootstrapJs self-test failed");

    var overlayJsNoLoading = CloudGenshinLoginService.BuildInspectCloudOverlayInvocation(includeLoadingBtn: false);
    var overlayJsWithLoading = CloudGenshinLoginService.BuildInspectCloudOverlayInvocation(includeLoadingBtn: true);
    if (!overlayJsNoLoading.EndsWith("(false)", StringComparison.Ordinal)
        || !overlayJsWithLoading.EndsWith("(true)", StringComparison.Ordinal)
        || !overlayJsNoLoading.Contains(".game-menu-setting-guide", StringComparison.Ordinal)
        || !overlayJsNoLoading.Contains(".game-menu-setting-guide__step-btn", StringComparison.Ordinal)
        || !overlayJsNoLoading.Contains("guide-close-btn__x", StringComparison.Ordinal))
        throw new InvalidOperationException("BuildInspectCloudOverlayInvocation self-test failed");

    var emptyOverlay = CloudGenshinLoginService.ParseCloudOverlayProbe(null);
    if (emptyOverlay.Found || CloudGenshinLoginService.ShouldClickCloudOverlayProbe(emptyOverlay))
        throw new InvalidOperationException("Empty cloud overlay probe must not be clickable");

    var guideOverlayJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "found": true,
          "kind": "game_menu_setting_guide",
          "label": "下一步（1/3）",
          "snippet": "点击此处修改游戏画质 下一步（1/3）",
          "click_rect": { "x": 180, "y": 420, "width": 120, "height": 36 }
        }
        """) as System.Text.Json.Nodes.JsonObject;
    var guideOverlay = CloudGenshinLoginService.ParseCloudOverlayProbe(guideOverlayJson);
    if (!guideOverlay.Found || guideOverlay.Kind != "game_menu_setting_guide" || guideOverlay.Label != "下一步（1/3）"
        || !CloudGenshinLoginService.ShouldClickCloudOverlayProbe(guideOverlay))
        throw new InvalidOperationException("Sidebar setting guide overlay probe must be parsed and clickable");

    var zeroRectOverlayJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {
          "found": true,
          "kind": "safe_notice_overlay",
          "label": "我知道了",
          "snippet": "提示",
          "click_rect": { "x": 100, "y": 100, "width": 0, "height": 36 }
        }
        """) as System.Text.Json.Nodes.JsonObject;
    var zeroRectOverlay = CloudGenshinLoginService.ParseCloudOverlayProbe(zeroRectOverlayJson);
    if (!zeroRectOverlay.Found || CloudGenshinLoginService.ShouldClickCloudOverlayProbe(zeroRectOverlay))
        throw new InvalidOperationException("Zero-width cloud overlay probe must not be clickable");

    // 11. Upstream DI compatibility self-checks (InventoryStore / ResinPlan / Pulonia)
    _ = sp.GetRequiredService<InventoryStore>();
    _ = sp.GetRequiredService<ResinPlanClock>();
    _ = sp.GetRequiredService<ResinEventCalendarService>();
    _ = sp.GetRequiredService<IPuloniaTaskService>();

    // 12. Native Protocol Mode self-checks (HMAC-SHA256 signing, combo_token app_key vs dispatcher appKey, Chromium v10 cookie decrypt, SdkStartGameParams Protobuf decode, NativeWebInputBridge translation, BGR24 Mat decode, transport mode resolution)
    var testSignMap = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["open_id"] = "12345678",
        ["app_id"] = "4",
        ["combo_token"] = "tok_abc",
        ["channel_id"] = "1",
        ["sign"] = "ignored_existing_sign"
    };
    var canonicalSign = MihoyoGenshinCloudHttpClient.BuildCanonicalSignString(testSignMap);
    if (canonicalSign != "app_id=4&channel_id=1&combo_token=tok_abc&open_id=12345678")
        throw new InvalidOperationException($"MihoyoGenshinCloudHttpClient.BuildCanonicalSignString mismatch: {canonicalSign}");

    var expectedDispatchHmac = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(MihoyoGenshinCloudHttpClient.DefaultAppKey),
        System.Text.Encoding.UTF8.GetBytes(canonicalSign))).ToLowerInvariant();
    var computedHmac = MihoyoGenshinCloudHttpClient.SignParameters(testSignMap);
    if (!string.Equals(computedHmac, expectedDispatchHmac, StringComparison.Ordinal) || computedHmac.Length != 64)
        throw new InvalidOperationException($"MihoyoGenshinCloudHttpClient HMAC-SHA256 mismatch: {computedHmac}");

    var expectedComboHmac = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(MihoyoGenshinCloudHttpClient.DefaultComboAppKey),
        System.Text.Encoding.UTF8.GetBytes(canonicalSign))).ToLowerInvariant();
    var comboHeader = MihoyoGenshinCloudHttpClient.BuildComboTokenHeader("4", "1", "12345678", "tok_abc");
    var expectedComboHeader = $"ai=4;ci=1;oi=12345678;ct=tok_abc;si={expectedComboHmac};bi=hk4e_cn";
    if (!string.Equals(comboHeader, expectedComboHeader, StringComparison.Ordinal))
        throw new InvalidOperationException($"BuildComboTokenHeader mismatch (must sign with combo app_key): {comboHeader}");

    using (var mihoyoClient = new MihoyoGenshinCloudHttpClient())
    {
        var statusPayload = MihoyoGenshinCloudHttpClient.BuildStatusCheckPayload("hk4e_cn");
        if (statusPayload["biz_key"]?.GetValue<string>() != "hk4e_cn")
            throw new InvalidOperationException("BuildStatusCheckPayload missing biz_key");

        var nodesPayload = MihoyoGenshinCloudHttpClient.BuildGetNodesInfoPayload("hk4e_cn");
        if (nodesPayload["biz_key"]?.GetValue<string>() != "hk4e_cn"
            || nodesPayload["speed_client_type"]?.GetValue<int>() != 7
            || nodesPayload["node"] is not System.Text.Json.Nodes.JsonValue nodeVal
            || !nodeVal.TryGetValue<string>(out var nodeStr)
            || nodeStr != string.Empty)
            throw new InvalidOperationException($"BuildGetNodesInfoPayload mismatch (node must be empty string): {nodesPayload.ToJsonString()}");

        var listPingPayload = MihoyoGenshinCloudHttpClient.BuildListPingServerPayload("hk4e_cn", 16);
        if (listPingPayload["biz_key"]?.GetValue<string>() != "hk4e_cn"
            || listPingPayload["ext_data"]?.GetValue<string>() != "{\"platform\":16}")
            throw new InvalidOperationException($"BuildListPingServerPayload mismatch: {listPingPayload.ToJsonString()}");

        var samplePingServers = new[]
        {
            new MihoyoPingServerInfo(101, "198.51.100.11:443", "华东-上海", "1", 310000, 1, "node-sh", "wss://ping-sh.example:443/ping", false),
            new MihoyoPingServerInfo(102, "198.51.100.12:443", "华南-广州", "2", 440000, 2, "node-gz", "wss://ping-gz.example:443/ping", false)
        };
        var encodedPingB64 = Convert.ToBase64String(MihoyoPingServerInfo.EncodeListPingSvrRspProtobuf(samplePingServers));
        var decodedPingServers = MihoyoGenshinCloudHttpClient.ParsePingServersResponse(
            new System.Text.Json.Nodes.JsonObject { ["sdk_param"] = encodedPingB64 });
        if (decodedPingServers.Count != 2
            || decodedPingServers[0].PingServerId != 101
            || decodedPingServers[0].NodeId != "node-sh"
            || decodedPingServers[0].ProvinceId != 310000
            || decodedPingServers[1].NodeId != "node-gz")
            throw new InvalidOperationException($"ListPingSvrRsp protobuf roundtrip failed: count={decodedPingServers.Count}");

        var pingNodeJson = MihoyoGenshinCloudHttpClient.BuildPingResultsNodeJson(
            decodedPingServers,
            new System.Collections.Generic.Dictionary<uint, int> { [101] = 15, [102] = 35 },
            bandwidthMbps: 50d);
        var pingNodeObj = System.Text.Json.Nodes.JsonNode.Parse(pingNodeJson) as System.Text.Json.Nodes.JsonObject;
        var pingArr = pingNodeObj?["ping_results"] as System.Text.Json.Nodes.JsonArray;
        var pingFirst = pingArr?[0] as System.Text.Json.Nodes.JsonObject;
        if (pingNodeObj?["bandwidth"]?.GetValue<double>() != 50d
            || pingArr?.Count != 2
            || pingFirst?["ping_server_id"]?.GetValue<uint>() != 101
            || pingFirst?["province_id"]?.GetValue<string>() != "310000"
            || pingFirst?["rtt"]?.GetValue<int>() != 15)
            throw new InvalidOperationException($"BuildPingResultsNodeJson mismatch: {pingNodeJson}");

        var fallbackNode = MihoyoGenshinCloudHttpClient.SelectFallbackNodeFromPingServers(
            decodedPingServers,
            new System.Collections.Generic.Dictionary<uint, int> { [101] = 35, [102] = 12 });
        if (fallbackNode?.NodeId != "node-gz" || fallbackNode.RegionIds.Count != 1 || fallbackNode.RegionIds[0] != "2")
            throw new InvalidOperationException($"SelectFallbackNodeFromPingServers mismatch: {fallbackNode?.NodeId}");

        using (var passportReq = new HttpRequestMessage(HttpMethod.Post, "https://passport-api.mihoyo.com/account/ma-cn-session/web/webVerifyForGame"))
        {
            MihoyoGenshinCloudHttpClient.ApplyPassportVerifyHeaders(passportReq, "dev-uuid-1", "fp-1");
            if (string.Join(",", passportReq.Headers.GetValues("x-rpc-client_type")) != "22"
                || string.Join(",", passportReq.Headers.GetValues("x-rpc-app_version")) != ""
                || string.Join(",", passportReq.Headers.GetValues("x-rpc-sdk_version")) != "2.60.0"
                || string.Join(",", passportReq.Headers.GetValues("x-rpc-app_id")) != MihoyoGenshinCloudHttpClient.DefaultLoginPlatformAppId)
                throw new InvalidOperationException("ApplyPassportVerifyHeaders mismatch (expected client_type=22, app_version='', sdk_version=2.60.0)");
        }
        using (var comboReq = new HttpRequestMessage(HttpMethod.Post, "https://hk4e-sdk.mihoyo.com/hk4e_cn/combo/granter/login/webLogin"))
        {
            MihoyoGenshinCloudHttpClient.ApplyComboSdkHeaders(comboReq, "dev-uuid-1", "fp-1", "1");
            if (string.Join(",", comboReq.Headers.GetValues("x-rpc-client_type")) != "22"
                || string.Join(",", comboReq.Headers.GetValues("x-rpc-mdk_version")) != MihoyoGenshinCloudHttpClient.DefaultComboMdkVersion)
                throw new InvalidOperationException("ApplyComboSdkHeaders mismatch (expected client_type=22)");
        }

        var bestNode = MihoyoGenshinCloudHttpClient.SelectBestNode(new[]
        {
            new MihoyoDispatchNode("node-fast", "Fast", new[] { "r1" }, 12.0, new System.Text.Json.Nodes.JsonObject(), Recommend: false),
            new MihoyoDispatchNode("node-rec", "Rec", new[] { "r2" }, 35.0, new System.Text.Json.Nodes.JsonObject(), Recommend: true)
        });
        if (bestNode?.NodeId != "node-rec")
            throw new InvalidOperationException($"SelectBestNode must prefer Recommend=true before NetValue, got: {bestNode?.NodeId}");

        var preVerifyPayload = mihoyoClient.BuildPreDispatchVerifyPayload("hk4e_cn", "node-sh-01", new[] { "cn_gf01" });
        if (preVerifyPayload["node_id"]?.GetValue<string>() != "node-sh-01"
            || preVerifyPayload["regions"] is not System.Text.Json.Nodes.JsonArray preRegions || preRegions.Count != 1
            || (preVerifyPayload["sign"]?.GetValue<string>() ?? string.Empty).Length != 64)
            throw new InvalidOperationException($"BuildPreDispatchVerifyPayload mismatch: {preVerifyPayload.ToJsonString()}");

        var dispatchPayload = mihoyoClient.BuildPaasDispatchPayload(new MihoyoDispatchOptions
        {
            NodeId = "node-sh-01",
            RegionIds = new[] { "cn_gf01" }
        });
        var userDataRaw = dispatchPayload["user_data"]!.GetValue<string>();
        var userDataObj = System.Text.Json.Nodes.JsonNode.Parse(userDataRaw) as System.Text.Json.Nodes.JsonObject;
        var decodedDi = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(userDataObj?["di"]?.GetValue<string>() ?? string.Empty));
        if (dispatchPayload["lang"] is not null
            || dispatchPayload["resolution"]?.GetValue<string>() != "1920x1080"
            || dispatchPayload["codec_type"]?.GetValue<int>() != 1
            || dispatchPayload["net_state"]?.GetValue<int>() != 4
            || dispatchPayload["queue_type"]?.GetValue<string>() != ""
            || dispatchPayload["using_new_cmd_line"]?.GetValue<bool>() != true
            || userDataRaw.Contains("\\u002B", StringComparison.OrdinalIgnoreCase)
            || userDataRaw.Contains("\\u0026", StringComparison.OrdinalIgnoreCase)
            || !decodedDi.Contains("&deviceModel:Unknown", StringComparison.Ordinal)
            || decodedDi.Contains("\\u0026", StringComparison.OrdinalIgnoreCase)
            || userDataObj?["dpi"]?.GetValue<int>() != 96
            || string.IsNullOrWhiteSpace(userDataObj?["di"]?.GetValue<string>())
            || (dispatchPayload["sign"]?.GetValue<string>() ?? string.Empty).Length != 64)
            throw new InvalidOperationException($"BuildPaasDispatchPayload self-test failed: {dispatchPayload.ToJsonString()}");

        var sessionPayload = NativeSidecarClient.BuildCreateMihoyoSessionPayload(new NativeMihoyoSessionRequest(
            GameId: "bgi",
            AccountTag: "default",
            Mihoyo: new NativeMihoyoSessionConfig(
                WsUrl: "wss://cg-sig.mihoyo.com:443/ws",
                GameToken: "gt_tok",
                Sid: "sid-1",
                PodId: "pod-1",
                GameSvrAddr: "10.0.0.1",
                RtcUdpPort: 20480,
                ControlChannelUrl: "wss://cg-ctrl.mihoyo.com/ctrl",
                ComboLoginResult: new System.Text.Json.Nodes.JsonObject { ["open_id"] = "12345678", ["combo_token"] = "tok_abc" },
                AutoAcceptAgreement: true,
                Aid: "12345678",
                SdkVersion: MihoyoGenshinCloudHttpClient.DefaultCgSdkVersion,
                TerminalType: MihoyoGenshinCloudHttpClient.DefaultTerminalType)));
        var mihoyoNode = sessionPayload["mihoyo"] as System.Text.Json.Nodes.JsonObject;
        if (mihoyoNode?["aid"]?.GetValue<string>() != "12345678"
            || mihoyoNode?["sdk_version"]?.GetValue<string>() != "6.1.0.66"
            || mihoyoNode?["terminal_type"]?.GetValue<uint>() != 5)
            throw new InvalidOperationException($"BuildCreateMihoyoSessionPayload self-test failed: {sessionPayload.ToJsonString()}");
    }

    // Chromium v10 AES-128-CBC ("peanuts") + Chromium 130+ SHA256(host_key) prefix decryption self-check
    {
        var peanutsKey = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            System.Text.Encoding.UTF8.GetBytes("peanuts"),
            System.Text.Encoding.UTF8.GetBytes("saltysalt"),
            1,
            System.Security.Cryptography.HashAlgorithmName.SHA1,
            16);
        var iv = Enumerable.Repeat((byte)' ', 16).ToArray();
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.KeySize = 128;
        aes.Mode = System.Security.Cryptography.CipherMode.CBC;
        aes.Padding = System.Security.Cryptography.PaddingMode.PKCS7;
        aes.Key = peanutsKey;
        aes.IV = iv;

        // Legacy v10
        byte[] encLegacy;
        using (var enc = aes.CreateEncryptor())
        {
            var pt = System.Text.Encoding.UTF8.GetBytes("cookie_val_legacy");
            var ctBytes = enc.TransformFinalBlock(pt, 0, pt.Length);
            encLegacy = new byte[3 + ctBytes.Length];
            encLegacy[0] = (byte)'v'; encLegacy[1] = (byte)'1'; encLegacy[2] = (byte)'0';
            Buffer.BlockCopy(ctBytes, 0, encLegacy, 3, ctBytes.Length);
        }
        if (ChromiumCookieReader.DecryptChromiumCookieValue(encLegacy, ".mihoyo.com") != "cookie_val_legacy")
            throw new InvalidOperationException("ChromiumCookieReader legacy v10 decrypt self-test failed");

        // Chromium 130+ v10 with 32-byte SHA256(host_key) prefix
        byte[] encM130;
        using (var enc = aes.CreateEncryptor())
        {
            var hostHash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(".mihoyo.com"));
            var pt = System.Text.Encoding.UTF8.GetBytes("cookie_val_m130");
            var combined = new byte[hostHash.Length + pt.Length];
            Buffer.BlockCopy(hostHash, 0, combined, 0, hostHash.Length);
            Buffer.BlockCopy(pt, 0, combined, hostHash.Length, pt.Length);
            var ctBytes = enc.TransformFinalBlock(combined, 0, combined.Length);
            encM130 = new byte[3 + ctBytes.Length];
            encM130[0] = (byte)'v'; encM130[1] = (byte)'1'; encM130[2] = (byte)'0';
            Buffer.BlockCopy(ctBytes, 0, encM130, 3, ctBytes.Length);
        }
        if (ChromiumCookieReader.DecryptChromiumCookieValue(encM130, ".mihoyo.com") != "cookie_val_m130")
            throw new InvalidOperationException("ChromiumCookieReader M130+ v10 decrypt self-test failed");

        if (ChromiumCookieReader.DecryptChromiumCookieValue(Array.Empty<byte>(), ".mihoyo.com", "plain_val") != "plain_val")
            throw new InvalidOperationException("ChromiumCookieReader plaintext fallback self-test failed");
    }

    var walletPassJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {"play_card":{"remaining_sec":864000,"short_msg":"剩余10天"},"free_time":{"free_time":15},"coin":{"coin_num":0,"exchange":10}}
        """) as System.Text.Json.Nodes.JsonObject;
    var walletPassQuota = MihoyoGenshinCloudHttpClient.ParseWalletToCloudQuota(walletPassJson);
    if (!walletPassQuota.Checked || walletPassQuota.HasPass != true || walletPassQuota.Exhausted)
        throw new InvalidOperationException("Mihoyo wallet active-pass quota parse failed");
    var walletZeroJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {"play_card":{"remaining_sec":0,"play_card_status":0},"free_time":{"free_time":0},"coin":{"coin_num":0,"exchange":10}}
        """) as System.Text.Json.Nodes.JsonObject;
    var walletZeroQuota = MihoyoGenshinCloudHttpClient.ParseWalletToCloudQuota(walletZeroJson);
    if (!walletZeroQuota.Checked || walletZeroQuota.HasPass != false || !walletZeroQuota.Exhausted)
        throw new InvalidOperationException("Mihoyo wallet zero-playtime quota parse failed");
    var walletZeroFreeOnlyJson = System.Text.Json.Nodes.JsonNode.Parse("""
        {"play_card":{"remaining_sec":0},"free_time":{"free_time":"0"}}
        """) as System.Text.Json.Nodes.JsonObject;
    var walletZeroFreeOnly = MihoyoGenshinCloudHttpClient.ParseWalletToCloudQuota(walletZeroFreeOnlyJson);
    if (!walletZeroFreeOnly.Checked || walletZeroFreeOnly.RemainingMinutes != 0 || !walletZeroFreeOnly.Exhausted)
        throw new InvalidOperationException($"Mihoyo wallet zero-free/null-coin quota parse failed: rem={walletZeroFreeOnly.RemainingMinutes}");

    var sampleSdk = new SdkStartGameParams
    {
        Sid = "sid-999",
        CaId = "ca-01",
        PodId = "pod-sh-42",
        GameToken = "gt_secret_token",
        Resolution = "1920x1080",
        TargetFps = 60,
        CmdLine = "-user_system_language zh-CN",
        GameSvrAddr = "10.20.30.40",
        RtcUdpPort = 20480,
        GameServerWssUrl = "wss://cg-sig.mihoyo.com:443/ws",
        BigIsp = 2,
        GameControlChannelUrl = "wss://cg-ctrl.mihoyo.com:443/ctrl",
        IsIpv6 = true
    };
    sampleSdk.AdditionalGameSvrAddrs.Add("10.20.30.41");
    var wireBytes = sampleSdk.EncodeProtobuf();
    // Append unknown fields (varint field 99, fixed64 field 100, fixed32 field 101, length-delimited field 102) to verify graceful skip
    var wireWithUnknowns = new System.Collections.Generic.List<byte>(wireBytes);
    wireWithUnknowns.AddRange(new byte[] { 0x98, 0x06, 0x2A }); // field 99 varint = 42
    wireWithUnknowns.AddRange(new byte[] { 0xA1, 0x06, 1, 2, 3, 4, 5, 6, 7, 8 }); // field 100 fixed64
    wireWithUnknowns.AddRange(new byte[] { 0xAD, 0x06, 1, 2, 3, 4 }); // field 101 fixed32
    wireWithUnknowns.AddRange(new byte[] { 0xB2, 0x06, 0x03, (byte)'x', (byte)'y', (byte)'z' }); // field 102 bytes
    var decodedSdk = SdkStartGameParams.DecodeBase64(Convert.ToBase64String(wireWithUnknowns.ToArray()));
    if (decodedSdk.Sid != "sid-999"
        || decodedSdk.PodId != "pod-sh-42"
        || decodedSdk.GameToken != "gt_secret_token"
        || decodedSdk.TargetFps != 60
        || decodedSdk.GameSvrAddr != "10.20.30.40"
        || decodedSdk.RtcUdpPort != 20480
        || decodedSdk.GameServerWssUrl != "wss://cg-sig.mihoyo.com:443/ws"
        || decodedSdk.GameControlChannelUrl != "wss://cg-ctrl.mihoyo.com:443/ctrl"
        || !decodedSdk.IsIpv6
        || decodedSdk.AdditionalGameSvrAddrs.Count != 1
        || decodedSdk.AdditionalGameSvrAddrs[0] != "10.20.30.41")
        throw new InvalidOperationException("SdkStartGameParams Protobuf wire decode self-test failed");

    using (var testBridge = new NativeWebInputBridge((Func<System.Text.Json.Nodes.JsonObject, System.Threading.CancellationToken, Task>?)null, width: 1920, height: 1080))
    {
        var absCmds = testBridge.TranslateInvoke("setAbsPosition", 0.5, 0.25);
        if (absCmds.Count != 1 || absCmds[0]["op"]?.GetValue<string>() != "mouse_move"
            || absCmds[0]["x"]?.GetValue<int>() != 960 || absCmds[0]["y"]?.GetValue<int>() != 270)
            throw new InvalidOperationException("NativeWebInputBridge setAbsPosition translation failed");

        var zeroMove = testBridge.TranslateInvoke("mouseMove", 0, 0);
        if (zeroMove.Count != 0)
            throw new InvalidOperationException("NativeWebInputBridge zero mouseMove should not emit redundant rel event");

        var relMove = testBridge.TranslateInvoke("mouseMove", 42.5, -18.0);
        if (relMove.Count != 1 || relMove[0]["op"]?.GetValue<string>() != "mouse_move_rel"
            || Math.Abs(relMove[0]["dx"]!.GetValue<double>() - 42.5) > 0.001
            || Math.Abs(relMove[0]["dy"]!.GetValue<double>() - (-18.0)) > 0.001)
            throw new InvalidOperationException("NativeWebInputBridge relative mouseMove translation failed");

        var lDown = testBridge.TranslateInvoke("mouseLeftButtonDown");
        var rDown = testBridge.TranslateInvoke("mouseRightButtonDown");
        var mUp = testBridge.TranslateInvoke("mouseMiddleButtonUp");
        var scrollCmds = testBridge.TranslateInvoke("mouseScroll", -240);
        var scrollUpCmds = testBridge.TranslateInvoke("mouseScroll", 360);
        var scrollSubCmds = testBridge.TranslateInvoke("mouseScroll", -60);
        var kDown = testBridge.TranslateInvoke("keyboardKeyDown", "w");
        var kUp = testBridge.TranslateInvoke("keyboardKeyUp", "KeyW");
        var kDownHold = testBridge.TranslateInvoke("keyDown", "Escape");
        var tapCmds = testBridge.TranslateInvoke("tapKey", "KeyF", 50);
        var relAll = testBridge.TranslateInvoke("releaseAll");

        if (lDown.Count != 1 || lDown[0]["op"]?.GetValue<string>() != "mouse_down" || lDown[0]["button"]?.GetValue<string>() != "left"
            || rDown.Count != 1 || rDown[0]["op"]?.GetValue<string>() != "mouse_down" || rDown[0]["button"]?.GetValue<string>() != "right"
            || mUp.Count != 1 || mUp[0]["op"]?.GetValue<string>() != "mouse_up" || mUp[0]["button"]?.GetValue<string>() != "middle"
            || scrollCmds.Count != 1 || scrollCmds[0]["op"]?.GetValue<string>() != "mouse_wheel" || scrollCmds[0]["delta"]?.GetValue<int>() != -120 || scrollCmds[0]["ticks"]?.GetValue<int>() != 2
            || scrollUpCmds.Count != 1 || scrollUpCmds[0]["op"]?.GetValue<string>() != "mouse_wheel" || scrollUpCmds[0]["delta"]?.GetValue<int>() != 120 || scrollUpCmds[0]["ticks"]?.GetValue<int>() != 3
            || scrollSubCmds.Count != 1 || scrollSubCmds[0]["op"]?.GetValue<string>() != "mouse_wheel" || scrollSubCmds[0]["delta"]?.GetValue<int>() != -60 || scrollSubCmds[0]["ticks"]?.GetValue<int>() != 1
            || kDown.Count != 1 || kDown[0]["op"]?.GetValue<string>() != "key_down" || kDown[0]["key"]?.GetValue<string>() != "w" || kDown[0]["vk"]?.GetValue<int>() != 87
            || kUp.Count != 1 || kUp[0]["op"]?.GetValue<string>() != "key_up" || kUp[0]["key"]?.GetValue<string>() != "w" || kUp[0]["vk"]?.GetValue<int>() != 87
            || kDownHold.Count != 1 || kDownHold[0]["key"]?.GetValue<string>() != "escape" || kDownHold[0]["vk"]?.GetValue<int>() != 27
            || tapCmds.Count != 1 || tapCmds[0]["op"]?.GetValue<string>() != "key_press" || tapCmds[0]["key"]?.GetValue<string>() != "f" || tapCmds[0]["vk"]?.GetValue<int>() != 70 || tapCmds[0]["hold_ms"]?.GetValue<int>() != 50
            || relAll.Count != 3) // escape key_up + left & right mouse_up
            throw new InvalidOperationException("NativeWebInputBridge mouse/keyboard/scroll/releaseAll translation failed");
    }

    var bgrBuf = new byte[16 * 9 * 3];
    bgrBuf[0] = 11; bgrBuf[1] = 22; bgrBuf[2] = 33;
    using (var bgrMat = NativeGameCapture.DecodeBgrBytesToMat(bgrBuf, 16, 9, 1920, 1080))
    {
        if (bgrMat is null || bgrMat.Empty() || bgrMat.Width != 1920 || bgrMat.Height != 1080 || bgrMat.Type() != OpenCvSharp.MatType.CV_8UC3)
            throw new InvalidOperationException("NativeGameCapture.DecodeBgrBytesToMat self-test failed");
    }

    using (var sc = new NativeSidecarClient("http://127.0.0.1:9225/", "tok123"))
    {
        var wsUri = sc.BuildAuthenticatedWebSocketUri("/api/sessions/s1/video");
        if (wsUri.ToString() != "ws://127.0.0.1:9225/api/sessions/s1/video?token=tok123")
            throw new InvalidOperationException($"NativeSidecarClient WS URI mismatch: {wsUri}");
    }

    var origBgiMode = Environment.GetEnvironmentVariable("BGI_TRANSPORT_MODE");
    var origCgmMode = Environment.GetEnvironmentVariable("CGM_TRANSPORT_MODE");
    try
    {
        Environment.SetEnvironmentVariable("BGI_TRANSPORT_MODE", null);
        Environment.SetEnvironmentVariable("CGM_TRANSPORT_MODE", null);
        if (NativeRuntimeProvider.ResolveTransportMode() != "browser")
            throw new InvalidOperationException("Default transport mode must be browser");

        Environment.SetEnvironmentVariable("CGM_TRANSPORT_MODE", "native");
        if (NativeRuntimeProvider.ResolveTransportMode() != "native")
            throw new InvalidOperationException("CGM_TRANSPORT_MODE=native must resolve to native");

        Environment.SetEnvironmentVariable("BGI_TRANSPORT_MODE", "browser");
        if (NativeRuntimeProvider.ResolveTransportMode() != "browser")
            throw new InvalidOperationException("BGI_TRANSPORT_MODE must override CGM_TRANSPORT_MODE");
    }
    finally
    {
        Environment.SetEnvironmentVariable("BGI_TRANSPORT_MODE", origBgiMode);
        Environment.SetEnvironmentVariable("CGM_TRANSPORT_MODE", origCgmMode);
    }

    Console.WriteLine($"SELF-TEST OK: OpenCV={OpenCvSharp.Cv2.GetVersionString()}, ONNX={sessionFactory.Runtime.Engine}, OCR={ocrFactory.ActiveModelName}, LogsPath={Global.LogsPath}");
}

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
