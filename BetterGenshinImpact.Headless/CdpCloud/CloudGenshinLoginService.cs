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
          const sdk = window.__ysInputInject?.status ? (() => { try { return window.__ysInputInject.status(); } catch (e) { return { error: String(e) }; } })() : null;
          const rtcOpen = sdk && sdk.rtcDataChannelState === 'open' && sdk.gameDataStarted === true;

          const hasLoginIframe = hasVisible('#mihoyo-login-platform-iframe') || hasVisible('iframe[src*="mihoyo.com"]');
          const hasGameVideo = hasVisible('video') || hasVisible('.game-player') || hasVisible('#cloud-game-container video');
          const hasLoading = hasVisible('.game-loading') || Boolean(findText(['正在加载', '正在为您准备游戏']));
          const hasQueue = hasVisible("[class*='queue']") || Boolean(findText(['排队中', '当前排队', '前方还有']));
          const hasSelectQueue = Boolean(findText(['请选择排队队列', '快速通道', '普通队列']));
          const hasDisconnected = Boolean(findText(['连接中断', '连接已断开', '重新连接']));
          const enterBtnText = findText(['开始游戏', '进入游戏']);
          const aidEl = document.querySelector('.user-aid, .wel-card__aid, [class*="uid"], [class*="aid"]');
          const aidText = aidEl && visible(aidEl) ? (aidEl.textContent || '').trim() : '';
          const hasLogout = Boolean(findText(['退出登录', '切换账号']));
          const loggedIn = rtcOpen || hasGameVideo || hasQueue || hasLoading || Boolean(aidText) || hasLogout;

          let state = 'loading';
          if (rtcOpen) state = 'game_running';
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
            var loggedIn = obj?["logged_in"]?.GetValue<bool>() ?? false;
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
                ["has_login_iframe"] = obj?["has_login_iframe"]?.GetValue<bool>() ?? false,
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

        var deadline = Environment.TickCount64 + Math.Max(5, waitTimeoutSec) * 1000L;
        string lastClicked = string.Empty;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await _session.RefreshSdkStatusAsync(ct).ConfigureAwait(false);
            var st = await GetStatusAsync(ct).ConfigureAwait(false);
            var state = st["state"]?.ToString() ?? string.Empty;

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
            if (state == "login")
            {
                st["clicked"] = lastClicked;
                st["message"] = "当前处于未登录状态，请先完成米游社扫码或短信登录";
                return st;
            }

            if (state is "signed_in_lobby" or "lobby" or "select_queue" or "disconnected")
            {
                var clicked = (await cdp.EvaluateJsonAsync(clickEnterJs, false, ct).ConfigureAwait(false))?.GetValue<string>() ?? string.Empty;
                if (!string.IsNullOrEmpty(clicked))
                {
                    lastClicked = clicked;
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
                || document.querySelector('iframe[src*="mihoyo.com"]')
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
