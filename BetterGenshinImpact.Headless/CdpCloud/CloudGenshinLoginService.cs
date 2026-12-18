using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 云原神（<c>https://ys.mihoyo.com/cloud/</c>）页面状态机与米哈游通行证登录控制器：
/// 对齐 March7thAssistant / SRAServer（米游社扫码登录）与 OK-WW（手机号短信 + 图形验证码交互）。
/// </summary>
public sealed class CloudGenshinLoginService
{
    private readonly CdpBrowserSession _session;
    private readonly ILogger<CloudGenshinLoginService> _logger;
    private byte[]? _lastQrPng;
    private string _lastQrUrl = string.Empty;
    private DateTimeOffset? _lastQrCapturedAt;
    private byte[]? _lastCaptchaPng;
    private string _cachedAccountTag = string.Empty;
    private CloudQuotaInfo? _lastCloudQuota;

    public CloudQuotaInfo? LastCloudQuota => _lastCloudQuota;

    public event Action<CloudQuotaInfo>? QuotaObserved;

    private const string InspectStateJs = """
        (() => {
          const visible = el => {
            if (!el) return false;
            const rects = el.getClientRects();
            if (!rects || !rects.length) return false;
            const style = getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && Number(style.opacity || '1') > 0;
          };
          const hasVisible = sel => {
            try { return Array.from(document.querySelectorAll(sel)).some(visible); } catch (_) { return false; }
          };
          const firstVisibleText = sels => {
            for (const sel of sels) {
              try {
                for (const el of document.querySelectorAll(sel)) {
                  if (visible(el)) {
                    const t = (el.innerText || el.textContent || '').trim();
                    if (t) return t;
                  }
                }
              } catch (_) {}
            }
            return '';
          };
          const findText = keywords => {
            const nodes = document.querySelectorAll('div, span, p, button, h1, h2, h3');
            for (const el of nodes) {
              if (!visible(el)) continue;
              const t = (el.textContent || '').trim();
              if (!t || t.length > 60) continue;
              for (const kw of keywords) {
                if (t.includes(kw)) return t;
              }
            }
            return '';
          };

          const url = location.href || '';
          const readyState = document.readyState || '';
          const onCloudPage = /ys\.mihoyo\.com\/cloud/i.test(url);
          const sdk = window.__ysInputInject?.status ? (() => { try { return window.__ysInputInject.status(); } catch (e) { return { error: String(e) }; } })() : null;
          const rtcOpen = Boolean(sdk && sdk.rtcDataChannelState === 'open' && sdk.gameDataStarted === true);

          const hasLoginIframe = hasVisible('#mihoyo-login-platform-iframe')
            || hasVisible('iframe[src*="user.mihoyo.com"]')
            || hasVisible('iframe[src*="account.mihoyo.com"]')
            || hasVisible('iframe[src*="passport.mihoyo.com"]')
            || hasVisible('iframe[src*="passport-api"]')
            || hasVisible('iframe[src*="mihoyo.com"][src*="login"]');

          // 仅识别真实云游戏视频流（.game-player / #cloud-game-container video / 含 WebRTC srcObject 的大尺寸 video），
          // 避免未登录落地页的背景宣传 <video> 误判为 game_running / logged_in=true。
          const hasWebRtcVideo = (() => {
            try {
              for (const v of document.querySelectorAll('video')) {
                if (!visible(v) || !v.srcObject) continue;
                const r = v.getBoundingClientRect();
                if (r && r.width >= 320 && r.height >= 180) return true;
              }
            } catch (_) {}
            return false;
          })();
          const hasGameVideo = hasVisible('.game-player') || hasVisible('#cloud-game-container video') || hasWebRtcVideo;

          // 仅识别云游戏流加载状态（.game-loading / 正在为您准备游戏），避免 SPA 首屏通用“正在加载”误判 logged_in=true。
          const hasLoading = hasVisible('.game-loading') || Boolean(findText(['正在为您准备游戏']));
          const hasQueue = hasVisible("[class*='waiting-in-queue']") || Boolean(findText(['排队中', '当前排队', '前方还有']));
          const hasSelectQueue = hasVisible("[aria-labelledby*='请选择排队队列']") || Boolean(findText(['请选择排队队列', '快速通道', '普通队列']));
          const hasDisconnected = Boolean(findText(['连接中断', '连接已断开', '重新连接']));
          const enterAvailable = hasVisible('div.wel-card__content--start');
          const enterBtnText = findText(['开始游戏', '进入游戏']) || (enterAvailable ? '开始游戏' : '');

          // 仅匹配明确的米哈游通行证/云游戏账号 ID 元素，避免 [class*="aid"]/[class*="uid"] 误匹配 paid/guide/fluid 等样式。
          const aidText = firstVisibleText([
            'div.user-aid.wel-card__aid',
            '.user-aid',
            '.wel-card__aid',
            '[class*="user-aid"]',
            '[class*="user-uid"]',
            '[class*="account-id"]'
          ]);
          const hasLogout = Boolean(findText(['退出登录', '切换账号']));

          // 仅在位于云原神页面且未显示登录弹窗时，依据真实已提交的登录态标志判定 loggedIn。
          const hasAuthEvidence = rtcOpen || hasGameVideo || hasQueue || hasSelectQueue || hasLoading || Boolean(aidText) || hasLogout;
          const loggedIn = onCloudPage && !hasLoginIframe && hasAuthEvidence;

          let state = 'loading';
          if (!onCloudPage) state = 'loading';
          else if (rtcOpen) state = 'game_running';
          else if (hasDisconnected) state = 'disconnected';
          else if (hasGameVideo) state = 'game_running';
          else if (hasLoading) state = 'game_loading';
          else if (hasSelectQueue) state = 'select_queue';
          else if (hasQueue) state = 'in_queue';
          else if (hasLoginIframe) state = 'login';
          else if (loggedIn && enterBtnText) state = 'signed_in_lobby';
          else if (loggedIn) state = 'lobby';
          else if (enterBtnText) state = 'lobby';

          const walletEl = document.querySelector('.wel-card__content--wallet, .wallet-card, [class*="wallet"]');
          const walletRendered = Boolean(walletEl && visible(walletEl) && (walletEl.innerText || walletEl.textContent || '').trim());
          const walletText = walletRendered
            ? (walletEl.innerText || walletEl.textContent || '').trim().slice(0, 1200)
            : firstVisibleText(['.welcome-wrapper', '.wel-card__content']).slice(0, 1200);
          const freeRaw = firstVisibleText(['.wel-card__content--wallet .wallet-item.ft', '.wallet-item.ft']);
          const paidRaw = firstVisibleText(['.wel-card__content--wallet .wallet-item.coin', '.wallet-item.coin']);
          const passRaw = firstVisibleText([
            '.wel-card__content--wallet .wallet-item.card',
            '.wel-card__content--wallet .wallet-item.pass',
            '.wel-card__content--wallet .wallet-item.vip',
            '.wel-card__content--wallet [class*="pass"]',
            '[class*="changwan"]'
          ]);
          const dialogTexts = [];
          for (const sel of ["[aria-labelledby='温馨提示']", "[role='dialog']", ".el-dialog", ".mhy-dialog", ".el-message-box", "[class*='modal']", "[class*='dialog']"]) {
            try {
              for (const el of document.querySelectorAll(sel)) {
                if (visible(el)) {
                  const t = (el.innerText || el.textContent || '').trim();
                  if (t && !dialogTexts.includes(t)) dialogTexts.push(t.slice(0, 600));
                }
              }
            } catch (_) {}
          }
          const walletSnippet = document.body ? (document.body.innerText || '').slice(0, 2000) : '';
          return {
            url,
            ready_state: readyState,
            state,
            logged_in: loggedIn,
            has_login_iframe: hasLoginIframe,
            aid: aidText,
            enter_text: enterBtnText,
            rtc_state: sdk?.rtcDataChannelState ?? null,
            game_data_started: sdk?.gameDataStarted ?? null,
            sdk_error: sdk?.error ?? null,
            wallet_snippet: walletSnippet,
            wallet_text: walletText,
            wallet_rendered: walletRendered,
            free_raw: freeRaw,
            paid_raw: paidRaw,
            pass_raw: passRaw,
            dialog_text: dialogTexts.join('\n')
          };
        })()
        """;

