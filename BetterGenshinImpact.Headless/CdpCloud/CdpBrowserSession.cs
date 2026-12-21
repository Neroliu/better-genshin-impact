using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 云原神无头 Chromium 会话管理器：
/// - 当配置 <c>BGI_CDP_URL</c>（或 <c>CGM_BROWSER_CDP_URL</c>）时，以共享 CDP 模式附着到 CloudGameManager 托管的唯一 Chromium，停止时只 detach 不关闭浏览器进程；
/// - 否则在容器/本机内以独立模式启动无头 Chromium，并按 <c>account_tag</c> 隔离持久化 Profile。
/// </summary>
public sealed class CdpBrowserSession : IAsyncDisposable
{
    public const string CloudGenshinUrl = "https://ys.mihoyo.com/cloud/?autobegin=1";
    public const int TargetWidth = 1920;
    public const int TargetHeight = 1080;

    private static readonly string[] MihoyoCookieDomainSuffixes =
    {
        "mihoyo.com",
        "miyoushe.com",
        "hoyoverse.com",
    };

    private static readonly string[] MihoyoAuthCookieHints =
    {
        "cookie_token",
        "account_id",
        "account_mid",
        "ltoken",
        "ltuid",
        "ltmid",
        "stoken",
        "login_ticket",
        "e_hk4e_token",
        "hyv_login_platform",
        "cloud_game",
        "cg_",
    };

    private const int SessionCookiePersistDays = 30;
    private const long CookiePersistThrottleMs = 30_000;

    /// <summary>
    /// 导航前预注入脚本：
    /// 1. 强制将浏览器语言锁定为简体中文（<c>zh-CN</c>），防止 Linux 无头容器默认 <c>en-US</c> 导致云原神下发
    ///    <c>-user_system_language en-US</c> 使游戏进入英文界面从而破坏 BetterGI 中文模板识别；
    /// 2. 合并强制写入云原神 <c>localStorage</c> 配置（<c>clgm_web_app_settings_hk4e_cn</c> 与
    ///    <c>clgm_web_app_client_store_config</c>），修复已污染的旧 Profile 并抑制进流后全屏侧边栏引导遮罩
    ///    （<c>.game-menu-setting-guide</c>）及浮窗新手引导。
    /// </summary>
    internal const string CloudLocaleAndSettingsBootstrapJs = """
        (() => {
          try {
            const navProto = typeof Navigator !== 'undefined' ? Navigator.prototype : null;
            if (navProto) {
              Object.defineProperty(navProto, 'language', { configurable: true, get: () => 'zh-CN' });
              Object.defineProperty(navProto, 'languages', { configurable: true, get: () => Object.freeze(['zh-CN', 'zh']) });
            } else if (typeof navigator !== 'undefined') {
              Object.defineProperty(navigator, 'language', { configurable: true, get: () => 'zh-CN' });
              Object.defineProperty(navigator, 'languages', { configurable: true, get: () => Object.freeze(['zh-CN', 'zh']) });
            }
          } catch (_) {}
          try {
            const host = (typeof location !== 'undefined' && location.hostname) ? String(location.hostname).toLowerCase() : '';
            if (host === 'mihoyo.com' || host.endsWith('.mihoyo.com')) {
              const mergeStorage = (key, patch) => {
                let obj = {};
                try {
                  const raw = window.localStorage.getItem(key);
                  if (raw) {
                    const parsed = JSON.parse(raw);
                    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) obj = parsed;
                  }
                } catch (_) { obj = {}; }
                Object.assign(obj, patch);
                window.localStorage.setItem(key, JSON.stringify(obj));
              };
              mergeStorage('clgm_web_app_settings_hk4e_cn', {
                gameLang: 'zh-CN',
                showGameMenuSettingGuide: false,
                showGameMenuSettingGuideMigratedFromUseConfig: true
              });
              mergeStorage('clgm_web_app_client_store_config', {
                showGameMenuGuide: false,
                showMouseStatusGuide: false,
                showGameStatBar: false
              });
            }
          } catch (_) {}
        })();
        """;

    private readonly ILogger<CdpBrowserSession> _logger;
    private readonly Func<string?> _cdpUrlResolver;
    private readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    private readonly SemaphoreSlim _opLock = new(1, 1);

    private Process? _ownedBrowserProcess;
    private int _ownedCdpPort;
    private readonly object _stderrLock = new();
    private readonly Queue<string> _ownedBrowserStderrTail = new();
    private readonly List<string> _registeredNewDocScriptIds = new();
    private string _activeCdpHttpUrl = string.Empty;
    private string _activeAccountTag = "default";
    private string _activeTargetId = string.Empty;
    private CdpClient? _cdp;
    private CdpWebInputBridge? _inputBridge;
    private volatile WebSdkStatus _lastSdkStatus = new(null, null, "not started");
    private volatile bool _isGameReady;
    private int _consecutiveNotReady;
    private long _lastNavigatedTickMs = long.MinValue;
    private long _lastCookiePersistTickMs = long.MinValue;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;

