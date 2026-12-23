using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Headless.CdpCloud;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.Headless.NativeCloud;

/// <summary>
/// 纯 HTTP 米哈游通行证网页扫码登录控制器（零 Chromium）：
/// 走 <c>passport-api.mihoyo.com/account/ma-cn-passport/web/createQRLogin</c> 与
/// <c>queryQRLoginStatus</c>，扫码确认后自动通过 <c>webVerifyForGame</c> + <c>webLogin</c>
/// 换取云原神 <c>combo_token</c> 并持久化 <see cref="MihoyoCloudCredentials"/>（含 <c>PassportCookies</c>）。
/// </summary>
public sealed class NativePassportQrLoginService : IDisposable
{
    private const string PassportBaseUrl = MihoyoGenshinCloudHttpClient.DefaultPassportApiBaseUrl;
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly MihoyoGenshinCloudHttpClient _mihoyoClient;
    private readonly ILogger? _logger;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string _accountTag = "default";
    private string _ticket = string.Empty;
    private string _qrUrl = string.Empty;
    private string _lifecycleId = string.Empty;
    private string _deviceId = string.Empty;
    private string _deviceFp = string.Empty;
    private Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private byte[]? _qrPng;
    private string _lastQrStatus = string.Empty;
    private long _lastPollTick;
    private bool _loggedIn;
    private string _aid = string.Empty;
    private CloudQuotaInfo? _lastQuota;
    private string _lastError = string.Empty;

