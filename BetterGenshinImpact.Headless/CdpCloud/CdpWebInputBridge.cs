using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input.Backends.WebSdk;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 页面 SDK 状态快照（与 WebView2InputBridge 中的 WebSdkStatus 保持完全一致的语义）。
/// </summary>
public sealed record WebSdkStatus(string? RtcDataChannelState, bool? GameDataStarted, string? Error)
{
    public bool IsReady => RtcDataChannelState == "open" && GameDataStarted == true;
}

/// <summary>
/// 基于 CDP <c>Runtime.evaluate</c> 的云原神 JS SDK 输入桥，直接复用 BetterGI 现有的 <see cref="WebSdkInputBackend"/> 与 <c>ys-input-inject.js</c>。
/// </summary>
public sealed class CdpWebInputBridge : IWebInputBridge, IDisposable
{
    private const string SdkResourceName = "BetterGenshinImpact.Resources.JavaScript.ys-input-inject.js";
    private const long WarnIntervalMs = 10_000;

    private const string BootstrapScript = """
        (() => {
          if (window.top !== window || window.__bgiCdpQueue) return;
          let queue = Promise.resolve();
          window.__bgiCdpQueue = (method, args) => {
            queue = queue
              .then(() => {
                const sdk = window.__ysInputInject;
                if (!sdk || !Object.hasOwn(sdk, method) || typeof sdk[method] !== "function") {
                  throw new Error(`unknown sdk method: ${method}`);
                }
                return sdk[method](...(args || []));
              })
              .catch(e => {
                console.warn("[BGI.CdpInput]", method, String(e?.message ?? e));
              });
            return true;
          };
        })();
        """;

    private const string StatusScript = """
        (() => {
          try {
            const s = window.__ysInputInject?.status();
            if (!s) return { error: "sdk not installed" };
            return { rtcDataChannelState: s.rtcDataChannelState ?? null, gameDataStarted: s.gameDataStarted ?? null };
          } catch (e) {
            return { error: String(e?.message ?? e) };
          }
        })()
        """;

    private static string? _sdkScriptCache;
    private readonly CdpClient _cdp;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<string> _registeredScriptIds;
    private readonly Channel<(string Method, string ArgsJson)> _queue =
        Channel.CreateUnbounded<(string, string)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private long _lastWarnTicks = long.MinValue;
    private volatile bool _disposed;

    private CdpWebInputBridge(CdpClient cdp, ILogger logger, IReadOnlyList<string> registeredScriptIds)
    {
        _cdp = cdp;
        _logger = logger;
        _registeredScriptIds = registeredScriptIds;
        _pumpTask = Task.Run(PumpLoopAsync);
    }

    public IReadOnlyList<string> RegisteredScriptIds => _registeredScriptIds;

    public static string GetSdkScript()
    {
        if (_sdkScriptCache is not null) return _sdkScriptCache;
        using var stream = typeof(CdpWebInputBridge).Assembly.GetManifestResourceStream(SdkResourceName)
                           ?? throw new InvalidOperationException($"找不到嵌入资源 {SdkResourceName}");
        using var reader = new StreamReader(stream);
        return _sdkScriptCache = reader.ReadToEnd();
    }

    /// <summary>
    /// 注入 ys-input-inject.js 与串行分发队列（同时注册新文档预注入并在当前页面立即执行）。
    /// </summary>
    public static async Task<CdpWebInputBridge> InstallAsync(CdpClient cdp, ILogger logger, CancellationToken ct = default)
    {
        var wrappedSdk = $"if (window.top === window) {{\n{GetSdkScript()}\n}}";
        var scriptIds = new List<string>(2);
        var sdkReg = await cdp.SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source = wrappedSdk }, ct).ConfigureAwait(false);
        if (sdkReg?["identifier"]?.GetValue<string>() is { Length: > 0 } sdkId)
        {
            scriptIds.Add(sdkId);
        }
        var bootReg = await cdp.SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source = BootstrapScript }, ct).ConfigureAwait(false);
        if (bootReg?["identifier"]?.GetValue<string>() is { Length: > 0 } bootId)
        {
            scriptIds.Add(bootId);
        }

        // 也立即在当前页面注入，支持附着到已打开的云原神标签页
        try
        {
            await cdp.SendAsync("Runtime.evaluate", new { expression = wrappedSdk, silent = true }, ct).ConfigureAwait(false);
            await cdp.SendAsync("Runtime.evaluate", new { expression = BootstrapScript, silent = true }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "当前页即时注入 ys-input-inject.js 跳过（页面可能尚未导航）");
        }

        return new CdpWebInputBridge(cdp, logger, scriptIds);
    }

    public void Invoke(string method, params object[] args)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (_disposed)
        {
            throw new InvalidOperationException("云原神 CDP 输入桥已释放");
        }

        var argsJson = JsonConvert.SerializeObject(args ?? Array.Empty<object>());
        _queue.Writer.TryWrite((method, argsJson));
    }

    public async Task<WebSdkStatus> GetStatusAsync(CancellationToken ct = default)
    {
        if (_disposed || !_cdp.IsConnected)
        {
            return new WebSdkStatus(null, null, "cdp not connected");
        }

        try
        {
            var val = await _cdp.EvaluateJsonAsync(StatusScript, awaitPromise: false, ct, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false) as JsonObject;
            return new WebSdkStatus(
                val?["rtcDataChannelState"]?.GetValue<string>(),
                val?["gameDataStarted"]?.GetValue<bool>(),
                val?["error"]?.GetValue<string>());
        }
        catch (Exception ex)
        {
            return new WebSdkStatus(null, null, ex.Message);
        }
    }

    public async Task EnsureInjectedAsync(CancellationToken ct = default)
    {
        if (_disposed || !_cdp.IsConnected) return;
        try
        {
            var hasSdk = await _cdp.EvaluateJsonAsync("Boolean(window.__ysInputInject && window.__bgiCdpQueue)", false, ct, TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
            if (hasSdk?.GetValue<bool>() != true)
            {
                var wrappedSdk = $"if (window.top === window) {{\n{GetSdkScript()}\n}}";
                await _cdp.SendAsync("Runtime.evaluate", new { expression = wrappedSdk, silent = true }, ct).ConfigureAwait(false);
                await _cdp.SendAsync("Runtime.evaluate", new { expression = BootstrapScript, silent = true }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "检查/补注入 ys-input-inject.js 失败");
        }
    }

    private async Task PumpLoopAsync()
    {
        try
        {
            await foreach (var (method, argsJson) in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                if (!_cdp.IsConnected) continue;
                var methodJson = System.Text.Json.JsonSerializer.Serialize(method);
                var expr = $"window.__bgiCdpQueue ? window.__bgiCdpQueue({methodJson}, {argsJson}) : false";
                try
                {
                    await _cdp.SendAsync("Runtime.evaluate", new
                    {
                        expression = expr,
                        returnByValue = true,
                        silent = true
                    }, _cts.Token, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var now = Environment.TickCount64;
                    var last = Interlocked.Read(ref _lastWarnTicks);
                    if (last == long.MinValue || now - last >= WarnIntervalMs)
                    {
                        Interlocked.Exchange(ref _lastWarnTicks, now);
                        _logger.LogWarning("云原神 CDP SDK 调用投递失败: {Method} -> {Error}", method, ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { _pumpTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts.Dispose();
    }
}