    public CdpBrowserSession(
        ILogger<CdpBrowserSession> logger,
        Func<string?>? cdpUrlResolver = null,
        string poolName = "task")
    {
        _logger = logger;
        _cdpUrlResolver = cdpUrlResolver ?? ResolveConfiguredCdpUrl;
        PoolName = string.IsNullOrWhiteSpace(poolName) ? "task" : poolName;
    }

    public string PoolName { get; }

    private bool IsLoginOnlyPool => string.Equals(PoolName, "login", StringComparison.OrdinalIgnoreCase);

    public bool IsConnected => _cdp?.IsConnected == true;

    public string? ConfiguredCdpUrl => _cdpUrlResolver();

    public bool IsSharedCdpMode => !string.IsNullOrWhiteSpace(_cdpUrlResolver());

    public bool IsGameReady => IsConnected && _isGameReady;

    public WebSdkStatus LastSdkStatus => _lastSdkStatus;

    public string ActiveAccountTag => _activeAccountTag;

    public string ActiveCdpUrl => _activeCdpHttpUrl;

    public CdpClient? Client => _cdp;

    public CdpWebInputBridge? InputBridge => _inputBridge;

    public long LastNavigatedTickMs => Interlocked.Read(ref _lastNavigatedTickMs);

    public long ElapsedSinceNavigationMs
    {
        get
        {
            var nav = Interlocked.Read(ref _lastNavigatedTickMs);
            return nav == long.MinValue ? long.MaxValue : Math.Max(0, Environment.TickCount64 - nav);
        }
    }

    public static string? ResolveConfiguredCdpUrl()
    {
        var raw = Environment.GetEnvironmentVariable("BGI_CDP_URL")
                  ?? Environment.GetEnvironmentVariable("CGM_BROWSER_CDP_URL");
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().TrimEnd('/');
    }

    public static string? ResolveConfiguredLoginCdpUrl()
    {
        // 显式设置 BGI_LOGIN_CDP_URL="" 时不回退到 CGM_LOGIN_BROWSER_CDP_URL
        var raw = Environment.GetEnvironmentVariable("BGI_LOGIN_CDP_URL")
                  ?? Environment.GetEnvironmentVariable("CGM_LOGIN_BROWSER_CDP_URL");
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().TrimEnd('/');
    }