    public NativePassportQrLoginService(MihoyoGenshinCloudHttpClient mihoyoClient, ILogger? logger = null)
    {
        _mihoyoClient = mihoyoClient ?? throw new ArgumentNullException(nameof(mihoyoClient));
        _logger = logger;
        _http = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public (byte[]? Png, string Url) GetCachedQrCode() => (_qrPng, _qrUrl);

    public void Clear()
    {
        _ticket = string.Empty;
        _qrUrl = string.Empty;
        _qrPng = null;
        _lastQrStatus = string.Empty;
        _lastError = string.Empty;
        _loggedIn = false;
        _lastQuota = null;
    }

    public async Task<Dictionary<string, object?>> OpenLoginAsync(string dataDir, string accountTag, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
            if (!string.Equals(_accountTag, safeTag, StringComparison.Ordinal))
            {
                Clear();
                _accountTag = safeTag;
            }
            var (loggedIn, quota, aid) = await VerifyExistingLoginLockedAsync(dataDir, safeTag, ct).ConfigureAwait(false);
            _loggedIn = loggedIn;
            _lastQuota = quota;
            _aid = aid;
            return BuildStatusLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(byte[] Png, string Url, bool AlreadyLoggedIn)> StartQrCodeAsync(
        string dataDir,
        string accountTag,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
            if (!string.Equals(_accountTag, safeTag, StringComparison.Ordinal))
            {
                Clear();
                _accountTag = safeTag;
            }

            if (!forceRefresh)
            {
                var (loggedIn, quota, aid) = await VerifyExistingLoginLockedAsync(dataDir, safeTag, ct).ConfigureAwait(false);
                if (loggedIn)
                {
                    _loggedIn = true;
                    _lastQuota = quota;
                    _aid = aid;
                    _ticket = string.Empty;
                    return (Array.Empty<byte>(), string.Empty, true);
                }
            }

            var existing = MihoyoCloudCredentials.LoadEffective(dataDir, safeTag);
            _deviceId = !string.IsNullOrWhiteSpace(existing.DeviceId) ? existing.DeviceId : Guid.NewGuid().ToString("D");
            _deviceFp = !string.IsNullOrWhiteSpace(existing.DeviceFp) ? existing.DeviceFp : GenerateDeviceFp();
            _lifecycleId = GenerateLifecycleId();
            _cookies = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["_MHYUUID"] = _deviceId,
                ["DEVICEFP"] = _deviceFp,
                ["MIHOYO_LOGIN_PLATFORM_LIFECYCLE_ID"] = _lifecycleId
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{PassportBaseUrl}/account/ma-cn-passport/web/createQRLogin")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            ApplyPassportQrHeaders(req);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            MergeSetCookies(resp);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var root = JsonNode.Parse(text) as JsonObject
                       ?? throw new InvalidOperationException("createQRLogin 返回非 JSON 对象");
            var retcode = root["retcode"]?.GetValue<int>() ?? -1;
            if (retcode != 0)
            {
                var msg = root["message"]?.GetValue<string>() ?? string.Empty;
                _lastError = $"createQRLogin 失败 (retcode={retcode}): {msg}";
                throw new InvalidOperationException(_lastError);
            }

            var data = root["data"] as JsonObject ?? new JsonObject();
            var url = data["url"]?.GetValue<string>()?.Trim() ?? string.Empty;
            var ticket = data["ticket"]?.GetValue<string>()?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(ticket))
            {
                _lastError = "createQRLogin 未返回 url/ticket";
                throw new InvalidOperationException(_lastError);
            }

            var png = RenderQrPngBytes(url);
            _ticket = ticket;
            _qrUrl = url;
            _qrPng = png;
            _lastQrStatus = "Created";
            _lastPollTick = Environment.TickCount64;
            _loggedIn = false;
            _lastError = string.Empty;
            return (png, url, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Dictionary<string, object?>> GetStatusAsync(string dataDir, string? accountTag = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(accountTag))
            {
                var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
                if (!string.Equals(_accountTag, safeTag, StringComparison.Ordinal))
                {
                    Clear();
                    _accountTag = safeTag;
                }
            }

            if (!string.IsNullOrEmpty(_ticket) && !_loggedIn)
            {
                var now = Environment.TickCount64;
                if (now - _lastPollTick >= 1500)
                {
                    _lastPollTick = now;
                    await PollQrTicketLockedAsync(dataDir, ct).ConfigureAwait(false);
                }
            }
            else if (!_loggedIn)
            {
                var (loggedIn, quota, aid) = await VerifyExistingLoginLockedAsync(dataDir, _accountTag, ct).ConfigureAwait(false);
                _loggedIn = loggedIn;
                _lastQuota = quota;
                _aid = aid;
            }

            return BuildStatusLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PollQrTicketLockedAsync(string dataDir, CancellationToken ct)
    {
        try
        {
            var body = new JsonObject { ["ticket"] = _ticket }.ToJsonString();
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{PassportBaseUrl}/account/ma-cn-passport/web/queryQRLoginStatus")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            ApplyPassportQrHeaders(req);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            MergeSetCookies(resp);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (JsonNode.Parse(text) is not JsonObject root) return;
            var retcode = root["retcode"]?.GetValue<int>() ?? -1;
            if (retcode != 0)
            {
                _lastError = $"queryQRLoginStatus 失败 (retcode={retcode})";
                return;
            }

            var status = root["data"]?["status"]?.GetValue<string>() ?? "Created";
            _lastQrStatus = status;
            if (string.Equals(status, "Confirmed", StringComparison.OrdinalIgnoreCase))
            {
                var items = _cookies
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    .Select(kv => new ChromiumCookieEntry(".mihoyo.com", kv.Key, kv.Value, "/", 0, true, false))
                    .ToList();
                var snap = new ChromiumMihoyoCookieSnapshot("passport_qr", items, _deviceId, _deviceFp);
                var creds = await _mihoyoClient.BootstrapFromCookiesAsync(snap, null, ct).ConfigureAwait(false);
                if (creds is { IsComplete: true })
                {
                    MihoyoCloudCredentials.SaveToDisk(dataDir, _accountTag, creds);
                    _loggedIn = true;
                    _aid = creds.ResolveAid();
                    _ticket = string.Empty;
                    _lastError = string.Empty;
                    try
                    {
                        await _mihoyoClient.LoginAsync(creds, ct).ConfigureAwait(false);
                        await _mihoyoClient.ClaimRewardNotificationsAsync(creds, ct).ConfigureAwait(false);
                        var wallet = await _mihoyoClient.GetWalletAsync(creds, ct).ConfigureAwait(false);
                        _lastQuota = wallet.Quota;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger?.LogDebug(ex, "原生扫码确认后刷新钱包失败");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastError = ex.Message;
            _logger?.LogDebug(ex, "原生扫码轮询异常");
        }
    }

    private async Task<(bool LoggedIn, CloudQuotaInfo? Quota, string Aid)> VerifyExistingLoginLockedAsync(
        string dataDir,
        string accountTag,
        CancellationToken ct)
    {
        try
        {
            var creds = MihoyoCloudCredentials.LoadEffective(dataDir, accountTag);
            if (!creds.IsComplete)
            {
                var refreshed = await _mihoyoClient
                    .TryBootstrapFromSavedCookiesOrChromiumAsync(dataDir, accountTag, creds, ct)
                    .ConfigureAwait(false);
                if (refreshed is not { IsComplete: true })
                {
                    return (false, null, string.Empty);
                }
                creds = refreshed;
            }

            try
            {
                await _mihoyoClient.LoginAsync(creds, ct).ConfigureAwait(false);
            }
            catch (MihoyoApiException)
            {
                var refreshed = await _mihoyoClient
                    .TryBootstrapFromSavedCookiesOrChromiumAsync(dataDir, accountTag, creds, ct)
                    .ConfigureAwait(false);
                if (refreshed is not { IsComplete: true })
                {
                    return (false, null, string.Empty);
                }
                creds = refreshed;
                await _mihoyoClient.LoginAsync(creds, ct).ConfigureAwait(false);
            }

            await _mihoyoClient.ClaimRewardNotificationsAsync(creds, ct).ConfigureAwait(false);
            var wallet = await _mihoyoClient.GetWalletAsync(creds, ct).ConfigureAwait(false);
            return (true, wallet.Quota, creds.ResolveAid());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "校验云原神原生登录态失败");
            return (false, null, string.Empty);
        }
    }

    private Dictionary<string, object?> BuildStatusLocked()
    {
        var qrExpired = _lastQrStatus is "Expired" or "Failed" or "Disabled" or "Cancel" or "Cancelled";
        var qrScanned = string.Equals(_lastQrStatus, "Scanned", StringComparison.OrdinalIgnoreCase);
        var hasQr = _qrPng is { Length: > 0 } && !string.IsNullOrEmpty(_ticket) && !_loggedIn;
        var stage = _loggedIn
            ? "logged_in"
            : qrScanned
                ? "qr_scanned"
                : qrExpired
                    ? "qr_expired"
                    : hasQr
                        ? "qr_ready"
                        : "login";

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["connected"] = true,
            ["logged_in"] = _loggedIn,
            ["state"] = _loggedIn ? "signed_in_lobby" : "login",
            ["stage"] = stage,
            ["account_tag"] = _accountTag,
            ["aid"] = _aid,
            ["has_qrcode"] = hasQr,
            ["qrcode_available"] = hasQr,
            ["qr_available"] = hasQr,
            ["qr_visible"] = hasQr,
            ["qr_scanned"] = qrScanned,
            ["qr_expired"] = qrExpired,
            ["qrcode_url"] = _qrUrl,
            ["qr_link"] = _qrUrl,
            ["cloud_quota"] = _lastQuota ?? CloudQuotaInfo.Empty(),
            ["native_qr"] = true,
            ["error_message"] = _lastError
        };
    }

    private void ApplyPassportQrHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Origin", "https://user.mihoyo.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://user.mihoyo.com/");
        req.Headers.TryAddWithoutValidation("x-rpc-app_id", MihoyoGenshinCloudHttpClient.DefaultLoginPlatformAppId);
        req.Headers.TryAddWithoutValidation("x-rpc-client_type", MihoyoGenshinCloudHttpClient.DefaultPassportClientType);
        req.Headers.TryAddWithoutValidation("x-rpc-device_id", _deviceId);
        req.Headers.TryAddWithoutValidation("x-rpc-device_fp", _deviceFp);
        req.Headers.TryAddWithoutValidation("x-rpc-device_model", "Chrome%20131.0.0.0");
        req.Headers.TryAddWithoutValidation("x-rpc-device_name", "Chrome");
        req.Headers.TryAddWithoutValidation("x-rpc-device_os", "Windows%2010%2064-bit");
        req.Headers.TryAddWithoutValidation("x-rpc-game_biz", MihoyoGenshinCloudHttpClient.DefaultGameBiz);
        req.Headers.TryAddWithoutValidation("x-rpc-language", "zh-cn");
        req.Headers.TryAddWithoutValidation("x-rpc-lifecycle_id", _lifecycleId);
        req.Headers.TryAddWithoutValidation("x-rpc-sdk_version", MihoyoGenshinCloudHttpClient.DefaultAccountSdkVersion);
        if (_cookies.Count > 0)
        {
            req.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", _cookies.Select(kv => $"{kv.Key}={kv.Value}")));
        }
    }

    private void MergeSetCookies(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var setCookies)) return;
        foreach (var raw in setCookies)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var first = raw.Split(';', 2)[0];
            var eq = first.IndexOf('=');
            if (eq <= 0) continue;
            var name = first[..eq].Trim();
            var val = first[(eq + 1)..].Trim();
            if (!string.IsNullOrEmpty(name))
            {
                _cookies[name] = val;
            }
        }
    }

