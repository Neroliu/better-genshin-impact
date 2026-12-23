using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input.Backends.WebSdk;
using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.GameTask.Model;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Headless.CdpCloud;
using BetterGenshinImpact.Headless.Runtime;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.Headless.NativeCloud;

/// <summary>
/// 云原神双传输模式运行环境提供者（包装 <see cref="CdpRuntimeProvider"/>）：
/// - 默认模式（<c>browser</c>）：100% 透传给 <see cref="CdpRuntimeProvider"/>，与既有行为完全一致；
/// - 原生协议模式（<c>BGI_TRANSPORT_MODE=native</c> 或 <c>CGM_TRANSPORT_MODE=native</c>）且
///   <c>CGM_NATIVE_SIDECAR_URL</c> 已配置且 <c>/health</c> 正常时，自动切换为
///   <see cref="MihoyoGenshinCloudHttpClient"/> + <see cref="NativeSidecarClient"/> +
///   <see cref="NativeGameCapture"/> + <see cref="NativeWebInputBridge"/>；
/// - 任何侧车不可达或未配置情况均记录清晰警告并优雅回退到 <see cref="CdpRuntimeProvider"/>。
/// </summary>
public sealed class NativeRuntimeProvider : IGameRuntimeProvider, IAsyncDisposable
{
    public const string ModeBrowser = "browser";
    public const string ModeNative = "native";

    private readonly CdpRuntimeProvider _cdpProvider;
    private readonly MihoyoGenshinCloudHttpClient _mihoyoClient;
    private readonly NativePassportQrLoginService _nativeQrLogin;
    private readonly IMaskWindowDrawingBoard _maskDrawingBoard;
    private readonly IMaskWindowMapState _maskMapState;
    private readonly ILogger<NativeRuntimeProvider> _logger;
    private readonly string _dataDir;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    private NativeSidecarClient? _activeSidecar;
    private NativeWebInputBridge? _activeInputBridge;
    private string? _activeSessionId;
    private string _activeAccountTag = "default";
    private volatile bool _activeSessionAlive;
    private CloudQuotaInfo? _lastCloudQuota;

    public NativeRuntimeProvider(
        CdpRuntimeProvider cdpProvider,
        MihoyoGenshinCloudHttpClient mihoyoClient,
        IMaskWindowDrawingBoard maskDrawingBoard,
        IMaskWindowMapState maskMapState,
        ILogger<NativeRuntimeProvider> logger,
        string dataDir)
    {
        _cdpProvider = cdpProvider ?? throw new ArgumentNullException(nameof(cdpProvider));
        _mihoyoClient = mihoyoClient ?? throw new ArgumentNullException(nameof(mihoyoClient));
        _nativeQrLogin = new NativePassportQrLoginService(_mihoyoClient, logger);
        _maskDrawingBoard = maskDrawingBoard ?? throw new ArgumentNullException(nameof(maskDrawingBoard));
        _maskMapState = maskMapState ?? throw new ArgumentNullException(nameof(maskMapState));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
    }

    public NativePassportQrLoginService NativeQrLogin => _nativeQrLogin;

    public GameRuntimeKind Kind => GameRuntimeKind.WebPage;

    public string ActiveAccountTag => _activeAccountTag;

    public string? ActiveSessionId => _activeSessionId;

    public bool HasActiveSession => !string.IsNullOrWhiteSpace(_activeSessionId) && _activeSessionAlive;

    public CloudQuotaInfo? LastCloudQuota => _lastCloudQuota;

    public event Action<CloudQuotaInfo>? QuotaObserved;

    public void SetActiveAccountTag(string? accountTag)
    {
        _activeAccountTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
    }