    public CloudGenshinLoginService(CdpBrowserSession session, ILogger<CloudGenshinLoginService> logger)
    {
        _session = session;
        _logger = logger;
    }

    public void ClearCache()
    {
        _lastQrPng = null;
        _lastQrUrl = string.Empty;
        _lastQrCapturedAt = null;
        _lastCaptchaPng = null;
        _cachedAccountTag = string.Empty;
        _lastCloudQuota = null;
    }

    private void ClearCacheIfAccountChanged(string accountTag)
    {
        var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
        if ((!string.IsNullOrEmpty(_cachedAccountTag) && !string.Equals(_cachedAccountTag, safeTag, StringComparison.Ordinal))
            || !string.Equals(_session.ActiveAccountTag, safeTag, StringComparison.Ordinal))
        {
            ClearCache();
        }
    }

    public async Task<Dictionary<string, object?>> GetStatusAsync(CancellationToken ct = default)
    {
        var effectiveCdpUrl = !string.IsNullOrEmpty(_session.ActiveCdpUrl)
            ? _session.ActiveCdpUrl
            : (_session.ConfiguredCdpUrl ?? string.Empty);

        if (!_session.IsConnected || _session.Client is null)
        {
            return new Dictionary<string, object?>
            {
                ["connected"] = false,
                ["state"] = "not_started",
                ["logged_in"] = false,
                ["game_ready"] = false,
                ["cloud_quota"] = CloudQuotaInfo.Empty(),
                ["pool"] = _session.PoolName,
                ["account_tag"] = _session.ActiveAccountTag,
                ["browser_mode"] = _session.IsSharedCdpMode ? "cdp" : "standalone",
                ["cdp_url"] = effectiveCdpUrl,
                ["has_qrcode"] = _lastQrPng is not null,
                ["qrcode_url"] = _lastQrUrl
            };
        }

        try
        {
            var obj = await _session.Client.EvaluateJsonAsync(InspectStateJs, false, ct, TimeSpan.FromSeconds(8))
                .ConfigureAwait(false) as JsonObject;
            var state = obj?["state"]?.GetValue<string>() ?? "loading";
            var hasLoginIframe = obj?["has_login_iframe"]?.GetValue<bool>() ?? false;
            var loggedIn = (obj?["logged_in"]?.GetValue<bool>() ?? false) && !hasLoginIframe && state != "login";

            // 确认已进入真实登录态时立即将米哈游会话 Cookie 提升为持久化 Cookie，
            // 确保 :9223 登录浏览器关闭后 :9222 任务浏览器能够完整继承登录态。
            if (loggedIn)
            {
                try
                {
                    await _session.PersistMihoyoSessionCookiesIfNeededAsync(force: false, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "登录态确认后持久化米哈游会话 Cookie 跳过");
                }
            }
            var walletSnippet = obj?["wallet_snippet"]?.GetValue<string>() ?? string.Empty;
            var walletText = obj?["wallet_text"]?.GetValue<string>() ?? string.Empty;
            var walletRendered = obj?["wallet_rendered"]?.GetValue<bool>() ?? false;
            var freeRaw = obj?["free_raw"]?.GetValue<string>() ?? string.Empty;
            var paidRaw = obj?["paid_raw"]?.GetValue<string>() ?? string.Empty;
            var passRaw = obj?["pass_raw"]?.GetValue<string>() ?? string.Empty;
            var dialogText = obj?["dialog_text"]?.GetValue<string>() ?? string.Empty;

            CloudQuotaInfo cloudQuota;
            if (!loggedIn || state == "login")
            {
                _lastCloudQuota = null;
                cloudQuota = CloudQuotaInfo.Empty();
            }
            else if (state is "signed_in_lobby" or "lobby" or "select_queue")
            {
                var probed = CloudQuotaInfo.ParseFromText(
                    walletSnippet,
                    freeRaw: freeRaw,
                    paidRaw: paidRaw,
                    passRaw: passRaw,
                    walletText: walletText,
                    dialogText: dialogText,
                    walletRendered: walletRendered);
                if (probed.Checked)
                {
                    _lastCloudQuota = probed;
                    cloudQuota = probed;
                    QuotaObserved?.Invoke(probed);
                }
                else
                {
                    cloudQuota = _lastCloudQuota ?? CloudQuotaInfo.Empty();
                }
            }
            else
            {
                // 已进入排队/加载/游戏画面时，优先检测是否出现明确时长不足弹窗，否则保留大厅探测结果
                var dlgQuota = string.IsNullOrWhiteSpace(dialogText)
                    ? CloudQuotaInfo.Empty()
                    : CloudQuotaInfo.ParseFromText(string.Empty, dialogText: dialogText);
                if (dlgQuota.Exhausted)
                {
                    _lastCloudQuota = dlgQuota;
                    cloudQuota = dlgQuota;
                    QuotaObserved?.Invoke(dlgQuota);
                }
                else
                {
                    cloudQuota = _lastCloudQuota ?? CloudQuotaInfo.Empty();
                }
            }

            return new Dictionary<string, object?>
            {
                ["connected"] = true,
                ["url"] = obj?["url"]?.GetValue<string>() ?? string.Empty,
                ["state"] = state,
                ["logged_in"] = loggedIn,
                ["has_login_iframe"] = hasLoginIframe,
                ["game_ready"] = _session.IsGameReady || state == "game_running",
                ["rtc_data_channel_state"] = obj?["rtc_state"]?.GetValue<string>(),
                ["game_data_started"] = obj?["game_data_started"]?.GetValue<bool>(),
                ["sdk_error"] = obj?["sdk_error"]?.GetValue<string>(),
                ["aid"] = obj?["aid"]?.GetValue<string>() ?? string.Empty,
                ["free_minutes"] = cloudQuota.FreeMinutes,
                ["paid_minutes"] = cloudQuota.PaidMinutes,
                ["cloud_quota"] = cloudQuota,
                ["pool"] = _session.PoolName,
                ["account_tag"] = _session.ActiveAccountTag,
                ["browser_mode"] = _session.IsSharedCdpMode ? "cdp" : "standalone",
                ["cdp_url"] = effectiveCdpUrl,
                ["has_qrcode"] = _lastQrPng is not null,
                ["qrcode_url"] = _lastQrUrl,
                ["qrcode_captured_at"] = _lastQrCapturedAt?.ToString("O")
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "查询云原神页面状态失败");
            return new Dictionary<string, object?>
            {
                ["connected"] = _session.IsConnected,
                ["state"] = "unknown",
                ["logged_in"] = false,
                ["game_ready"] = _session.IsGameReady,
                ["cloud_quota"] = _lastCloudQuota ?? CloudQuotaInfo.Empty(),
                ["error"] = ex.Message,
                ["account_tag"] = _session.ActiveAccountTag
            };
        }
    }