    /// <summary>
    /// 使用内置零依赖 ISO/IEC 18004 二维码矩阵编码器（Byte Mode, ECC-L, Version 1..10）与
    /// <see cref="OpenCvSharp.Mat"/> 将登录 URL 编码为高清晰度 PNG（带静区留白，零新增 NuGet 依赖）。
    /// </summary>
    public static byte[] RenderQrPngBytes(string qrUrl, int scale = 8, int quietZoneModules = 4)
    {
        if (string.IsNullOrWhiteSpace(qrUrl)) return Array.Empty<byte>();
        var matrix = MinimalQrEncoder.EncodeByteModeEccL(Encoding.UTF8.GetBytes(qrUrl));
        var n = matrix.GetLength(0);
        if (n <= 0) return Array.Empty<byte>();

        var s = Math.Max(4, scale);
        var pad = Math.Max(2, quietZoneModules);
        var total = (n + pad * 2) * s;
        using var img = new Mat(total, total, MatType.CV_8UC1, Scalar.White);
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                if (matrix[y, x])
                {
                    var rect = new Rect((x + pad) * s, (y + pad) * s, s, s);
                    Cv2.Rectangle(img, rect, Scalar.Black, -1);
                }
            }
        }
        return img.ImEncode(".png");
    }

    /// <summary>
    /// 轻量 ISO/IEC 18004 QR 编码器（Byte 模式，ECC Level L，支持 Version 1..10，覆盖最多 271 字节 URL）。
    /// </summary>
    internal static class MinimalQrEncoder
    {
        private readonly record struct VersionSpec(
            int Version, int DataCodewords, int EccPerBlock, int BlocksGroup1, int DataPerBlock1,
            int BlocksGroup2, int DataPerBlock2, int[] AlignmentCenters);

        // ISO/IEC 18004 Table 9 (ECC Level L) & Annex E alignment pattern centers
        private static readonly VersionSpec[] Specs =
        {
            new(1, 19, 7, 1, 19, 0, 0, Array.Empty<int>()),
            new(2, 34, 10, 1, 34, 0, 0, new[] { 6, 18 }),
            new(3, 55, 15, 1, 55, 0, 0, new[] { 6, 22 }),
            new(4, 80, 20, 1, 80, 0, 0, new[] { 6, 26 }),
            new(5, 108, 26, 1, 108, 0, 0, new[] { 6, 30 }),
            new(6, 136, 18, 2, 68, 0, 0, new[] { 6, 34 }),
            new(7, 156, 20, 2, 78, 0, 0, new[] { 6, 22, 38 }),
            new(8, 194, 24, 2, 97, 0, 0, new[] { 6, 24, 42 }),
            new(9, 232, 30, 2, 116, 0, 0, new[] { 6, 26, 46 }),
            new(10, 274, 18, 2, 68, 2, 69, new[] { 6, 28, 50 }),
        };

        // Precomputed 15-bit BCH(15,5) format strings for ECC-L (01) and masks 0..7 XOR 0x5412
        private static readonly int[] FormatBitsEccL =
        {
            0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976
        };

        // Precomputed 18-bit Golay(18,6) version info bits for versions 7..10
        private static readonly int[] VersionBits =
        {
            0, 0, 0, 0, 0, 0, 0,
            0x07C94, 0x085BC, 0x09A99, 0x0A4D3
        };

        public static bool[,] EncodeByteModeEccL(byte[] data)
        {
            VersionSpec spec = default;
            var found = false;
            foreach (var candidate in Specs)
            {
                var countBits = candidate.Version <= 9 ? 8 : 16;
                var totalBits = 4 + countBits + data.Length * 8;
                if (totalBits <= candidate.DataCodewords * 8)
                {
                    spec = candidate;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                throw new ArgumentException($"QR payload too long ({data.Length} bytes, max 271)");
            }

            var codewords = BuildDataCodewords(data, spec);
            var finalBits = InterleaveBlocksWithEcc(codewords, spec);

            var size = spec.Version * 4 + 17;
            var baseModules = new bool[size, size];
            var isFunction = new bool[size, size];
            DrawFunctionPatterns(baseModules, isFunction, spec);
            PlaceDataBits(baseModules, isFunction, finalBits);

            var bestMask = 0;
            var bestPenalty = int.MaxValue;
            bool[,]? bestMatrix = null;
            for (var mask = 0; mask < 8; mask++)
            {
                var trial = (bool[,])baseModules.Clone();
                ApplyMask(trial, isFunction, mask);
                DrawFormatBits(trial, mask);
                var penalty = ComputePenalty(trial);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                    bestMatrix = trial;
                }
            }
            _ = bestMask;
            return bestMatrix!;
        }

        private static byte[] BuildDataCodewords(byte[] data, VersionSpec spec)
        {
            var bits = new List<bool>(spec.DataCodewords * 8);
            void AppendBits(int value, int count)
            {
                for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
            }

            AppendBits(0b0100, 4); // Byte mode
            AppendBits(data.Length, spec.Version <= 9 ? 8 : 16);
            foreach (var b in data) AppendBits(b, 8);

            var capacityBits = spec.DataCodewords * 8;
            var termLen = Math.Min(4, capacityBits - bits.Count);
            AppendBits(0, termLen);
            while (bits.Count % 8 != 0) bits.Add(false);

            var outBytes = new byte[spec.DataCodewords];
            var byteIdx = 0;
            for (var i = 0; i < bits.Count; i += 8)
            {
                byte val = 0;
                for (var j = 0; j < 8; j++) val = (byte)((val << 1) | (bits[i + j] ? 1 : 0));
                outBytes[byteIdx++] = val;
            }
            byte[] padBytes = { 0xEC, 0x11 };
            var padPos = 0;
            while (byteIdx < outBytes.Length) outBytes[byteIdx++] = padBytes[padPos++ & 1];
            return outBytes;
        }

        private static List<bool> InterleaveBlocksWithEcc(byte[] data, VersionSpec spec)
        {
            var dataBlocks = new List<byte[]>();
            var eccBlocks = new List<byte[]>();
            var offset = 0;
            var gen = ComputeRsGenerator(spec.EccPerBlock);

            for (var i = 0; i < spec.BlocksGroup1; i++)
            {
                var blk = new byte[spec.DataPerBlock1];
                Array.Copy(data, offset, blk, 0, blk.Length);
                offset += blk.Length;
                dataBlocks.Add(blk);
                eccBlocks.Add(ComputeRsRemainder(blk, gen));
            }
            for (var i = 0; i < spec.BlocksGroup2; i++)
            {
                var blk = new byte[spec.DataPerBlock2];
                Array.Copy(data, offset, blk, 0, blk.Length);
                offset += blk.Length;
                dataBlocks.Add(blk);
                eccBlocks.Add(ComputeRsRemainder(blk, gen));
            }

            var bits = new List<bool>();
            var maxDataLen = Math.Max(spec.DataPerBlock1, spec.DataPerBlock2);
            for (var col = 0; col < maxDataLen; col++)
            {
                foreach (var blk in dataBlocks)
                {
                    if (col < blk.Length) AppendByte(bits, blk[col]);
                }
            }
            for (var col = 0; col < spec.EccPerBlock; col++)
            {
                foreach (var ecc in eccBlocks) AppendByte(bits, ecc[col]);
            }
            return bits;
        }

        private static void AppendByte(List<bool> bits, byte b)
        {
            for (var i = 7; i >= 0; i--) bits.Add(((b >> i) & 1) != 0);
        }

        private static byte GfMul(byte x, byte y)
        {
            int z = 0;
            for (var i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static byte[] ComputeRsGenerator(int degree)
        {
            var poly = new byte[degree];
            poly[degree - 1] = 1;
            byte root = 1;
            for (var i = 0; i < degree; i++)
            {
                for (var j = 0; j < degree; j++)
                {
                    poly[j] = GfMul(poly[j], root);
                    if (j + 1 < degree) poly[j] ^= poly[j + 1];
                }
                root = GfMul(root, 0x02);
            }
            return poly;
        }

        private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
        {
            var rem = new byte[gen.Length];
            foreach (var b in data)
            {
                var factor = (byte)(b ^ rem[0]);
                Array.Copy(rem, 1, rem, 0, rem.Length - 1);
                rem[^1] = 0;
                for (var i = 0; i < gen.Length; i++) rem[i] ^= GfMul(gen[i], factor);
            }
            return rem;
        }

        private static void SetFunc(bool[,] m, bool[,] f, int x, int y, bool dark)
        {
            m[y, x] = dark;
            f[y, x] = true;
        }

        private static void DrawFunctionPatterns(bool[,] m, bool[,] f, VersionSpec spec)
        {
            var size = m.GetLength(0);
            for (var i = 0; i < size; i++)
            {
                SetFunc(m, f, 6, i, i % 2 == 0);
                SetFunc(m, f, i, 6, i % 2 == 0);
            }
            DrawFinder(m, f, 3, 3);
            DrawFinder(m, f, size - 4, 3);
            DrawFinder(m, f, 3, size - 4);

            var centers = spec.AlignmentCenters;
            for (var i = 0; i < centers.Length; i++)
            {
                for (var j = 0; j < centers.Length; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == centers.Length - 1) || (i == centers.Length - 1 && j == 0))
                        continue;
                    DrawAlignment(m, f, centers[j], centers[i]);
                }
            }

            // Reserve format info areas + dark module
            for (var i = 0; i <= 8; i++)
            {
                if (i != 6) { SetFunc(m, f, 8, i, false); SetFunc(m, f, i, 8, false); }
            }
            for (var i = size - 8; i < size; i++)
            {
                SetFunc(m, f, 8, i, false);
                SetFunc(m, f, i, 8, false);
            }
            SetFunc(m, f, 8, size - 8, true);

            if (spec.Version >= 7)
            {
                var vbits = VersionBits[spec.Version];
                for (var i = 0; i < 18; i++)
                {
                    var bit = ((vbits >> i) & 1) != 0;
                    var a = size - 11 + (i % 3);
                    var b = i / 3;
                    SetFunc(m, f, a, b, bit);
                    SetFunc(m, f, b, a, bit);
                }
            }
        }

        private static void DrawFinder(bool[,] m, bool[,] f, int cx, int cy)
        {
            var size = m.GetLength(0);
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var x = cx + dx;
                    var y = cy + dy;
                    if (x < 0 || y < 0 || x >= size || y >= size) continue;
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunc(m, f, x, y, dist != 2 && dist != 4);
                }
            }
        }

        private static void DrawAlignment(bool[,] m, bool[,] f, int cx, int cy)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunc(m, f, cx + dx, cy + dy, dist != 1);
                }
            }
        }

        private static void PlaceDataBits(bool[,] m, bool[,] f, List<bool> bits)
        {
            var size = m.GetLength(0);
            var bitIdx = 0;
            for (var right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (var vert = 0; vert < size; vert++)
                {
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    for (var j = 0; j < 2; j++)
                    {
                        var x = right - j;
                        if (!f[y, x])
                        {
                            m[y, x] = bitIdx < bits.Count && bits[bitIdx];
                            bitIdx++;
                        }
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] m, bool[,] f, int mask)
        {
            var size = m.GetLength(0);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    if (f[y, x]) continue;
                    var invert = mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (x / 3 + y / 2) % 2 == 0,
                        5 => (x * y) % 2 + (x * y) % 3 == 0,
                        6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                        7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                        _ => false
                    };
                    if (invert) m[y, x] = !m[y, x];
                }
            }
        }

        private static void DrawFormatBits(bool[,] m, int mask)
        {
            var size = m.GetLength(0);
            var bits = FormatBitsEccL[mask];
            for (var i = 0; i <= 5; i++) m[i, 8] = ((bits >> i) & 1) != 0;
            m[7, 8] = ((bits >> 6) & 1) != 0;
            m[8, 8] = ((bits >> 7) & 1) != 0;
            m[8, 7] = ((bits >> 8) & 1) != 0;
            for (var i = 9; i < 15; i++) m[8, 14 - i] = ((bits >> i) & 1) != 0;

            for (var i = 0; i < 8; i++) m[8, size - 1 - i] = ((bits >> i) & 1) != 0;
            for (var i = 8; i < 15; i++) m[size - 15 + i, 8] = ((bits >> i) & 1) != 0;
            m[size - 8, 8] = true;
        }

        private static int ComputePenalty(bool[,] m)
        {
            var size = m.GetLength(0);
            var penalty = 0;
            for (var y = 0; y < size; y++)
            {
                var run = 1;
                for (var x = 1; x < size; x++)
                {
                    if (m[y, x] == m[y, x - 1]) run++;
                    else { if (run >= 5) penalty += run - 2; run = 1; }
                }
                if (run >= 5) penalty += run - 2;
            }
            for (var x = 0; x < size; x++)
            {
                var run = 1;
                for (var y = 1; y < size; y++)
                {
                    if (m[y, x] == m[y - 1, x]) run++;
                    else { if (run >= 5) penalty += run - 2; run = 1; }
                }
                if (run >= 5) penalty += run - 2;
            }
            for (var y = 0; y < size - 1; y++)
            {
                for (var x = 0; x < size - 1; x++)
                {
                    var c = m[y, x];
                    if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1]) penalty += 3;
                }
            }
            return penalty;
        }
    }

    private static string GenerateDeviceFp()
    {
        Span<byte> buf = stackalloc byte[7];
        RandomNumberGenerator.Fill(buf);
        return Convert.ToHexString(buf).ToLowerInvariant()[..13];
    }

    private static string GenerateLifecycleId()
    {
        Span<byte> buf = stackalloc byte[5];
        RandomNumberGenerator.Fill(buf);
        return Convert.ToHexString(buf).ToLowerInvariant();
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