    public static string ResolveTransportMode()
    {
        var raw = Environment.GetEnvironmentVariable("BGI_TRANSPORT_MODE");
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = Environment.GetEnvironmentVariable("CGM_TRANSPORT_MODE");
        }
        return string.Equals(raw?.Trim(), ModeNative, StringComparison.OrdinalIgnoreCase)
            ? ModeNative
            : ModeBrowser;
    }

    public static bool IsNativeModeRequested()
        => string.Equals(ResolveTransportMode(), ModeNative, StringComparison.OrdinalIgnoreCase);

    public static string? ResolveSidecarUrl()
    {
        var raw = Environment.GetEnvironmentVariable("CGM_NATIVE_SIDECAR_URL");
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().TrimEnd('/');
    }

    public static string ResolveSidecarToken()
        => (Environment.GetEnvironmentVariable("CGM_NATIVE_SIDECAR_TOKEN") ?? string.Empty).Trim();

    /// <summary>
    /// 判断当前是否应启用原生协议模式（配置为 native 且侧车 URL 有效且 /health 返回 ok 并支持 mihoyo）。
    /// </summary>
    public async Task<bool> ShouldUseNativeAsync(CancellationToken ct = default)
    {
        if (!IsNativeModeRequested()) return false;

        var sidecarUrl = ResolveSidecarUrl();
        if (string.IsNullOrWhiteSpace(sidecarUrl))
        {
            _logger.LogWarning("已配置原生协议模式 (transport_mode=native)，但未设置 CGM_NATIVE_SIDECAR_URL，自动回退到浏览器模式");
            return false;
        }

        using var probeClient = new NativeSidecarClient(sidecarUrl, ResolveSidecarToken(), _logger);
        var health = await probeClient.CheckHealthAsync(ct).ConfigureAwait(false);
        if (health is null || !health.IsOk || !health.SupportsProtocol("mihoyo"))
        {
            _logger.LogWarning(
                "cgm-webrtc 侧车不可用或不支持 mihoyo 协议 ({Url}, status={Status})，自动回退到浏览器模式",
                sidecarUrl, health?.Status ?? "unreachable");
            return false;
        }

        return true;
    }

    public async Task<GameRuntime?> AcquireAsync(CancellationToken ct)
    {
        if (!await ShouldUseNativeAsync(ct).ConfigureAwait(false))
        {
            return await _cdpProvider.AcquireAsync(ct).ConfigureAwait(false);
        }

        var sidecarUrl = ResolveSidecarUrl()!;
        var sidecarToken = ResolveSidecarToken();
        var accountTag = _activeAccountTag;

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 若已有存活原生会话，先复用或清理旧会话
            if (_activeSidecar is not null && !string.IsNullOrWhiteSpace(_activeSessionId))
            {
                try
                {
                    var st = await _activeSidecar.GetSessionStatusAsync(_activeSessionId, ct).ConfigureAwait(false);
                    if (st.IsStreaming)
                    {
                        _activeSessionAlive = true;
                        return CreateNativeRuntime(_activeSidecar, _activeSessionId, st.Width, st.Height);
                    }
                }
                catch
                {
                    // 旧会话已失效，清理后重建
                }

                await CleanupSessionLockedAsync(CancellationToken.None).ConfigureAwait(false);
            }

            var creds = MihoyoCloudCredentials.LoadEffective(_dataDir, accountTag);
            var bootstrappedFromCookies = false;
            if (!creds.IsComplete)
            {
                var cookieCreds = await _mihoyoClient
                    .TryBootstrapFromSavedCookiesOrChromiumAsync(_dataDir, accountTag, creds, ct)
                    .ConfigureAwait(false);
                if (cookieCreds is { IsComplete: true })
                {
                    creds = cookieCreds;
                    bootstrappedFromCookies = true;
                }
            }

            if (!creds.IsComplete)
            {
                var fallbackToBrowser = string.Equals(
                    Environment.GetEnvironmentVariable("BGI_NATIVE_FALLBACK_ON_AUTH_MISSING"),
                    "true",
                    StringComparison.OrdinalIgnoreCase);
                if (fallbackToBrowser)
                {
                    _logger.LogWarning(
                        "原生协议模式未找到有效凭据且未从 Chromium Cookies 引导成功 (account={Account})，按 BGI_NATIVE_FALLBACK_ON_AUTH_MISSING=true 回退到浏览器模式",
                        accountTag);
                    return await _cdpProvider.AcquireAsync(ct).ConfigureAwait(false);
                }

                throw new HeadlessTaskFailureException(
                    "LOGIN_REQUIRED",
                    "LOGIN_REQUIRED: 原生协议模式缺少有效的米哈游云原神凭据 (open_id/combo_token)，且无法从浏览器 Cookies 换取，请先完成登录",
                    exitCode: 21);
            }

            _logger.LogInformation("正在通过原生协议模式启动云原神会话 (account={Account}, sidecar={Sidecar}, source={Source})",
                accountTag, sidecarUrl, bootstrappedFromCookies ? "chromium_cookies" : "persisted_or_env");

            var dispatchOpt = new MihoyoDispatchOptions
            {
                BizKey = creds.GameBiz,
                Lang = "zh-CN",
                Resolution = $"{CdpBrowserSession.TargetWidth}x{CdpBrowserSession.TargetHeight}",
                Width = CdpBrowserSession.TargetWidth,
                Height = CdpBrowserSession.TargetHeight,
                CodecType = 1,
                BitRate = MihoyoGenshinCloudHttpClient.ResolveNativeBitRate()
            };

            SdkStartGameParams sdkParams;
            try
            {
                sdkParams = await _mihoyoClient.DispatchAndWaitAsync(
                    creds,
                    dispatchOpt,
                    waitTimeoutSec: 180,
                    onQuotaObserved: q =>
                    {
                        _lastCloudQuota = q;
                        QuotaObserved?.Invoke(q);
                    },
                    ct: ct).ConfigureAwait(false);
            }
            catch (HeadlessTaskFailureException ex) when (ex.ErrorCode == "LOGIN_REQUIRED" && !bootstrappedFromCookies)
            {
                // 若磁盘/环境变量缓存的 combo_token 已失效，尝试从已保存的 PassportCookies 或 Chromium Cookies 自动刷新一次
                _logger.LogInformation("缓存的云原神 combo_token 已失效，尝试通过已保存的 PassportCookies/Chromium Cookies 自动刷新");
                var refreshed = await _mihoyoClient
                    .TryBootstrapFromSavedCookiesOrChromiumAsync(_dataDir, accountTag, creds, ct)
                    .ConfigureAwait(false);
                if (refreshed is not { IsComplete: true })
                {
                    throw;
                }
                creds = refreshed;
                sdkParams = await _mihoyoClient.DispatchAndWaitAsync(
                    creds,
                    dispatchOpt,
                    waitTimeoutSec: 180,
                    onQuotaObserved: q =>
                    {
                        _lastCloudQuota = q;
                        QuotaObserved?.Invoke(q);
                    },
                    ct: ct).ConfigureAwait(false);
            }

            var sidecar = new NativeSidecarClient(sidecarUrl, sidecarToken, _logger);
            string? sessionId = null;
            try
            {
                var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
                var cloudDataPath = System.IO.Path.Combine(_dataDir, "native_cloud_data", $"{safeTag}.json");
                var sessionReq = new NativeMihoyoSessionRequest(
                    GameId: "bgi",
                    AccountTag: accountTag,
                    Mihoyo: new NativeMihoyoSessionConfig(
                        WsUrl: sdkParams.GameServerWssUrl,
                        GameToken: sdkParams.GameToken,
                        Sid: sdkParams.Sid,
                        PodId: sdkParams.PodId,
                        GameSvrAddr: sdkParams.GameSvrAddr,
                        RtcUdpPort: sdkParams.RtcUdpPort,
                        ControlChannelUrl: sdkParams.GameControlChannelUrl,
                        ComboLoginResult: creds.BuildEffectiveComboLoginResult(),
                        AutoAcceptAgreement: true,
                        Aid: creds.ResolveAid(),
                        SdkVersion: MihoyoGenshinCloudHttpClient.DefaultCgSdkVersion,
                        TerminalType: MihoyoGenshinCloudHttpClient.DefaultTerminalType,
                        AdditionalControlChannelUrls: sdkParams.AdditionalGameControlChannelUrls,
                        CloudDataPath: cloudDataPath,
                        BitrateMultiplier: MihoyoGenshinCloudHttpClient.ResolveNativeBitrateMultiplier()),
                    Width: CdpBrowserSession.TargetWidth,
                    Height: CdpBrowserSession.TargetHeight,
                    EnableAudio: false);

                var created = await sidecar.CreateMihoyoSessionAsync(sessionReq, ct).ConfigureAwait(false);
                sessionId = created.SessionId;
                _logger.LogInformation("cgm-webrtc 已创建云原神会话: session_id={SessionId}, state={State}",
                    sessionId, created.State);

                // 等待 WebRTC 视频流进入 streaming 状态
                var deadline = Environment.TickCount64 + 90_000L;
                var width = CdpBrowserSession.TargetWidth;
                var height = CdpBrowserSession.TargetHeight;
                var ready = string.Equals(created.State, "streaming", StringComparison.OrdinalIgnoreCase);

                while (!ready && Environment.TickCount64 < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    var st = await sidecar.GetSessionStatusAsync(sessionId, ct).ConfigureAwait(false);
                    width = st.Width > 0 ? st.Width : width;
                    height = st.Height > 0 ? st.Height : height;

                    if (st.IsStreaming)
                    {
                        ready = true;
                        break;
                    }
                    if (st.IsTerminal)
                    {
                        throw new HeadlessTaskFailureException(
                            "GAME_NOT_READY",
                            $"GAME_NOT_READY: cgm-webrtc 原生会话提前终止 (state={st.State}, reason={st.EndedReason}, err={st.LastError})",
                            exitCode: 22);
                    }
                }

                if (!ready)
                {
                    throw new HeadlessTaskFailureException(
                        "GAME_NOT_READY",
                        "GAME_NOT_READY: 等待 cgm-webrtc 原生视频流就绪超时 (90s)",
                        exitCode: 22);
                }

                _activeSidecar = sidecar;
                _activeSessionId = sessionId;
                _activeSessionAlive = true;

                return CreateNativeRuntime(sidecar, sessionId, width, height);
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    try { await sidecar.DeleteSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false); } catch { }
                }
                sidecar.Dispose();
                throw;
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private GameRuntime CreateNativeRuntime(NativeSidecarClient sidecar, string sessionId, int width, int height)
    {
        var w = width > 0 ? width : CdpBrowserSession.TargetWidth;
        var h = height > 0 ? height : CdpBrowserSession.TargetHeight;
        var window = new CdpGameWindow(() => _activeSessionAlive, w, h);
        IGameCapture? capture = null;
        NativeWebInputBridge? inputBridge = null;
        try
        {
            var systemInfo = new SystemInfo(window.Viewport, _maskDrawingBoard);
            capture = new NativeGameCapture(sidecar, sessionId, _logger, w, h);
            capture.Start(window.Handle);
            inputBridge = new NativeWebInputBridge(sidecar, sessionId, _logger, w, h);
            _activeInputBridge?.Dispose();
            _activeInputBridge = inputBridge;
            var input = new WebSdkInputBackend(inputBridge, () => window.Viewport.ScreenRect);
            return new GameRuntime(Kind, window, capture, input, systemInfo, _maskDrawingBoard, _maskMapState);
        }
        catch
        {
            capture?.Dispose();
            inputBridge?.Dispose();
            window.Dispose();
            throw;
        }
    }

    public async Task<byte[]?> CapturePreviewAsync(string format = "jpeg", int quality = 75, CancellationToken ct = default)
    {
        var sidecar = _activeSidecar;
        var sessionId = _activeSessionId;
        if (sidecar is null || string.IsNullOrWhiteSpace(sessionId) || !_activeSessionAlive)
        {
            return null;
        }

        if (string.Equals(format, "png", StringComparison.OrdinalIgnoreCase))
        {
            var frame = await sidecar.GetFrameBgrAsync(sessionId, waitSeq: 0, timeoutMs: 2000, ct).ConfigureAwait(false);
            if (frame is null) return null;
            using var mat = NativeGameCapture.DecodeBgrBytesToMat(
                frame.Data, frame.Width, frame.Height, frame.Width, frame.Height);
            return mat is null || mat.Empty() ? null : mat.ImEncode(".png");
        }

        return await sidecar.GetFrameJpegAsync(sessionId, quality: quality, width: 1280, ct: ct).ConfigureAwait(false);
    }

    public async Task CloseActiveSessionAsync(CancellationToken ct = default)
    {
        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CleanupSessionLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task CleanupSessionLockedAsync(CancellationToken ct)
    {
        _activeSessionAlive = false;
        var sid = _activeSessionId;
        var sidecar = _activeSidecar;
        var bridge = _activeInputBridge;

        _activeSessionId = null;
        _activeSidecar = null;
        _activeInputBridge = null;

        try { bridge?.Dispose(); } catch { }
        if (sidecar is not null)
        {
            if (!string.IsNullOrWhiteSpace(sid))
            {
                try { await sidecar.DeleteSessionAsync(sid, ct).ConfigureAwait(false); } catch { }
            }
            try { sidecar.Dispose(); } catch { }
        }
    }

    public void CloseGame(GameRuntime? current)
    {
        if (HasActiveSession || _activeSidecar is not null)
        {
            _ = CloseActiveSessionAsync(CancellationToken.None)
                .ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        _cdpProvider.CloseGame(current);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseActiveSessionAsync(CancellationToken.None).ConfigureAwait(false);
        _nativeQrLogin.Dispose();
        _sessionLock.Dispose();
    }
}
