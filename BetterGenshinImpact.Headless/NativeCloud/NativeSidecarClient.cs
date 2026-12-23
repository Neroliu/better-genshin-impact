using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.NativeCloud;

public sealed record SidecarHealthInfo(
    string Status,
    string Version,
    int ActiveSessions,
    IReadOnlyList<string> Protocols,
    bool H264Supported,
    bool OpusSupported)
{
    public bool IsOk => string.Equals(Status, "ok", StringComparison.OrdinalIgnoreCase);

    public bool SupportsProtocol(string protocol)
        => Protocols.Count == 0
           || Protocols.Any(p => string.Equals(p, protocol, StringComparison.OrdinalIgnoreCase));
}

public sealed record NativeMihoyoSessionConfig(
    string WsUrl,
    string GameToken,
    string Sid,
    string PodId,
    string GameSvrAddr,
    uint RtcUdpPort,
    string ControlChannelUrl,
    JsonObject? ComboLoginResult = null,
    bool AutoAcceptAgreement = true,
    string Aid = "",
    string SdkVersion = MihoyoGenshinCloudHttpClient.DefaultCgSdkVersion,
    uint TerminalType = MihoyoGenshinCloudHttpClient.DefaultTerminalType,
    IReadOnlyList<string>? AdditionalControlChannelUrls = null,
    string? CloudDataPath = null,
    float? BitrateMultiplier = null);

public sealed record NativeMihoyoSessionRequest(
    string GameId,
    string AccountTag,
    NativeMihoyoSessionConfig Mihoyo,
    int Width = 1920,
    int Height = 1080,
    bool EnableAudio = false);

public sealed record NativeSessionInfo(
    string SessionId,
    string Protocol,
    string State);

public sealed record NativeSessionStatus(
    string SessionId,
    string State,
    int Width,
    int Height,
    long FrameSeq,
    double Fps,
    string ColorSpace,
    bool AudioActive,
    string CursorMode,
    string LastError,
    string EndedReason)
{
    public bool IsStreaming => string.Equals(State, "streaming", StringComparison.OrdinalIgnoreCase);
    public bool IsTerminal => State is "ended" or "error" or "closed";
}

public sealed record NativeBgrFrame(
    int Width,
    int Height,
    long Seq,
    string ColorSpace,
    byte[] Data);

/// <summary>
/// CloudGameManager Go <c>cgm-webrtc</c> 原生流侧车 HTTP 客户端：
/// 覆盖 <c>/health</c>、<c>POST /api/sessions</c>、<c>/status</c>、<c>/frame.bgr</c>、<c>/frame.jpg</c>、<c>/input</c> 与 <c>DELETE /api/sessions/{id}</c>。
/// 所有请求自动携带 <c>Authorization: Bearer &lt;token&gt;</c>（当 token 非空时），并强制绕过系统 HTTP 代理直连本机回环。
/// </summary>
public sealed class NativeSidecarClient : IDisposable
{
    private readonly string _baseUrl;
    private readonly string _token;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ILogger? _logger;

    public NativeSidecarClient(
        string baseUrl,
        string? token = null,
        ILogger? logger = null,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("cgm-webrtc 侧车地址不能为空", nameof(baseUrl));
        }