    public async Task<Dictionary<string, object?>> OpenLoginAsync(string dataDir, string accountTag = "default", CancellationToken ct = default)
    {
        ClearCacheIfAccountChanged(accountTag);
        await _session.EnsureStartedAsync(dataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
        var cdp = _session.Client!;

        // 尝试点击页面上的“登录”或“开始游戏”以弹出米哈游通行证登录 iframe
        const string clickLoginJs = """
            (() => {
              if (document.querySelector('#mihoyo-login-platform-iframe')) return 'already_open';
              const targets = ['登录', '立即登录', '开始游戏', '进入游戏'];
              for (const kw of targets) {
                for (const el of document.querySelectorAll('button, div, span, a')) {
                  const t = (el.textContent || '').trim();
                  if (t === kw && el.getClientRects().length) {
                    el.click();
                    return 'clicked:' + kw;
                  }
                }
              }
              return 'not_found';
            })()
            """;
        var action = await cdp.EvaluateJsonAsync(clickLoginJs, false, ct).ConfigureAwait(false);
        await Task.Delay(1200, ct).ConfigureAwait(false);
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        status["open_action"] = action?.GetValue<string>() ?? string.Empty;
        return status;
    }

    public async Task<(byte[] PngBytes, string QrUrl)> CaptureQrCodeAsync(
        string dataDir,
        string accountTag = "default",
        bool forceSwitchTab = true,
        CancellationToken ct = default)
    {
        await OpenLoginAsync(dataDir, accountTag, ct).ConfigureAwait(false);
        var cdp = _session.Client!;

        // 定位登录 iframe 坐标；先截取一次检查是否已在扫码页，避免重复调用时盲点右上角把扫码页切走或误关弹窗
        var rect = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false);
        var png = await CaptureRegionPngAsync(cdp, rect, ct).ConfigureAwait(false);
        var decoded = DecodeQrUrl(png);

        if (forceSwitchTab && string.IsNullOrEmpty(decoded) && rect is not null)
        {
            // 米哈游通行证登录弹窗右上角扫码入口常见偏移（仅在当前未识别到二维码时尝试切换）
            await ClickPageAsync(cdp, rect.Value.X + rect.Value.Width - 36, rect.Value.Y + 36, ct).ConfigureAwait(false);
            await Task.Delay(800, ct).ConfigureAwait(false);

            var rectAfter = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false);
            if (rectAfter is null)
            {
                // 若误触关闭按钮导致弹窗消失，重新打开登录弹窗
                await OpenLoginAsync(dataDir, accountTag, ct).ConfigureAwait(false);
                rectAfter = await FindLoginIframeRectAsync(cdp, ct).ConfigureAwait(false);
            }

            png = await CaptureRegionPngAsync(cdp, rectAfter ?? rect, ct).ConfigureAwait(false);
            decoded = DecodeQrUrl(png);
        }