    public static bool HasDedicatedLoginCdpUrl()
    {
        var loginUrl = ResolveConfiguredLoginCdpUrl();
        if (string.IsNullOrWhiteSpace(loginUrl)) return false;
        var taskUrl = ResolveConfiguredCdpUrl();
        return !string.Equals(loginUrl, taskUrl, StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveProfileRoot(string dataDir)
    {
        var envRoot = Environment.GetEnvironmentVariable("BGI_PROFILE_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
        {
            return Path.GetFullPath(envRoot.Trim());
        }
        return Path.Combine(dataDir, "profiles");
    }

    public static string SanitizeAccountTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "default";
        var cleaned = System.Text.RegularExpressions.Regex
            .Replace(tag.Trim(), "[^A-Za-z0-9_-]+", "_")
            .Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "default" : cleaned;
    }

    public static string? DetectBrowserPath()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("BGI_BROWSER_PATH"),
            Environment.GetEnvironmentVariable("CGM_BROWSER_PATH"),
            "/usr/local/bin/chromium-container",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
            "/usr/bin/google-chrome",
            "/usr/bin/google-chrome-stable",
        };
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c.Trim()))
            {
                return c.Trim();
            }
        }
        return null;
    }

    /// <summary>
    /// 确保浏览器已连接并导航到云原神页面，视口锁定 1920x1080 且已注入 ys-input-inject.js。
    /// </summary>
    public async Task EnsureStartedAsync(
        string dataDir,
        string accountTag = "default",
        bool navigateIfNeeded = true,
        CancellationToken ct = default)
    {
        var safeTag = SanitizeAccountTag(accountTag);
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var configuredCdp = _cdpUrlResolver();
            var profileChanged = !string.Equals(_activeAccountTag, safeTag, StringComparison.Ordinal);

            if (IsConnected && !profileChanged && (IsLoginOnlyPool || _inputBridge is not null))
            {
                if (_inputBridge is not null)
                {
                    await _inputBridge.EnsureInjectedAsync(ct).ConfigureAwait(false);
                }
                return;
            }

            // 账号切换或断线重连：先清理旧连接（共享模式下不杀 Chromium 进程；独立模式下重连前释放旧托管进程）
            await DisconnectLockedAsync(killOwnedProcess: configuredCdp is null).ConfigureAwait(false);

            _activeAccountTag = safeTag;
            try
            {
                if (configuredCdp is not null)
                {
                    _activeCdpHttpUrl = configuredCdp;
                    _logger.LogInformation("连接共享 Chromium CDP [{Pool}]: {CdpUrl} (account={Account})", PoolName, _activeCdpHttpUrl, safeTag);
                }
                else
                {
                    await LaunchOwnedChromiumLockedAsync(dataDir, safeTag, ct).ConfigureAwait(false);
                }

                var (targetId, wsUrl, currentUrl) = await AcquireCloudPageTargetAsync(_activeCdpHttpUrl, ct).ConfigureAwait(false);
                _activeTargetId = targetId;

                var cdp = new CdpClient(_logger);
                try
                {
                    await cdp.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
                }
                catch
                {
                    await cdp.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                _cdp = cdp;

                await cdp.SendAsync("Page.enable", null, ct).ConfigureAwait(false);
                await cdp.SendAsync("Runtime.enable", null, ct).ConfigureAwait(false);

                // 强制 1920x1080 CSS & 物理像素视口（1:1 对齐 BetterGI 1080P 模板）
                await cdp.SendAsync("Emulation.setDeviceMetricsOverride", new
                {
                    width = TargetWidth,
                    height = TargetHeight,
                    deviceScaleFactor = 1,
                    mobile = false,
                    screenWidth = TargetWidth,
                    screenHeight = TargetHeight
                }, ct).ConfigureAwait(false);

                // 强制中文 Locale 与 Accept-Language（防止 Linux 无头 Chromium 回退 en-US 导致云原神英文启动）
                await ApplyChineseLocaleOverridesAsync(cdp, ct).ConfigureAwait(false);

                // 禁用 Pointer Lock（无头模式下游戏点击画布会请求 Pointer Lock）
                var ptrLockReg = await cdp.SendAsync("Page.addScriptToEvaluateOnNewDocument", new
                {
                    source = """
                        (() => {
                          const blocked = () => Promise.reject(new DOMException('Pointer Lock disabled in headless mode.', 'NotAllowedError'));
                          try { Object.defineProperty(Element.prototype, 'requestPointerLock', { configurable: true, writable: true, value: blocked }); } catch (_) {}
                        })();
                        """
                }, ct).ConfigureAwait(false);
                _registeredNewDocScriptIds.Clear();
                if (ptrLockReg?["identifier"]?.GetValue<string>() is { Length: > 0 } ptrLockId)
                {
                    _registeredNewDocScriptIds.Add(ptrLockId);
                }

                // 导航前注册语言与云原神 localStorage 引导抑制预注入脚本
                var localeSettingsReg = await cdp.SendAsync("Page.addScriptToEvaluateOnNewDocument", new
                {
                    source = CloudLocaleAndSettingsBootstrapJs
                }, ct).ConfigureAwait(false);
                if (localeSettingsReg?["identifier"]?.GetValue<string>() is { Length: > 0 } localeSettingsId)
                {
                    _registeredNewDocScriptIds.Add(localeSettingsId);
                }

                if (!IsLoginOnlyPool)
                {
                    // 注入 BetterGI 原生 ys-input-inject.js 与串行分发队列（仅任务池需要，登录池按需延迟注入）
                    _inputBridge = await CdpWebInputBridge.InstallAsync(cdp, _logger, ct).ConfigureAwait(false);
                    foreach (var sid in _inputBridge.RegisteredScriptIds)
                    {
                        _registeredNewDocScriptIds.Add(sid);
                    }
                }

                var isOnCloudPage = !string.IsNullOrEmpty(currentUrl)
                                    && currentUrl.Contains("ys.mihoyo.com/cloud", StringComparison.OrdinalIgnoreCase);
                if (navigateIfNeeded && !isOnCloudPage)
                {
                    _logger.LogInformation("导航至云原神网页版: {Url}", CloudGenshinUrl);
                    Interlocked.Exchange(ref _lastNavigatedTickMs, Environment.TickCount64);
                    await cdp.SendAsync("Page.navigate", new { url = CloudGenshinUrl }, ct).ConfigureAwait(false);
                    await WaitForCloudDocumentReadyAsync(cdp, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                }
                else if (isOnCloudPage)
                {
                    // 已停留在云原神页面时立即补注入语言与 localStorage 引导抑制，确保旧 Profile 立即纠偏
                    try
                    {
                        await cdp.SendAsync("Runtime.evaluate", new { expression = CloudLocaleAndSettingsBootstrapJs, silent = true }, ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "当前云原神页面即时注入语言与引导配置跳过");
                    }

                    if (Interlocked.Read(ref _lastNavigatedTickMs) == long.MinValue)
                    {
                        Interlocked.Exchange(ref _lastNavigatedTickMs, Environment.TickCount64);
                    }
                }

                if (!IsLoginOnlyPool)
                {
                    StartStatusPollingLocked();
                }
            }
            catch (OperationCanceledException)
            {
                await DisconnectLockedAsync(killOwnedProcess: configuredCdp is null).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await DisconnectLockedAsync(killOwnedProcess: configuredCdp is null).ConfigureAwait(false);
                var detail = ex.GetBaseException().Message;
                _logger.LogError(ex, "连接或初始化云原神 CDP [{Pool}] ({CdpUrl}) 失败: {Detail}", PoolName, _activeCdpHttpUrl, detail);
                throw new InvalidOperationException($"连接或初始化云原神浏览器 [{PoolName}] ({_activeCdpHttpUrl}) 失败: {detail}", ex);
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task EnsureInputBridgeAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cdp = _cdp;
            if (cdp is null || !cdp.IsConnected)
            {
                return;
            }
            if (_inputBridge is not null)
            {
                await _inputBridge.EnsureInjectedAsync(ct).ConfigureAwait(false);
                return;
            }

            _inputBridge = await CdpWebInputBridge.InstallAsync(cdp, _logger, ct).ConfigureAwait(false);
            foreach (var sid in _inputBridge.RegisteredScriptIds)
            {
                _registeredNewDocScriptIds.Add(sid);
            }
            StartStatusPollingLocked();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cdp is null || !_cdp.IsConnected)
            {
                throw new InvalidOperationException("云原神浏览器尚未启动");
            }
            Interlocked.Exchange(ref _lastNavigatedTickMs, Environment.TickCount64);
            await _cdp.SendAsync("Page.reload", new { ignoreCache = false }, ct).ConfigureAwait(false);
            _isGameReady = false;
            _consecutiveNotReady = 0;
            await WaitForCloudDocumentReadyAsync(_cdp, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task StopAsync(bool closeOwnedBrowser = true, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisconnectLockedAsync(killOwnedProcess: closeOwnedBrowser).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<byte[]> CaptureScreenshotBytesAsync(string format = "jpeg", int quality = 85, CancellationToken ct = default)
    {
        var cdp = _cdp;
        if (cdp is null || !cdp.IsConnected)
        {
            throw new InvalidOperationException("云原神浏览器尚未连接");
        }

        var normalizedFormat = string.Equals(format, "png", StringComparison.OrdinalIgnoreCase) ? "png" : "jpeg";
        object parameters = normalizedFormat == "png"
            ? new { format = "png", fromSurface = true }
            : new { format = "jpeg", quality = Math.Clamp(quality, 10, 100), fromSurface = true };

        var res = await cdp.SendAsync("Page.captureScreenshot", parameters, ct, TimeSpan.FromSeconds(15))
            .ConfigureAwait(false);
        var b64 = res?["data"]?.GetValue<string>();
        if (string.IsNullOrEmpty(b64))
        {
            throw new InvalidOperationException("CDP 截屏返回空数据");
        }
        return Convert.FromBase64String(b64);
    }

    public async Task<WebSdkStatus> RefreshSdkStatusAsync(CancellationToken ct = default)
    {
        var bridge = _inputBridge;
        if (bridge is null || !IsConnected)
        {
            _isGameReady = false;
            return _lastSdkStatus = new WebSdkStatus(null, null, "not connected");
        }

        await bridge.EnsureInjectedAsync(ct).ConfigureAwait(false);
        var st = await bridge.GetStatusAsync(ct).ConfigureAwait(false);
        _lastSdkStatus = st;
        if (st.IsReady)
        {
            _consecutiveNotReady = 0;
            _isGameReady = true;
        }
        else if (_isGameReady)
        {
            _consecutiveNotReady++;
            if (_consecutiveNotReady >= 3)
            {
                _isGameReady = false;
            }
        }
        return st;
    }

    private void StartStatusPollingLocked()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        _pollTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await RefreshSdkStatusAsync(token).ConfigureAwait(false);
                    var activeCdp = _cdp;
                    if (activeCdp is not null && activeCdp.IsConnected)
                    {
                        await CloudGenshinLoginService.TryAcceptMainPageAgreementModalAsync(activeCdp, _logger, token)
                            .ConfigureAwait(false);
                        await CloudGenshinLoginService.TryDismissCloudOverlaysBackgroundAsync(activeCdp, _logger, token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "轮询 ys-input-inject 状态异常");
                }

                try
                {
                    await Task.Delay(1500, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, CancellationToken.None);
    }

    private async Task ApplyChineseLocaleOverridesAsync(CdpClient cdp, CancellationToken ct)
    {
        try
        {
            await cdp.SendAsync("Emulation.setLocaleOverride", new { locale = "zh-CN" }, ct, TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CDP Emulation.setLocaleOverride(zh-CN) 跳过");
        }

        try
        {
            string? ua = null;
            try
            {
                ua = (await cdp.EvaluateJsonAsync("navigator.userAgent || ''", false, ct, TimeSpan.FromSeconds(3))
                    .ConfigureAwait(false))?.GetValue<string>();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(ua))
            {
                await cdp.SendAsync("Emulation.setUserAgentOverride", new
                {
                    userAgent = ua,
                    acceptLanguage = "zh-CN,zh;q=0.9"
                }, ct, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CDP Emulation.setUserAgentOverride(acceptLanguage=zh-CN) 跳过");
        }
    }

    private async Task LaunchOwnedChromiumLockedAsync(string dataDir, string accountTag, CancellationToken ct)
    {
        var browserPath = DetectBrowserPath()
            ?? throw new InvalidOperationException("未找到可用的 Chromium/Chrome 可执行文件，请安装 chromium 或设置 BGI_BROWSER_PATH");

        var profileDir = Path.Combine(ResolveProfileRoot(dataDir), accountTag);
        Directory.CreateDirectory(profileDir);
        CleanProfileLocks(profileDir);

        _ownedCdpPort = AllocateFreeLoopbackPort();
        var headless = !string.Equals(Environment.GetEnvironmentVariable("BGI_HEADLESS"), "false", StringComparison.OrdinalIgnoreCase);
        var muteAudio = !string.Equals(Environment.GetEnvironmentVariable("BGI_MUTE_AUDIO"), "false", StringComparison.OrdinalIgnoreCase);

        var args = new List<string>
        {
            "--remote-debugging-address=127.0.0.1",
            $"--remote-debugging-port={_ownedCdpPort}",
            "--remote-allow-origins=*",
            $"--user-data-dir={profileDir}",
            $"--window-size={TargetWidth},{TargetHeight}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-blink-features=AutomationControlled",
            "--force-device-scale-factor=1",
            "--force-color-profile=srgb",
            "--webrtc-ip-handling-policy=default",
            "--disable-background-networking",
            "--disable-background-timer-throttling",
            "--disable-renderer-backgrounding",
            "--disable-backgrounding-occluded-windows",
            "--disable-features=CalculateNativeWinOcclusion",
            "--disable-dev-shm-usage",
            "--autoplay-policy=no-user-gesture-required",
            "--lang=zh-CN",
            "--accept-lang=zh-CN,zh",
        };
        if (!OperatingSystem.IsWindows())
        {
            args.Add("--no-sandbox");
            args.Add("--disable-setuid-sandbox");
        }
        if (headless) args.Add("--headless=new");
        if (muteAudio) args.Add("--mute-audio");
        args.Add("about:blank");

        var psi = new ProcessStartInfo
        {
            FileName = browserPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["LANGUAGE"] = "zh_CN:zh";
        if (string.IsNullOrWhiteSpace(psi.Environment.TryGetValue("LANG", out var curLang) ? curLang : null)
            || string.Equals(curLang, "C", StringComparison.OrdinalIgnoreCase)
            || string.Equals(curLang, "POSIX", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment["LANG"] = "zh_CN.UTF-8";
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        _logger.LogInformation("启动独立无头 Chromium: {Path} (port={Port}, profile={Profile})", browserPath, _ownedCdpPort, profileDir);
        lock (_stderrLock)
        {
            _ownedBrowserStderrTail.Clear();
        }
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Chromium 进程");
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            lock (_stderrLock)
            {
                _ownedBrowserStderrTail.Enqueue(e.Data);
                while (_ownedBrowserStderrTail.Count > 30)
                {
                    _ownedBrowserStderrTail.Dequeue();
                }
            }
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _ownedBrowserProcess = proc;
        _activeCdpHttpUrl = $"http://127.0.0.1:{_ownedCdpPort}";

        // 等待 CDP 端口就绪
        var deadline = Environment.TickCount64 + 20_000;
        string? lastProbeError = null;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                string stderr;
                lock (_stderrLock)
                {
                    stderr = string.Join(Environment.NewLine, _ownedBrowserStderrTail);
                }
                throw new InvalidOperationException($"Chromium 启动后提前退出 (exit={proc.ExitCode}): {stderr}");
            }
            try
            {
                using var resp = await _http.GetAsync($"{_activeCdpHttpUrl}/json/version", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
                lastProbeError = $"HTTP {(int)resp.StatusCode}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastProbeError = ex.GetBaseException().Message;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        string timeoutStderr;
        lock (_stderrLock)
        {
            timeoutStderr = string.Join(" | ", _ownedBrowserStderrTail);
        }
        throw new TimeoutException(
            $"等待 Chromium CDP 就绪超时 ({_activeCdpHttpUrl}, last_probe={lastProbeError ?? "none"}, stderr={timeoutStderr})");
    }

    private async Task<(string TargetId, string WsUrl, string CurrentUrl)> AcquireCloudPageTargetAsync(
        string cdpHttpUrl,
        CancellationToken ct)
    {
        using var listResp = await _http.GetAsync($"{cdpHttpUrl}/json/list", ct).ConfigureAwait(false);
        var listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!listResp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"查询 CDP 页面列表失败 (HTTP {(int)listResp.StatusCode}): {listJson}");
        }
        var list = JsonNode.Parse(listJson) as JsonArray ?? new JsonArray();

        // 优先复用已打开的云原神页面，其次复用普通空白/网页 page（跳过 devtools:// 与扩展页）
        JsonObject? cloudTarget = null;
        JsonObject? fallbackPage = null;
        foreach (var item in list.OfType<JsonObject>())
        {
            var type = item["type"]?.GetValue<string>();
            var ws = item["webSocketDebuggerUrl"]?.GetValue<string>();
            if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(ws))
            {
                continue;
            }
            var url = item["url"]?.GetValue<string>() ?? string.Empty;
            if (url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (url.Contains("ys.mihoyo.com/cloud", StringComparison.OrdinalIgnoreCase))
            {
                cloudTarget = item;
                break;
            }
            fallbackPage ??= item;
        }

        var chosen = cloudTarget ?? fallbackPage;
        if (chosen is null)
        {
            // 新建一个空白页（兼容新旧版 Chromium 的 PUT/GET /json/new）
            using var putReq = new HttpRequestMessage(HttpMethod.Put, $"{cdpHttpUrl}/json/new?about:blank");
            using var putResp = await _http.SendAsync(putReq, ct).ConfigureAwait(false);
            string body;
            int statusCode;
            if ((int)putResp.StatusCode == 405)
            {
                using var getResp = await _http.GetAsync($"{cdpHttpUrl}/json/new?about:blank", ct).ConfigureAwait(false);
                statusCode = (int)getResp.StatusCode;
                body = await getResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            else
            {
                statusCode = (int)putResp.StatusCode;
                body = await putResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            if (statusCode < 200 || statusCode >= 300)
            {
                throw new InvalidOperationException($"创建 Chromium 标签页失败 (HTTP {statusCode}): {body}");
            }
            chosen = JsonNode.Parse(body) as JsonObject
                ?? throw new InvalidOperationException($"创建 Chromium 标签页返回无效 JSON: {body}");
        }

        var id = chosen["id"]?.GetValue<string>() ?? string.Empty;
        var wsUrl = chosen["webSocketDebuggerUrl"]?.GetValue<string>()
                    ?? throw new InvalidOperationException("CDP 目标缺少 webSocketDebuggerUrl");
        var currentUrl = chosen["url"]?.GetValue<string>() ?? string.Empty;
        return (id, wsUrl, currentUrl);
    }

    private async Task DisconnectLockedAsync(bool killOwnedProcess)
    {
        _isGameReady = false;
        _consecutiveNotReady = 0;
        _lastSdkStatus = new WebSdkStatus(null, null, "disconnected");

        if (_pollCts is not null)
        {
            try { _pollCts.Cancel(); } catch { }
            if (_pollTask is not null)
            {
                try { await _pollTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
            _pollCts.Dispose();
            _pollCts = null;
            _pollTask = null;
        }

        _inputBridge?.Dispose();
        _inputBridge = null;

        if (_cdp is not null)
        {
            var cdpToClose = _cdp;
            if (cdpToClose.IsConnected)
            {
                // 在退回 about:blank / 断开连接前，将米哈游域下会话 Cookie（expires <= 0）提升为持久化 Cookie，
                // 避免 :9223 登录浏览器关闭后 :9222 任务浏览器丢失登录态（使用 Storage.getCookies/setCookies，无需 Network.enable）。
                try
                {
                    await PersistMihoyoSessionCookiesCoreAsync(cdpToClose, force: true, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "断开 CDP 前持久化米哈游会话 Cookie 跳过");
                }

                // 清理新文档注入脚本、恢复共享视口，并在共享 CDP 分离时退回 about:blank 停止 WebRTC 流
                foreach (var scriptId in _registeredNewDocScriptIds)
                {
                    try
                    {
                        await cdpToClose.SendAsync("Page.removeScriptToEvaluateOnNewDocument", new { identifier = scriptId },
                            CancellationToken.None, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch { }
                }

                try
                {
                    await cdpToClose.SendAsync("Emulation.clearDeviceMetricsOverride", null,
                        CancellationToken.None, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch { }

                try
                {
                    await cdpToClose.SendAsync("Emulation.setLocaleOverride", new { locale = "" },
                        CancellationToken.None, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch { }

                if (!killOwnedProcess)
                {
                    try
                    {
                        await cdpToClose.SendAsync("Page.navigate", new { url = "about:blank" },
                            CancellationToken.None, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch { }
                }
                else if (_ownedBrowserProcess is not null && !_ownedBrowserProcess.HasExited)
                {
                    // 独立模式下先优雅发送 Browser.close，使 Chromium 将 Cookies/LocalStorage SQLite WAL 刷盘
                    try
                    {
                        await cdpToClose.SendAsync("Browser.close", null,
                            CancellationToken.None, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch { }
                }
            }

            _registeredNewDocScriptIds.Clear();
            await cdpToClose.DisposeAsync().ConfigureAwait(false);
            _cdp = null;
        }
        else
        {
            _registeredNewDocScriptIds.Clear();
        }

        Interlocked.Exchange(ref _lastNavigatedTickMs, long.MinValue);
        Interlocked.Exchange(ref _lastCookiePersistTickMs, long.MinValue);

        if (killOwnedProcess && _ownedBrowserProcess is not null)
        {
            try
            {
                if (!_ownedBrowserProcess.HasExited)
                {
                    try
                    {
                        await _ownedBrowserProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    }
                    catch (TimeoutException) { }
                }
                if (!_ownedBrowserProcess.HasExited)
                {
                    _ownedBrowserProcess.Kill(entireProcessTree: true);
                    await _ownedBrowserProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                _ownedBrowserProcess.Dispose();
                _ownedBrowserProcess = null;
            }
        }
    }

    /// <summary>
    /// 推进米哈游域下所有会话 Cookie（<c>session == true</c> 或 <c>expires &lt;= 0</c>）为持久化 Cookie，
    /// 防止 <c>:9223</c> 登录 Chromium 关闭后重启 <c>:9222</c> 任务 Chromium 导致会话 Cookie 丢失。
    /// 直接使用 CDP <c>Storage.getCookies</c> / <c>Storage.setCookies</c>，无需启用 <c>Network.enable</c>。
    /// </summary>
    public async Task<int> PersistMihoyoSessionCookiesIfNeededAsync(bool force = false, CancellationToken ct = default)
    {
        var cdp = _cdp;
        if (cdp is null || !cdp.IsConnected)
        {
            return 0;
        }
        return await PersistMihoyoSessionCookiesCoreAsync(cdp, force, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 通过 CDP <c>Storage.getCookies</c> 检查当前浏览器上下文是否已持有有效的米哈游通行证/云游戏认证 Cookie。
    /// </summary>
    public async Task<bool> HasMihoyoAuthCookiesAsync(CancellationToken ct = default)
    {
        var cdp = _cdp;
        if (cdp is null || !cdp.IsConnected)
        {
            return false;
        }

        try
        {
            var resp = await cdp.SendAsync("Storage.getCookies", null, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var cookies = resp?["cookies"] as JsonArray;
            return HasMihoyoAuthCookieInArray(cookies, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "查询米哈游认证 Cookie 失败");
            return false;
        }
    }

    private async Task<int> PersistMihoyoSessionCookiesCoreAsync(CdpClient cdp, bool force, CancellationToken ct)
    {
        var nowTick = Environment.TickCount64;
        var lastTick = Interlocked.Read(ref _lastCookiePersistTickMs);
        if (!force && lastTick != long.MinValue && nowTick - lastTick < CookiePersistThrottleMs)
        {
            return 0;
        }

        JsonNode? resp;
        try
        {
            resp = await cdp.SendAsync("Storage.getCookies", null, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Storage.getCookies 失败，跳过会话 Cookie 持久化");
            return 0;
        }

        var rawCookies = resp?["cookies"] as JsonArray;
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var targetExpires = DateTimeOffset.UtcNow.AddDays(SessionCookiePersistDays).ToUnixTimeSeconds();
        var (toPromote, promotedNames) = BuildSessionCookiePromotionPayloads(rawCookies, nowUnix, targetExpires);
        if (toPromote.Count == 0)
        {
            Interlocked.Exchange(ref _lastCookiePersistTickMs, Environment.TickCount64);
            return 0;
        }

        var promotedCount = 0;
        try
        {
            await cdp.SendAsync("Storage.setCookies", new JsonObject { ["cookies"] = toPromote }, ct, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            promotedCount = toPromote.Count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception batchEx)
        {
            _logger.LogDebug(batchEx, "批量 Storage.setCookies 失败，回退逐条持久化 ({Count} 个)", toPromote.Count);
            foreach (var item in toPromote.OfType<JsonObject>())
            {
                if (await TrySetSingleCookieAsync(cdp, item, ct).ConfigureAwait(false))
                {
                    promotedCount++;
                }
            }
        }

        Interlocked.Exchange(ref _lastCookiePersistTickMs, Environment.TickCount64);
        if (promotedCount > 0)
        {
            _logger.LogInformation(
                "已将 {Count} 个米哈游会话 Cookie 持久化 ({Days} 天, pool={Pool}, account={Account}, names={Names})",
                promotedCount, SessionCookiePersistDays, PoolName, _activeAccountTag, string.Join(",", promotedNames.Take(12)));
        }
        return promotedCount;
    }

    private async Task<bool> TrySetSingleCookieAsync(CdpClient cdp, JsonObject cookieParam, CancellationToken ct)
    {
        try
        {
            var payload = new JsonObject { ["cookies"] = new JsonArray(cookieParam.DeepClone()) };
            await cdp.SendAsync("Storage.setCookies", payload, ct, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (cookieParam.ContainsKey("partitionKey"))
            {
                try
                {
                    var stripped = cookieParam.DeepClone().AsObject();
                    stripped.Remove("partitionKey");
                    var payload = new JsonObject { ["cookies"] = new JsonArray(stripped) };
                    await cdp.SendAsync("Storage.setCookies", payload, ct, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch { }
            }
            return false;
        }
    }

    private async Task WaitForCloudDocumentReadyAsync(CdpClient cdp, TimeSpan maxWait, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)Math.Max(500, maxWait.TotalMilliseconds);
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ready = await cdp.EvaluateJsonAsync(
                    "(() => /ys\\.mihoyo\\.com\\/cloud/i.test(location.href || '') && (document.readyState === 'interactive' || document.readyState === 'complete'))()",
                    awaitPromise: false,
                    ct,
                    TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (ready?.GetValue<bool>() == true)
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 导航切换执行上下文期间忽略瞬态求值异常
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    public static bool IsMihoyoCookieDomain(string? rawDomain)
    {
        if (string.IsNullOrWhiteSpace(rawDomain)) return false;
        var host = rawDomain.Trim().TrimStart('.').ToLowerInvariant();
        if (host.Length == 0) return false;
        foreach (var suffix in MihoyoCookieDomainSuffixes)
        {
            if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasMihoyoAuthCookieInArray(JsonArray? rawCookies, long nowUnixSeconds)
    {
        if (rawCookies is null) return false;
        foreach (var item in rawCookies.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValue<string>() ?? string.Empty;
            var value = item["value"]?.GetValue<string>() ?? string.Empty;
            var domain = item["domain"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value) || !IsMihoyoCookieDomain(domain))
            {
                continue;
            }

            var isSession = item["session"]?.GetValue<bool>() == true
                            || !TryGetJsonDouble(item["expires"], out var exp)
                            || exp <= 0;
            if (!isSession && TryGetJsonDouble(item["expires"], out var expVal) && expVal <= nowUnixSeconds)
            {
                continue;
            }

            var lowerName = name.ToLowerInvariant();
            foreach (var hint in MihoyoAuthCookieHints)
            {
                if (lowerName.Contains(hint, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static (JsonArray CookiesToSet, List<string> PromotedNames) BuildSessionCookiePromotionPayloads(
        JsonArray? rawCookies,
        long nowUnixSeconds,
        long targetExpiresUnixSeconds)
    {
        var result = new JsonArray();
        var names = new List<string>();
        if (rawCookies is null) return (result, names);

        foreach (var item in rawCookies.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValue<string>() ?? string.Empty;
            var value = item["value"]?.GetValue<string>();
            var rawDomain = item["domain"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value) || !IsMihoyoCookieDomain(rawDomain))
            {
                continue;
            }

            var hasExp = TryGetJsonDouble(item["expires"], out var exp);
            var isSession = item["session"]?.GetValue<bool>() == true || !hasExp || exp <= 0;
            if (!isSession)
            {
                // 已经是持久化 Cookie（无论仍在有效期内还是已过期）均不改动
                _ = nowUnixSeconds;
                continue;
            }

            var path = item["path"]?.GetValue<string>();
            if (string.IsNullOrEmpty(path)) path = "/";
            if (!path.StartsWith('/')) path = "/" + path;

            var secure = item["secure"]?.GetValue<bool>() == true
                         || name.StartsWith("__Secure-", StringComparison.Ordinal)
                         || name.StartsWith("__Host-", StringComparison.Ordinal);
            var httpOnly = item["httpOnly"]?.GetValue<bool>() == true;
            var hostOnly = !rawDomain.StartsWith('.');
            var normalizedHost = rawDomain.TrimStart('.');

            var param = new JsonObject
            {
                ["name"] = name,
                ["value"] = value,
                ["secure"] = secure,
                ["httpOnly"] = httpOnly,
                ["expires"] = targetExpiresUnixSeconds,
            };

            if (name.StartsWith("__Host-", StringComparison.Ordinal))
            {
                // RFC 6265: __Host- Cookie 禁止指定 domain，必须 secure=true 且 path=/
                param["url"] = $"https://{normalizedHost}/";
                param["path"] = "/";
                param["secure"] = true;
            }
            else if (hostOnly)
            {
                // host-only Cookie 通过 url 指定主机并省略 domain，避免 Chromium 将其改写为 .host 产生重复 Cookie
                param["url"] = $"{(secure ? "https" : "http")}://{normalizedHost}{path}";
                param["path"] = path;
            }
            else
            {
                param["domain"] = rawDomain;
                param["path"] = path;
            }

            var sameSite = item["sameSite"]?.GetValue<string>();
            if (sameSite is "Strict" or "Lax" || (sameSite == "None" && secure))
            {
                param["sameSite"] = sameSite;
            }

            var priority = item["priority"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(priority))
            {
                param["priority"] = priority;
            }

            if (item["partitionKey"] is { } partitionKey)
            {
                param["partitionKey"] = partitionKey.DeepClone();
            }

            result.Add(param);
            names.Add(name);
        }

        return (result, names);
    }

    private static bool TryGetJsonDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out value)) return true;
            if (v.TryGetValue<long>(out var l)) { value = l; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i; return true; }
            if (v.TryGetValue<decimal>(out var dec)) { value = (double)dec; return true; }
        }
        value = 0;
        return false;
    }

    private static void CleanProfileLocks(string profileDir)
    {
        foreach (var lockFile in new[] { "SingletonLock", "SingletonSocket", "SingletonCookie", "lockfile" })
        {
            var full = Path.Combine(profileDir, lockFile);
            try
            {
                // Linux 下 Chromium 的 SingletonLock 等锁文件多为悬空符号链接，File.Exists() 会返回 false
                if (File.Exists(full) || new FileInfo(full).LinkTarget is not null)
                {
                    File.Delete(full);
                }
            }
            catch { }
        }
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(closeOwnedBrowser: true).ConfigureAwait(false);
        _http.Dispose();
        _opLock.Dispose();
    }
}

/// <summary>
/// 托管独立登录浏览器会话（当配置 <c>BGI_LOGIN_CDP_URL</c> / <c>CGM_LOGIN_BROWSER_CDP_URL</c> 且与任务 CDP 不同时独立实例化；
/// 否则无缝复用任务 <see cref="CdpBrowserSession"/> 与 <see cref="CloudGenshinLoginService"/>）。
/// </summary>
public sealed class LoginBrowserHolder : IAsyncDisposable
{
    public CdpBrowserSession Session { get; }
    public CloudGenshinLoginService LoginService { get; }
    public bool IsDedicated { get; }

    public LoginBrowserHolder(
        CdpBrowserSession taskSession,
        CloudGenshinLoginService taskLoginService,
        ILogger<CdpBrowserSession> sessionLogger,
        ILogger<CloudGenshinLoginService> loginLogger)
    {
        if (CdpBrowserSession.HasDedicatedLoginCdpUrl())
        {
            IsDedicated = true;
            Session = new CdpBrowserSession(sessionLogger, CdpBrowserSession.ResolveConfiguredLoginCdpUrl, "login");
            LoginService = new CloudGenshinLoginService(Session, loginLogger);
        }
        else
        {
            IsDedicated = false;
            Session = taskSession;
            LoginService = taskLoginService;
        }
    }

    public ValueTask DisposeAsync() => IsDedicated ? Session.DisposeAsync() : ValueTask.CompletedTask;
}