        _baseUrl = baseUrl.Trim().TrimEnd('/');
        _token = (token ?? string.Empty).Trim();
        _logger = logger;

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _ownsHttpClient = true;
        }
    }

    public string BaseUrl => _baseUrl;

    public Uri BuildAuthenticatedWebSocketUri(string relativePath)
    {
        var path = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        var wsBase = _baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + _baseUrl["https://".Length..]
            : _baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + _baseUrl["http://".Length..]
                : _baseUrl;

        var url = wsBase + path;
        if (!string.IsNullOrEmpty(_token))
        {
            var sep = url.Contains('?') ? "&" : "?";
            url += $"{sep}token={Uri.EscapeDataString(_token)}";
        }
        return new Uri(url, UriKind.Absolute);
    }

    public async Task<SidecarHealthInfo?> CheckHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/health");
            ApplyAuth(req);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var text = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var obj = JsonNode.Parse(text) as JsonObject;
            if (obj is null) return null;

            var protocols = new List<string>();
            if (obj["protocols"] is JsonArray pArr)
            {
                foreach (var n in pArr)
                {
                    var s = n?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(s)) protocols.Add(s);
                }
            }

            var codecs = obj["codecs"] as JsonObject;
            return new SidecarHealthInfo(
                Status: obj["status"]?.GetValue<string>() ?? string.Empty,
                Version: obj["version"]?.GetValue<string>() ?? string.Empty,
                ActiveSessions: obj["active_sessions"]?.GetValue<int>() ?? 0,
                Protocols: protocols,
                H264Supported: codecs?["h264"]?.GetValue<bool>() ?? false,
                OpusSupported: codecs?["opus"]?.GetValue<bool>() ?? false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger?.LogDebug(ex, "cgm-webrtc 侧车健康探测失败: {BaseUrl}", _baseUrl);
            return null;
        }
    }

    public static JsonObject BuildCreateMihoyoSessionPayload(NativeMihoyoSessionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mihoyoObj = new JsonObject
        {
            ["ws_url"] = request.Mihoyo.WsUrl,
            ["game_token"] = request.Mihoyo.GameToken,
            ["sid"] = request.Mihoyo.Sid,
            ["pod_id"] = request.Mihoyo.PodId,
            ["aid"] = request.Mihoyo.Aid ?? string.Empty,
            ["sdk_version"] = string.IsNullOrWhiteSpace(request.Mihoyo.SdkVersion)
                ? MihoyoGenshinCloudHttpClient.DefaultCgSdkVersion
                : request.Mihoyo.SdkVersion,
            ["terminal_type"] = request.Mihoyo.TerminalType > 0
                ? request.Mihoyo.TerminalType
                : (uint)MihoyoGenshinCloudHttpClient.DefaultTerminalType,
            ["game_svr_addr"] = request.Mihoyo.GameSvrAddr,
            ["rtc_udp_port"] = request.Mihoyo.RtcUdpPort,
            ["control_channel_url"] = request.Mihoyo.ControlChannelUrl,
            ["combo_login_result"] = request.Mihoyo.ComboLoginResult?.DeepClone() ?? new JsonObject(),
            ["auto_accept_agreement"] = request.Mihoyo.AutoAcceptAgreement
        };
        if (request.Mihoyo.AdditionalControlChannelUrls is { Count: > 0 } extraUrls)
        {
            var arr = new JsonArray();
            foreach (var u in extraUrls)
            {
                if (!string.IsNullOrWhiteSpace(u) && !string.Equals(u, request.Mihoyo.ControlChannelUrl, StringComparison.Ordinal))
                {
                    arr.Add(u);
                }
            }
            if (arr.Count > 0)
            {
                mihoyoObj["additional_control_channel_urls"] = arr;
            }
        }
        if (!string.IsNullOrWhiteSpace(request.Mihoyo.CloudDataPath))
        {
            mihoyoObj["cloud_data_path"] = request.Mihoyo.CloudDataPath;
        }
        if (request.Mihoyo.BitrateMultiplier is > 0f)
        {
            mihoyoObj["bitrate_multiplier"] = request.Mihoyo.BitrateMultiplier.Value;
        }

        return new JsonObject
        {
            ["game_id"] = string.IsNullOrWhiteSpace(request.GameId) ? "bgi" : request.GameId,
            ["account_tag"] = string.IsNullOrWhiteSpace(request.AccountTag) ? "default" : request.AccountTag,
            ["protocol"] = "mihoyo",
            ["width"] = request.Width > 0 ? request.Width : 1920,
            ["height"] = request.Height > 0 ? request.Height : 1080,
            ["enable_audio"] = request.EnableAudio,
            ["mihoyo"] = mihoyoObj
        };
    }

    public async Task<NativeSessionInfo> CreateMihoyoSessionAsync(
        NativeMihoyoSessionRequest request,
        CancellationToken ct = default)
    {
        var payload = BuildCreateMihoyoSessionPayload(request);

        var obj = await SendJsonAsync(HttpMethod.Post, "/api/sessions", payload, ct).ConfigureAwait(false);
        var sessionId = obj["session_id"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new InvalidOperationException($"cgm-webrtc POST /api/sessions 未返回 session_id: {obj.ToJsonString()}");
        }

        return new NativeSessionInfo(
            SessionId: sessionId,
            Protocol: obj["protocol"]?.GetValue<string>() ?? "mihoyo",
            State: obj["state"]?.GetValue<string>() ?? "connecting");
    }

    public async Task<NativeSessionStatus> GetSessionStatusAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var obj = await SendJsonAsync(
            HttpMethod.Get,
            $"/api/sessions/{Uri.EscapeDataString(sessionId)}/status",
            null,
            ct).ConfigureAwait(false);

        return new NativeSessionStatus(
            SessionId: obj["session_id"]?.GetValue<string>() ?? sessionId,
            State: obj["state"]?.GetValue<string>() ?? "unknown",
            Width: ReadInt(obj["width"]) ?? 1920,
            Height: ReadInt(obj["height"]) ?? 1080,
            FrameSeq: ReadLong(obj["frame_seq"]) ?? 0,
            Fps: ReadDouble(obj["fps"]) ?? 0,
            ColorSpace: obj["color_space"]?.GetValue<string>() ?? string.Empty,
            AudioActive: obj["audio_active"]?.GetValue<bool>() ?? false,
            CursorMode: obj["cursor_mode"]?.GetValue<string>() ?? string.Empty,
            LastError: obj["last_error"]?.GetValue<string>() ?? string.Empty,
            EndedReason: obj["ended_reason"]?.GetValue<string>() ?? string.Empty);
    }

    public async Task<NativeBgrFrame?> GetFrameBgrAsync(
        string sessionId,
        long waitSeq = 0,
        int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var url = $"{_baseUrl}/api/sessions/{Uri.EscapeDataString(sessionId)}/frame.bgr?wait_seq={Math.Max(0, waitSeq)}&timeout_ms={Math.Clamp(timeoutMs, 50, 10000)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"cgm-webrtc GET frame.bgr failed ({(int)resp.StatusCode}): {errBody}");
        }

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length == 0) return null;

        var width = ReadHeaderInt(resp.Headers, "X-Frame-Width") ?? 1920;
        var height = ReadHeaderInt(resp.Headers, "X-Frame-Height") ?? 1080;
        var seq = ReadHeaderLong(resp.Headers, "X-Frame-Seq") ?? (waitSeq + 1);
        var colorSpace = ReadHeaderString(resp.Headers, "X-Frame-ColorSpace") ?? "bt709";

        return new NativeBgrFrame(width, height, seq, colorSpace, bytes);
    }

    public async Task<byte[]> GetFrameJpegAsync(
        string sessionId,
        int quality = 75,
        int width = 1280,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        var q = Math.Clamp(quality, 10, 100);
        var w = Math.Clamp(width, 320, 1920);
        var url = $"{_baseUrl}/api/sessions/{Uri.EscapeDataString(sessionId)}/frame.jpg?quality={q}&width={w}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"cgm-webrtc GET frame.jpg failed ({(int)resp.StatusCode}): {errBody}");
        }
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task SendInputAsync(string sessionId, JsonObject command, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(command);

        var url = $"{_baseUrl}/api/sessions/{Uri.EscapeDataString(sessionId)}/input";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(command.ToJsonString(), Encoding.UTF8, "application/json")
        };
        ApplyAuth(req);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"cgm-webrtc POST input failed ({(int)resp.StatusCode}): {errBody}");
        }
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var url = $"{_baseUrl}/api/sessions/{Uri.EscapeDataString(sessionId)}";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        ApplyAuth(req);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            _logger?.LogWarning("cgm-webrtc DELETE /api/sessions/{SessionId} 返回 HTTP {Code}: {Body}",
                sessionId, (int)resp.StatusCode, errBody);
        }
    }

    private async Task<JsonObject> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        JsonObject? body,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, $"{_baseUrl}{relativePath}");
        ApplyAuth(req);
        if (body is not null)
        {
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"cgm-webrtc {method} {relativePath} failed ({(int)resp.StatusCode}): {text}");
        }

        return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    private void ApplyAuth(HttpRequestMessage req)
    {
        if (!string.IsNullOrEmpty(_token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
    }

    private static string? ReadHeaderString(HttpResponseHeaders headers, string name)
        => headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static int? ReadHeaderInt(HttpResponseHeaders headers, string name)
    {
        var raw = ReadHeaderString(headers, name);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private static long? ReadHeaderLong(HttpResponseHeaders headers, string name)
    {
        var raw = ReadHeaderString(headers, name);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private static int? ReadInt(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return unchecked((int)l);
        }
        return null;
    }

    private static long? ReadLong(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
        }
        return null;
    }

    private static double? ReadDouble(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
        }
        return null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