        _lastQrPng = png;
        _lastQrUrl = decoded;
        _lastQrCapturedAt = DateTimeOffset.UtcNow;
        _cachedAccountTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
        return (png, decoded);
    }

    private static async Task<byte[]> CaptureRegionPngAsync(
        CdpClient cdp,
        (double X, double Y, double Width, double Height)? rect,
        CancellationToken ct)
    {
        object clipParams = rect is { Width: > 100, Height: > 100 } r
            ? new
            {
                format = "png",
                fromSurface = true,
                clip = new { x = r.X, y = r.Y, width = r.Width, height = r.Height, scale = 1 }
            }
            : new { format = "png", fromSurface = true };

        var res = await cdp.SendAsync("Page.captureScreenshot", clipParams, ct, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var b64 = res?["data"]?.GetValue<string>()
                  ?? throw new InvalidOperationException("截取登录二维码失败");
        return Convert.FromBase64String(b64);
    }

    public (byte[]? PngBytes, string QrUrl) GetCachedQrCode()
    {
        if (!string.IsNullOrEmpty(_cachedAccountTag)
            && !string.Equals(_cachedAccountTag, _session.ActiveAccountTag, StringComparison.Ordinal))
        {
            ClearCache();
        }
        return (_lastQrPng, _lastQrUrl);
    }

    public async Task<Dictionary<string, object?>> EnterGameAsync(
        string dataDir,
        string accountTag = "default",
        int waitTimeoutSec = 120,
        CancellationToken ct = default)
    {
        ClearCacheIfAccountChanged(accountTag);
        await _session.EnsureStartedAsync(dataDir, accountTag, navigateIfNeeded: true, ct).ConfigureAwait(false);
        await _session.EnsureInputBridgeAsync(ct).ConfigureAwait(false);
        var cdp = _session.Client!;

        const string clickEnterJs = """
            (() => {
              const keywords = ['进入游戏', '开始游戏', '确认进入', '普通队列', '继续排队', '重新连接'];
              for (const kw of keywords) {
                for (const el of document.querySelectorAll('button, div, span')) {
                  const t = (el.textContent || '').trim();
                  if (t === kw && el.getClientRects().length) {
                    el.click();
                    return kw;
                  }
                }
              }
              return '';
            })()
            """;

        var timeoutMs = Math.Max(5, waitTimeoutSec) * 1000L;
        var deadline = Environment.TickCount64 + timeoutMs;
        var hydrationTracker = new EnterGameHydrationTracker(timeoutMs);
        var enterStartTick = Environment.TickCount64;
        string lastClicked = string.Empty;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await _session.RefreshSdkStatusAsync(ct).ConfigureAwait(false);
            var st = await GetStatusAsync(ct).ConfigureAwait(false);
            var state = st["state"]?.ToString() ?? string.Empty;
            var loggedIn = st.GetValueOrDefault("logged_in") is true;

            if (st.GetValueOrDefault("cloud_quota") is CloudQuotaInfo quota && quota.Exhausted)
            {
                _logger.LogWarning("云原神检测到无畅玩卡且可用时长为 0，提前终止进入游戏: {Summary}", quota.RawSummary);
                st["clicked"] = lastClicked;
                st["exhausted"] = true;
                st["last_result"] = "no_playtime";
                st["message"] = CloudQuotaInfo.NoPlaytimeErrorMessage;
                return st;
            }

            if (st["game_ready"] is true || state == "game_running")
            {
                st["clicked"] = lastClicked;
                return st;
            }

            var elapsedSinceNavMs = _session.LastNavigatedTickMs != long.MinValue
                ? _session.ElapsedSinceNavigationMs
                : Math.Max(0, Environment.TickCount64 - enterStartTick);

            var action = hydrationTracker.Evaluate(state, loggedIn, elapsedSinceNavMs);
            if (action == EnterGameHydrationAction.CheckAuthCookiesForLogin)
            {
                var hasAuthCookies = await _session.HasMihoyoAuthCookiesAsync(ct).ConfigureAwait(false);
                if (hasAuthCookies && !hydrationTracker.ReloadAttempted)
                {
                    _logger.LogInformation(
                        "云原神首次加载出现登录弹窗但检测到已持久化米哈游认证 Cookie，执行一次页面刷新以重新水合登录态...");
                    hydrationTracker.MarkReloaded();
                    await _session.ReloadAsync(ct).ConfigureAwait(false);
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }
                action = EnterGameHydrationAction.AbortLoginRequired;
            }

            if (action == EnterGameHydrationAction.AbortLoginRequired)
            {
                st["clicked"] = lastClicked;
                st["message"] = "当前处于未登录状态，请先完成米游社扫码或短信登录";
                return st;
            }

            if (action == EnterGameHydrationAction.ClickEnter)
            {
                var clicked = (await cdp.EvaluateJsonAsync(clickEnterJs, false, ct).ConfigureAwait(false))?.GetValue<string>() ?? string.Empty;
                if (!string.IsNullOrEmpty(clicked))
                {
                    lastClicked = clicked;
                    if (!loggedIn && state == "lobby")
                    {
                        hydrationTracker.MarkUnhydratedLobbyClicked();
                    }
                    _logger.LogInformation("云原神自动点击按钮: {Button}", clicked);
                }
            }

            await Task.Delay(2000, ct).ConfigureAwait(false);
        }

        var finalSt = await GetStatusAsync(ct).ConfigureAwait(false);
        finalSt["clicked"] = lastClicked;
        finalSt["timeout"] = true;
        return finalSt;
    }

    public async Task<Dictionary<string, object?>> InteractAtPointAsync(
        string action,
        double x,
        double y,
        double? endX = null,
        double? endY = null,
        CancellationToken ct = default)
    {
        var cdp = _session.Client ?? throw new InvalidOperationException("浏览器尚未连接");
        switch (action.ToLowerInvariant())
        {
            case "click":
                await ClickPageAsync(cdp, x, y, ct).ConfigureAwait(false);
                break;
            case "drag":
                await DragPageAsync(cdp, x, y, endX ?? x, endY ?? y, ct).ConfigureAwait(false);
                break;
            case "refresh":
                await cdp.SendAsync("Page.reload", new { ignoreCache = false }, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentException($"不支持的交互动作: {action}");
        }

        await Task.Delay(400, ct).ConfigureAwait(false);
        _lastCaptchaPng = await _session.CaptureScreenshotBytesAsync("png", 90, ct).ConfigureAwait(false);
        _cachedAccountTag = _session.ActiveAccountTag;
        return await GetStatusAsync(ct).ConfigureAwait(false);
    }

    public bool HasCaptchaImage => _lastCaptchaPng is { Length: > 0 };

    public async Task<byte[]> CaptureCaptchaImageAsync(CancellationToken ct = default)
    {
        var png = await _session.CaptureScreenshotBytesAsync("png", 90, ct).ConfigureAwait(false);
        _lastCaptchaPng = png;
        _cachedAccountTag = _session.ActiveAccountTag;
        return png;
    }

    public async Task TypeTextIntoActiveElementAsync(string text, CancellationToken ct = default)
    {
        var cdp = _session.Client ?? throw new InvalidOperationException("浏览器尚未连接");
        await cdp.SendAsync("Input.insertText", new { text }, ct).ConfigureAwait(false);
    }

    private static async Task<(double X, double Y, double Width, double Height)?> FindLoginIframeRectAsync(
        CdpClient cdp,
        CancellationToken ct)
    {
        const string js = """
            (() => {
              const el = document.querySelector('#mihoyo-login-platform-iframe')
                || document.querySelector('iframe[src*="user.mihoyo.com"]')
                || document.querySelector('iframe[src*="account.mihoyo.com"]')
                || document.querySelector('iframe[src*="passport.mihoyo.com"]')
                || document.querySelector('iframe[src*="mihoyo.com"][src*="login"]')
                || document.querySelector('[class*="login-modal"], [class*="login-dialog"]');
              if (!el) return null;
              const r = el.getBoundingClientRect();
              if (!r || r.width < 100 || r.height < 100) return null;
              return { x: r.x, y: r.y, width: r.width, height: r.height };
            })()
            """;
        var obj = await cdp.EvaluateJsonAsync(js, false, ct).ConfigureAwait(false) as JsonObject;
        if (obj is null) return null;
        return (
            obj["x"]?.GetValue<double>() ?? 0,
            obj["y"]?.GetValue<double>() ?? 0,
            obj["width"]?.GetValue<double>() ?? 0,
            obj["height"]?.GetValue<double>() ?? 0
        );
    }

    public static async Task ClickPageAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
        await Task.Delay(50, ct).ConfigureAwait(false);
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
    }

    public static async Task DragPageAsync(CdpClient cdp, double sx, double sy, double ex, double ey, CancellationToken ct)
    {
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = sx, y = sy }, ct).ConfigureAwait(false);
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = sx, y = sy, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
        const int steps = 16;
        for (int i = 1; i <= steps; i++)
        {
            var ratio = (double)i / steps;
            var cx = sx + (ex - sx) * ratio;
            var cy = sy + (ey - sy) * ratio;
            await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = cx, y = cy, buttons = 1 }, ct).ConfigureAwait(false);
            await Task.Delay(18, ct).ConfigureAwait(false);
        }
        await cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = ex, y = ey, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
    }

    public static string DecodeQrUrl(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0) return string.Empty;
        try
        {
            using var img = Cv2.ImDecode(pngBytes, ImreadModes.Grayscale);
            if (img.Empty()) return string.Empty;
            using var detector = new QRCodeDetector();
            var decoded = detector.DetectAndDecode(img, out _);
            return decoded ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

public enum EnterGameHydrationAction
{
    Proceed,
    WaitHydration,
    ClickEnter,
    CheckAuthCookiesForLogin,
    AbortLoginRequired
}

/// <summary>
/// 云原神任务启动阶段 SPA 登录态水合状态机：
/// - 刚导航至 <c>ys.mihoyo.com/cloud</c> 时，避免在用户信息尚未水合前盲点未登录大厅的“开始游戏”按钮触发误弹登录框；
/// - 出现瞬态 <c>login</c> iframe 时要求满足最短水合宽限与连续确认次数，并在持有已持久化米哈游认证 Cookie 时允许一次页面刷新恢复。
/// </summary>
public sealed class EnterGameHydrationTracker
{
    public const long DefaultUnhydratedLobbyGraceMs = 8_000;
    public const long DefaultLoginConfirmMinElapsedMs = 6_000;
    public const int DefaultLoginConfirmMinSamples = 3;

    private readonly long _unhydratedLobbyGraceMs;
    private readonly long _loginConfirmMinElapsedMs;
    private readonly int _loginConfirmMinSamples;
    private int _consecutiveLoginCount;

    public EnterGameHydrationTracker(
        long waitTimeoutMs = 120_000,
        long? unhydratedLobbyGraceMs = null,
        long? loginConfirmMinElapsedMs = null,
        int loginConfirmMinSamples = DefaultLoginConfirmMinSamples)
    {
        var boundedTimeout = Math.Max(5_000, waitTimeoutMs);
        _unhydratedLobbyGraceMs = unhydratedLobbyGraceMs
            ?? Math.Min(DefaultUnhydratedLobbyGraceMs, Math.Max(2_000, boundedTimeout / 3));
        _loginConfirmMinElapsedMs = loginConfirmMinElapsedMs
            ?? Math.Min(DefaultLoginConfirmMinElapsedMs, Math.Max(2_000, boundedTimeout / 3));
        _loginConfirmMinSamples = Math.Max(1, loginConfirmMinSamples);
    }

    public bool ReloadAttempted { get; private set; }
    public bool UnhydratedLobbyClicked { get; private set; }
    public int ConsecutiveLoginCount => _consecutiveLoginCount;

    public void MarkReloaded()
    {
        ReloadAttempted = true;
        _consecutiveLoginCount = 0;
        UnhydratedLobbyClicked = false;
    }

    public void MarkUnhydratedLobbyClicked()
    {
        UnhydratedLobbyClicked = true;
    }

    public EnterGameHydrationAction Evaluate(string state, bool loggedIn, long elapsedSinceNavMs)
    {
        if (loggedIn)
        {
            _consecutiveLoginCount = 0;
            return state is "signed_in_lobby" or "lobby" or "select_queue" or "disconnected"
                ? EnterGameHydrationAction.ClickEnter
                : EnterGameHydrationAction.Proceed;
        }

        if (state == "login")
        {
            _consecutiveLoginCount++;
            if (_consecutiveLoginCount < _loginConfirmMinSamples || elapsedSinceNavMs < _loginConfirmMinElapsedMs)
            {
                return EnterGameHydrationAction.WaitHydration;
            }
            return ReloadAttempted
                ? EnterGameHydrationAction.AbortLoginRequired
                : EnterGameHydrationAction.CheckAuthCookiesForLogin;
        }

        _consecutiveLoginCount = 0;

        if (state == "lobby")
        {
            if (elapsedSinceNavMs < _unhydratedLobbyGraceMs)
            {
                return EnterGameHydrationAction.WaitHydration;
            }
            return UnhydratedLobbyClicked
                ? EnterGameHydrationAction.WaitHydration
                : EnterGameHydrationAction.ClickEnter;
        }

        if (state == "disconnected")
        {
            return EnterGameHydrationAction.ClickEnter;
        }

        return EnterGameHydrationAction.WaitHydration;
    }
}
