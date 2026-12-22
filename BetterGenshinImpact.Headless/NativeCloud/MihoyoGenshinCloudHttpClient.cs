using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Headless.CdpCloud;
using BetterGenshinImpact.Headless.Runtime;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.NativeCloud;

/// <summary>
/// 米哈游云原神（<c>hk4e_cg_cn</c>）原生控制面所需通行证凭据。
/// 支持从环境变量或 <c>{dataDir}/native_credentials/{accountTag}.json</c> 加载。
/// </summary>
public sealed class MihoyoCloudCredentials
{
    [JsonPropertyName("app_id")]
    public string AppId { get; set; } = MihoyoGenshinCloudHttpClient.DefaultAppId;

    [JsonPropertyName("channel_id")]
    public string ChannelId { get; set; } = MihoyoGenshinCloudHttpClient.DefaultChannelId;

    [JsonPropertyName("open_id")]
    public string OpenId { get; set; } = string.Empty;

    [JsonPropertyName("combo_token")]
    public string ComboToken { get; set; } = string.Empty;

    [JsonPropertyName("game_biz")]
    public string GameBiz { get; set; } = MihoyoGenshinCloudHttpClient.DefaultGameBiz;

    [JsonPropertyName("op_biz")]
    public string OpBiz { get; set; } = MihoyoGenshinCloudHttpClient.DefaultOpBiz;

    [JsonPropertyName("client_type")]
    public string ClientType { get; set; } = MihoyoGenshinCloudHttpClient.DefaultClientType;

    [JsonPropertyName("app_version")]
    public string AppVersion { get; set; } = MihoyoGenshinCloudHttpClient.DefaultAppVersion;

    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("device_fp")]
    public string DeviceFp { get; set; } = string.Empty;

    [JsonPropertyName("combo_login_result")]
    public JsonObject? ComboLoginResult { get; set; }

    [JsonIgnore]
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(OpenId) && !string.IsNullOrWhiteSpace(ComboToken);

    public string EnsureDeviceId()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
        {
            DeviceId = Guid.NewGuid().ToString("D");
        }
        return DeviceId;
    }

    public static string GetCredentialFilePath(string dataDir, string accountTag)
    {
        var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
        return Path.Combine(dataDir, "native_credentials", $"{safeTag}.json");
    }

    public static MihoyoCloudCredentials? LoadFromDisk(string dataDir, string accountTag)
    {
        var path = GetCredentialFilePath(dataDir, accountTag);
        if (!File.Exists(path)) return null;
        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
            var creds = JsonSerializer.Deserialize<MihoyoCloudCredentials>(raw);
            if (creds is null) return null;
            creds.ApplyDefaults();
            return creds;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveToDisk(string dataDir, string accountTag, MihoyoCloudCredentials creds)
    {
        ArgumentNullException.ThrowIfNull(creds);
        creds.ApplyDefaults();
        creds.EnsureDeviceId();
        var path = GetCredentialFilePath(dataDir, accountTag);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(creds, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(path, json, Encoding.UTF8);
    }

    public static MihoyoCloudCredentials LoadEffective(string dataDir, string accountTag)
    {
        var creds = LoadFromDisk(dataDir, accountTag) ?? new MihoyoCloudCredentials();

        var envOpenId = Environment.GetEnvironmentVariable("BGI_MIHOYO_OPEN_ID")
                        ?? Environment.GetEnvironmentVariable("CGM_MIHOYO_OPEN_ID");
        var envComboToken = Environment.GetEnvironmentVariable("BGI_MIHOYO_COMBO_TOKEN")
                            ?? Environment.GetEnvironmentVariable("CGM_MIHOYO_COMBO_TOKEN");
        var envAppId = Environment.GetEnvironmentVariable("BGI_MIHOYO_APP_ID");
        var envChannelId = Environment.GetEnvironmentVariable("BGI_MIHOYO_CHANNEL_ID");
        var envDeviceId = Environment.GetEnvironmentVariable("BGI_MIHOYO_DEVICE_ID");
        var envDeviceFp = Environment.GetEnvironmentVariable("BGI_MIHOYO_DEVICE_FP");
        var envLoginJson = Environment.GetEnvironmentVariable("BGI_MIHOYO_COMBO_LOGIN_JSON");

        if (!string.IsNullOrWhiteSpace(envOpenId)) creds.OpenId = envOpenId.Trim();
        if (!string.IsNullOrWhiteSpace(envComboToken)) creds.ComboToken = envComboToken.Trim();
        if (!string.IsNullOrWhiteSpace(envAppId)) creds.AppId = envAppId.Trim();
        if (!string.IsNullOrWhiteSpace(envChannelId)) creds.ChannelId = envChannelId.Trim();
        if (!string.IsNullOrWhiteSpace(envDeviceId)) creds.DeviceId = envDeviceId.Trim();
        if (!string.IsNullOrWhiteSpace(envDeviceFp)) creds.DeviceFp = envDeviceFp.Trim();

        if (!string.IsNullOrWhiteSpace(envLoginJson))
        {
            try
            {
                if (JsonNode.Parse(envLoginJson) is JsonObject loginObj)
                {
                    creds.ComboLoginResult = loginObj;
                    if (string.IsNullOrWhiteSpace(creds.OpenId))
                        creds.OpenId = loginObj["open_id"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(creds.ComboToken))
                        creds.ComboToken = loginObj["combo_token"]?.GetValue<string>() ?? string.Empty;
                    if (loginObj["app_id"]?.ToString() is { Length: > 0 } aid)
                        creds.AppId = aid;
                    if (loginObj["channel_id"]?.ToString() is { Length: > 0 } cid)
                        creds.ChannelId = cid;
                }
            }
            catch
            {
                // Ignore malformed optional env JSON
            }
        }

        creds.ApplyDefaults();
        creds.EnsureDeviceId();
        return creds;
    }

    private void ApplyDefaults()
    {
        if (string.IsNullOrWhiteSpace(AppId)) AppId = MihoyoGenshinCloudHttpClient.DefaultAppId;
        if (string.IsNullOrWhiteSpace(ChannelId)) ChannelId = MihoyoGenshinCloudHttpClient.DefaultChannelId;
        if (string.IsNullOrWhiteSpace(GameBiz)) GameBiz = MihoyoGenshinCloudHttpClient.DefaultGameBiz;
        if (string.IsNullOrWhiteSpace(OpBiz)) OpBiz = MihoyoGenshinCloudHttpClient.DefaultOpBiz;
        if (string.IsNullOrWhiteSpace(ClientType)) ClientType = MihoyoGenshinCloudHttpClient.DefaultClientType;
        if (string.IsNullOrWhiteSpace(AppVersion)) AppVersion = MihoyoGenshinCloudHttpClient.DefaultAppVersion;
    }
}

/// <summary>
/// <c>proto.paas.SdkStartGameParams</c>（来自 <c>finish_result.sdk_param</c>）轻量无依赖 Protobuf Wire 编解码模型。
/// 字段号与米哈游云原神线上 <c>cg-sdk</c> 1..23 完全一致。
/// </summary>
public sealed class SdkStartGameParams
{
    public string Sid { get; set; } = string.Empty;                                  // 1
    public string CaId { get; set; } = string.Empty;                                 // 2
    public string PodId { get; set; } = string.Empty;                                // 3
    public string GameToken { get; set; } = string.Empty;                            // 4
    public string Resolution { get; set; } = string.Empty;                           // 5
    public int TargetFps { get; set; }                                               // 6
    public string CmdLine { get; set; } = string.Empty;                              // 7
    public string GameSvrAddr { get; set; } = string.Empty;                          // 8
    public uint RtcUdpPort { get; set; }                                             // 9
    public List<string> AdditionalGameSvrAddrs { get; } = new();                     // 10
    public string GameServerWssUrl { get; set; } = string.Empty;                     // 11
    public List<string> AdditionalGameServerWssUrls { get; } = new();                // 12
    public uint BigIsp { get; set; }                                                 // 13
    public string GameControlChannelUrl { get; set; } = string.Empty;                // 14
    public List<string> AdditionalGameControlChannelUrls { get; } = new();           // 15
    public bool IsIpv6 { get; set; }                                                 // 16
    public string GameSvrAddrIpv6 { get; set; } = string.Empty;                      // 17
    public uint RtcUdpPortIpv6 { get; set; }                                         // 18
    public List<string> AdditionalGameSvrAddrsIpv6 { get; } = new();                 // 19
    public string GameServerWssUrlIpv6 { get; set; } = string.Empty;                 // 20
    public List<string> AdditionalGameServerWssUrlsIpv6 { get; } = new();            // 21
    public string GameControlChannelUrlIpv6 { get; set; } = string.Empty;            // 22
    public List<string> AdditionalGameControlChannelUrlsIpv6 { get; } = new();       // 23

    public static SdkStartGameParams DecodeBase64(string base64OrUrlSafe)
    {
        if (string.IsNullOrWhiteSpace(base64OrUrlSafe))
            throw new FormatException("sdk_param 为空");

        var normalized = base64OrUrlSafe.Trim().Replace('-', '+').Replace('_', '/');
        var mod = normalized.Length % 4;
        if (mod == 2) normalized += "==";
        else if (mod == 3) normalized += "=";

        var bytes = Convert.FromBase64String(normalized);
        return DecodeProtobuf(bytes);
    }

    public static SdkStartGameParams DecodeProtobuf(ReadOnlySpan<byte> data)
    {
        var result = new SdkStartGameParams();
        var offset = 0;

        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 0x07);

            if (fieldNumber <= 0)
            {
                throw new FormatException($"无效的 Protobuf 字段号: {fieldNumber}");
            }

            switch (fieldNumber)
            {
                case 1 when wireType == 2:
                    result.Sid = ReadString(data, ref offset);
                    break;
                case 2 when wireType == 2:
                    result.CaId = ReadString(data, ref offset);
                    break;
                case 3 when wireType == 2:
                    result.PodId = ReadString(data, ref offset);
                    break;
                case 4 when wireType == 2:
                    result.GameToken = ReadString(data, ref offset);
                    break;
                case 5 when wireType == 2:
                    result.Resolution = ReadString(data, ref offset);
                    break;
                case 6 when wireType == 0:
                    result.TargetFps = unchecked((int)ReadVarint(data, ref offset));
                    break;
                case 7 when wireType == 2:
                    result.CmdLine = ReadString(data, ref offset);
                    break;
                case 8 when wireType == 2:
                    result.GameSvrAddr = ReadString(data, ref offset);
                    break;
                case 9 when wireType == 0:
                    result.RtcUdpPort = unchecked((uint)ReadVarint(data, ref offset));
                    break;
                case 10 when wireType == 2:
                    result.AdditionalGameSvrAddrs.Add(ReadString(data, ref offset));
                    break;
                case 11 when wireType == 2:
                    result.GameServerWssUrl = ReadString(data, ref offset);
                    break;
                case 12 when wireType == 2:
                    result.AdditionalGameServerWssUrls.Add(ReadString(data, ref offset));
                    break;
                case 13 when wireType == 0:
                    result.BigIsp = unchecked((uint)ReadVarint(data, ref offset));
                    break;
                case 14 when wireType == 2:
                    result.GameControlChannelUrl = ReadString(data, ref offset);
                    break;
                case 15 when wireType == 2:
                    result.AdditionalGameControlChannelUrls.Add(ReadString(data, ref offset));
                    break;
                case 16 when wireType == 0:
                    result.IsIpv6 = ReadVarint(data, ref offset) != 0;
                    break;
                case 17 when wireType == 2:
                    result.GameSvrAddrIpv6 = ReadString(data, ref offset);
                    break;
                case 18 when wireType == 0:
                    result.RtcUdpPortIpv6 = unchecked((uint)ReadVarint(data, ref offset));
                    break;
                case 19 when wireType == 2:
                    result.AdditionalGameSvrAddrsIpv6.Add(ReadString(data, ref offset));
                    break;
                case 20 when wireType == 2:
                    result.GameServerWssUrlIpv6 = ReadString(data, ref offset);
                    break;
                case 21 when wireType == 2:
                    result.AdditionalGameServerWssUrlsIpv6.Add(ReadString(data, ref offset));
                    break;
                case 22 when wireType == 2:
                    result.GameControlChannelUrlIpv6 = ReadString(data, ref offset);
                    break;
                case 23 when wireType == 2:
                    result.AdditionalGameControlChannelUrlsIpv6.Add(ReadString(data, ref offset));
                    break;
                default:
                    SkipField(data, ref offset, wireType);
                    break;
            }
        }

        return result;
    }

    public byte[] EncodeProtobuf()
    {
        using var ms = new MemoryStream();
        WriteStringField(ms, 1, Sid);
        WriteStringField(ms, 2, CaId);
        WriteStringField(ms, 3, PodId);
        WriteStringField(ms, 4, GameToken);
        WriteStringField(ms, 5, Resolution);
        if (TargetFps != 0) WriteVarintField(ms, 6, unchecked((ulong)TargetFps));
        WriteStringField(ms, 7, CmdLine);
        WriteStringField(ms, 8, GameSvrAddr);
        if (RtcUdpPort != 0) WriteVarintField(ms, 9, RtcUdpPort);
        foreach (var item in AdditionalGameSvrAddrs) WriteStringField(ms, 10, item);
        WriteStringField(ms, 11, GameServerWssUrl);
        foreach (var item in AdditionalGameServerWssUrls) WriteStringField(ms, 12, item);
        if (BigIsp != 0) WriteVarintField(ms, 13, BigIsp);
        WriteStringField(ms, 14, GameControlChannelUrl);
        foreach (var item in AdditionalGameControlChannelUrls) WriteStringField(ms, 15, item);
        if (IsIpv6) WriteVarintField(ms, 16, 1);
        WriteStringField(ms, 17, GameSvrAddrIpv6);
        if (RtcUdpPortIpv6 != 0) WriteVarintField(ms, 18, RtcUdpPortIpv6);
        foreach (var item in AdditionalGameSvrAddrsIpv6) WriteStringField(ms, 19, item);
        WriteStringField(ms, 20, GameServerWssUrlIpv6);
        foreach (var item in AdditionalGameServerWssUrlsIpv6) WriteStringField(ms, 21, item);
        WriteStringField(ms, 22, GameControlChannelUrlIpv6);
        foreach (var item in AdditionalGameControlChannelUrlsIpv6) WriteStringField(ms, 23, item);
        return ms.ToArray();
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong value = 0;
        var shift = 0;
        while (offset < data.Length)
        {
            var b = data[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }
            shift += 7;
            if (shift >= 64)
            {
                throw new FormatException("Protobuf varint 超过 64 位上限");
            }
        }
        throw new FormatException("Protobuf varint 数据截断");
    }

    private static string ReadString(ReadOnlySpan<byte> data, ref int offset)
    {
        var len = checked((int)ReadVarint(data, ref offset));
        if (len < 0 || offset + len > data.Length)
        {
            throw new FormatException($"Protobuf length-delimited 字段越界: len={len}, remaining={data.Length - offset}");
        }
        var s = Encoding.UTF8.GetString(data.Slice(offset, len));
        offset += len;
        return s;
    }

    private static void SkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0: // Varint
                _ = ReadVarint(data, ref offset);
                break;
            case 1: // 64-bit
                if (offset + 8 > data.Length) throw new FormatException("Protobuf fixed64 字段截断");
                offset += 8;
                break;
            case 2: // Length-delimited
                var len = checked((int)ReadVarint(data, ref offset));
                if (len < 0 || offset + len > data.Length) throw new FormatException("Protobuf length-delimited 跳过越界");
                offset += len;
                break;
            case 5: // 32-bit
                if (offset + 4 > data.Length) throw new FormatException("Protobuf fixed32 字段截断");
                offset += 4;
                break;
            default:
                throw new FormatException($"不支持的 Protobuf wireType: {wireType}");
        }
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    private static void WriteVarintField(Stream stream, int fieldNumber, ulong value)
    {
        WriteVarint(stream, (ulong)(fieldNumber << 3));
        WriteVarint(stream, value);
    }

    private static void WriteStringField(Stream stream, int fieldNumber, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarint(stream, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(stream, (ulong)bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }
}

public sealed record MihoyoDispatchNode(
    string NodeId,
    string Name,
    IReadOnlyList<string> RegionIds,
    double NetValue,
    JsonObject Raw);

public sealed record MihoyoDispatchOptions
{
    public string BizKey { get; init; } = MihoyoGenshinCloudHttpClient.DefaultGameBiz;
    public string Lang { get; init; } = "zh-CN";
    public string Resolution { get; init; } = "1920x1080";
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public int CodecType { get; init; } = 1; // 1 = H.264
    public string Env { get; init; } = "2";
    public int Fps { get; init; } = 60;
    public int BitRate { get; init; } = 5_120_000;
    public string NodeId { get; init; } = string.Empty;
    public IReadOnlyList<string> RegionIds { get; init; } = Array.Empty<string>();
    public int QueueType { get; init; }
    public bool QueueSwitch { get; init; }
}

public sealed record MihoyoWalletResult(
    int? FreeTimeMinutes,
    int? CoinNum,
    int CoinExchange,
    long? PlayCardRemainingSec,
    string PlayCardShortMsg,
    string PlayCardMsg,
    CloudQuotaInfo Quota,
    JsonObject RawData);

public sealed record MihoyoDispatchResult(
    string ResultCode,
    string Ticket,
    string TicketStatus,
    int? QueuePosition,
    int? EstimatedWaitSec,
    JsonObject? FinishResult,
    SdkStartGameParams? SdkParams,
    JsonObject RawData);

public sealed class MihoyoApiException : Exception
{
    public MihoyoApiException(string endpoint, int retcode, string apiMessage)
        : base($"米哈游云原神接口 {endpoint} 返回错误 (retcode={retcode}): {apiMessage}")
    {
        Endpoint = endpoint;
        Retcode = retcode;
        ApiMessage = apiMessage;
    }

    public string Endpoint { get; }
    public int Retcode { get; }
    public string ApiMessage { get; }
}

/// <summary>
/// 纯 HTTP 米哈游云原神（<c>https://api-cloudgame.mihoyo.com/hk4e_cg_cn</c>）控制面客户端：
/// 负责 <c>x-rpc-combo_token</c> HMAC-SHA256 签名、登录、钱包配额查询、节点查询、调度排队与 <c>SdkStartGameParams</c> Protobuf 解析。
/// </summary>
public sealed class MihoyoGenshinCloudHttpClient : IDisposable
{
    public const string DefaultApiBaseUrl = "https://api-cloudgame.mihoyo.com/hk4e_cg_cn";
    public const string DefaultAppKey = "7511caf05a67bb7ca33b1970ce6222a8";
    public const string DefaultAppId = "4";
    public const string DefaultChannelId = "1";
    public const string DefaultGameBiz = "hk4e_cn";
    public const string DefaultOpBiz = "clgm_cn";
    public const string DefaultClientType = "16";
    public const string DefaultAppVersion = "7.3.0";

    private readonly ILogger<MihoyoGenshinCloudHttpClient>? _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string _appKey;

    public MihoyoGenshinCloudHttpClient(
        ILogger<MihoyoGenshinCloudHttpClient>? logger = null,
        HttpClient? httpClient = null,
        string? baseUrl = null,
        string? appKey = null)
    {
        _logger = logger;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _ownsHttpClient = true;
        }

        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? DefaultApiBaseUrl : baseUrl.Trim().TrimEnd('/');
        _appKey = string.IsNullOrWhiteSpace(appKey) ? DefaultAppKey : appKey.Trim();
    }

    /// <summary>
    /// 按 ASCII 键名升序拼接 <c>k1=v1&amp;k2=v2</c>（对齐线上 <c>web.js</c> <c>Object.keys(e).sort()</c>）。
    /// </summary>
    public static string BuildCanonicalSignString(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var keys = parameters.Keys
            .Where(k => !string.Equals(k, "sign", StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        if (keys.Length == 0) return string.Empty;

        var sb = new StringBuilder();
        for (var i = 0; i < keys.Length; i++)
        {
            if (i > 0) sb.Append('&');
            var key = keys[i];
            sb.Append(key).Append('=').Append(parameters[key] ?? string.Empty);
        }
        return sb.ToString();
    }

    public static string ComputeHmacSha256Hex(string message, string appKey = DefaultAppKey)
    {
        var keyBytes = Encoding.UTF8.GetBytes(appKey);
        var msgBytes = Encoding.UTF8.GetBytes(message ?? string.Empty);
        var hash = HMACSHA256.HashData(keyBytes, msgBytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string SignParameters(IReadOnlyDictionary<string, string> parameters, string appKey = DefaultAppKey)
    {
        var canonical = BuildCanonicalSignString(parameters);
        return ComputeHmacSha256Hex(canonical, appKey);
    }

    /// <summary>
    /// 构造 <c>x-rpc-combo_token</c> 鉴权头：
    /// <c>ai={app_id};ci={channel_id};oi={open_id};ct={combo_token};si={hmac};bi={gameBiz}</c>。
    /// </summary>
    public static string BuildComboTokenHeader(
        string appId,
        string channelId,
        string openId,
        string comboToken,
        string gameBiz = DefaultGameBiz,
        string appKey = DefaultAppKey)
    {
        var signParams = new Dictionary<string, string>(4, StringComparer.Ordinal)
        {
            ["app_id"] = appId ?? string.Empty,
            ["channel_id"] = channelId ?? string.Empty,
            ["open_id"] = openId ?? string.Empty,
            ["combo_token"] = comboToken ?? string.Empty
        };
        var si = SignParameters(signParams, appKey);
        return $"ai={signParams["app_id"]};ci={signParams["channel_id"]};oi={signParams["open_id"]};ct={signParams["combo_token"]};si={si};bi={gameBiz}";
    }

    public static string BuildComboTokenHeader(MihoyoCloudCredentials creds, string appKey = DefaultAppKey)
    {
        ArgumentNullException.ThrowIfNull(creds);
        return BuildComboTokenHeader(
            creds.AppId,
            creds.ChannelId,
            creds.OpenId,
            creds.ComboToken,
            creds.GameBiz,
            appKey);
    }

    public Task<JsonObject> LoginAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
        => SendJsonAsync(HttpMethod.Post, "/gamer/api/login", creds, new JsonObject(), ct);

    public async Task<MihoyoWalletResult> GetWalletAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
    {
        var data = await SendJsonAsync(HttpMethod.Get, "/wallet/wallet/get", creds, null, ct).ConfigureAwait(false);
        return ParseWalletResult(data);
    }

    public Task<JsonObject> StatusCheckAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
        => SendJsonAsync(HttpMethod.Post, "/dispatcher/api/statusCheck", creds, new JsonObject(), ct);

    public async Task<IReadOnlyList<MihoyoDispatchNode>> GetNodesInfoAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
    {
        var data = await SendJsonAsync(HttpMethod.Post, "/dispatcher/api/getNodesInfo", creds, new JsonObject(), ct)
            .ConfigureAwait(false);
        var list = new List<MihoyoDispatchNode>();
        var nodesArr = data["node_list"] as JsonArray ?? data["nodes"] as JsonArray ?? data["list"] as JsonArray;
        if (nodesArr is not null)
        {
            foreach (var item in nodesArr)
            {
                if (item is not JsonObject obj) continue;
                var nodeId = ReadStringProperty(obj, "node_id") ?? ReadStringProperty(obj, "id") ?? string.Empty;
                var name = ReadStringProperty(obj, "name") ?? ReadStringProperty(obj, "region_name") ?? nodeId;
                var netVal = ReadDoubleProperty(obj, "net_value") ?? ReadDoubleProperty(obj, "rtt") ?? 0d;
                var regionIds = new List<string>();
                if (obj["region_ids"] is JsonArray rArr)
                {
                    foreach (var r in rArr)
                    {
                        var rs = r?.ToString();
                        if (!string.IsNullOrWhiteSpace(rs)) regionIds.Add(rs);
                    }
                }
                else if (ReadStringProperty(obj, "region_id") is { Length: > 0 } singleRegion)
                {
                    regionIds.Add(singleRegion);
                }

                if (!string.IsNullOrWhiteSpace(nodeId))
                {
                    list.Add(new MihoyoDispatchNode(nodeId, name, regionIds, netVal, obj));
                }
            }
        }
        return list.OrderBy(n => n.NetValue).ToList();
    }

    public Task<JsonObject> PreDispatchVerifyAsync(
        MihoyoCloudCredentials creds,
        string bizKey = DefaultGameBiz,
        CancellationToken ct = default)
    {
        var signMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["biz_key"] = bizKey
        };
        var body = new JsonObject
        {
            ["biz_key"] = bizKey,
            ["sign"] = SignParameters(signMap, _appKey)
        };
        return SendJsonAsync(HttpMethod.Post, "/dispatcher/api/preDispatchVerify", creds, body, ct);
    }

    public JsonObject BuildPaasDispatchPayload(MihoyoDispatchOptions? options = null)
    {
        var opt = options ?? new MihoyoDispatchOptions();
        var lang = string.IsNullOrWhiteSpace(opt.Lang) ? "zh-CN" : opt.Lang.Trim();
        var resolution = string.IsNullOrWhiteSpace(opt.Resolution) ? "1920x1080" : opt.Resolution.Trim();
        var bizKey = string.IsNullOrWhiteSpace(opt.BizKey) ? DefaultGameBiz : opt.BizKey.Trim();
        var codecType = opt.CodecType > 0 ? opt.CodecType : 1;
        var fps = opt.Fps > 0 ? opt.Fps : 60;
        var bitRate = opt.BitRate > 0 ? opt.BitRate : 5_120_000;
        var env = string.IsNullOrWhiteSpace(opt.Env) ? "2" : opt.Env.Trim();

        var userDataObj = new JsonObject
        {
            ["dpi"] = 1,
            ["w"] = opt.Width > 0 ? opt.Width : 1920,
            ["h"] = opt.Height > 0 ? opt.Height : 1080,
            ["lang"] = lang
        };
        var userDataJson = userDataObj.ToJsonString();
        var cmdLine = string.Empty;

        var signMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bit_rate"] = bitRate.ToString(CultureInfo.InvariantCulture),
            ["biz_key"] = bizKey,
            ["cmd_line"] = cmdLine,
            ["codec_type"] = codecType.ToString(CultureInfo.InvariantCulture),
            ["env"] = env,
            ["ext_data"] = string.Empty,
            ["fps"] = fps.ToString(CultureInfo.InvariantCulture),
            ["node_id"] = opt.NodeId ?? string.Empty,
            ["resolution"] = resolution,
            ["user_data"] = userDataJson
        };

        var regionsArr = new JsonArray();
        if (opt.RegionIds is { Count: > 0 })
        {
            foreach (var r in opt.RegionIds)
            {
                if (!string.IsNullOrWhiteSpace(r)) regionsArr.Add(r);
            }
            if (regionsArr.Count > 0)
            {
                signMap["regions"] = regionsArr.ToJsonString();
            }
        }

        var sign = SignParameters(signMap, _appKey);
        return new JsonObject
        {
            ["bit_rate"] = bitRate,
            ["biz_key"] = bizKey,
            ["cmd_line"] = cmdLine,
            ["codec_type"] = codecType,
            ["env"] = env,
            ["ext_data"] = string.Empty,
            ["fps"] = fps,
            ["hint"] = null,
            ["lang"] = lang,
            ["net_state"] = 0,
            ["node_id"] = opt.NodeId ?? string.Empty,
            ["queue_switch"] = opt.QueueSwitch,
            ["queue_type"] = opt.QueueType,
            ["regions"] = regionsArr,
            ["resolution"] = resolution,
            ["sign"] = sign,
            ["user_data"] = userDataJson,
            ["using_new_cmd_line"] = true
        };
    }

    public async Task<MihoyoDispatchResult> PaasDispatchAsync(
        MihoyoCloudCredentials creds,
        MihoyoDispatchOptions? options = null,
        CancellationToken ct = default)
    {
        var payload = BuildPaasDispatchPayload(options);
        var data = await SendJsonAsync(HttpMethod.Post, "/dispatcher/api/paasDispatch", creds, payload, ct)
            .ConfigureAwait(false);
        return ParseDispatchResult(data);
    }

    public async Task<MihoyoDispatchResult> GetDispatchTicketInfoAsync(
        MihoyoCloudCredentials creds,
        string ticket,
        string bizKey = DefaultGameBiz,
        CancellationToken ct = default)
    {
        var signMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["biz_key"] = bizKey,
            ["ticket"] = ticket
        };
        var body = new JsonObject
        {
            ["biz_key"] = bizKey,
            ["ticket"] = ticket,
            ["sign"] = SignParameters(signMap, _appKey)
        };
        var data = await SendJsonAsync(HttpMethod.Post, "/dispatcher/api/getDispatchTicketInfo", creds, body, ct)
            .ConfigureAwait(false);
        return ParseDispatchResult(data, fallbackTicket: ticket);
    }

    public Task<JsonObject> AckDispatchTicketAsync(
        MihoyoCloudCredentials creds,
        string ticket,
        string bizKey = DefaultGameBiz,
        CancellationToken ct = default)
    {
        var signMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["biz_key"] = bizKey,
            ["ticket"] = ticket
        };
        var body = new JsonObject
        {
            ["biz_key"] = bizKey,
            ["ticket"] = ticket,
            ["sign"] = SignParameters(signMap, _appKey)
        };
        return SendJsonAsync(HttpMethod.Post, "/dispatcher/api/ackDispatchTicket", creds, body, ct);
    }

    public Task<JsonObject> LeaveDispatchQueueAsync(
        MihoyoCloudCredentials creds,
        string ticket,
        string bizKey = DefaultGameBiz,
        int leaveType = 0,
        CancellationToken ct = default)
    {
        var signMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["biz_key"] = bizKey,
            ["ticket"] = ticket
        };
        var body = new JsonObject
        {
            ["biz_key"] = bizKey,
            ["ticket"] = ticket,
            ["leave_type"] = leaveType,
            ["sign"] = SignParameters(signMap, _appKey)
        };
        return SendJsonAsync(HttpMethod.Post, "/dispatcher/api/leaveDispatchQueue", creds, body, ct);
    }

    /// <summary>
    /// 完整执行纯 HTTP 登录 -> 钱包配额校验 -> 节点发现 -> 预校验 -> PaaS 调度排队 -> ACK -> 解码 <see cref="SdkStartGameParams"/>。
    /// </summary>
    public async Task<SdkStartGameParams> DispatchAndWaitAsync(
        MihoyoCloudCredentials creds,
        MihoyoDispatchOptions? options = null,
        int waitTimeoutSec = 180,
        Action<CloudQuotaInfo>? onQuotaObserved = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(creds);
        if (!creds.IsComplete)
        {
            throw new HeadlessTaskFailureException(
                "LOGIN_REQUIRED",
                "LOGIN_REQUIRED: 原生协议模式缺少米哈游云原神凭据 (open_id / combo_token)",
                exitCode: 21);
        }

        var opt = options ?? new MihoyoDispatchOptions { BizKey = creds.GameBiz };

        try
        {
            await LoginAsync(creds, ct).ConfigureAwait(false);
        }
        catch (MihoyoApiException ex) when (IsAuthRetcode(ex.Retcode))
        {
            throw new HeadlessTaskFailureException(
                "LOGIN_REQUIRED",
                $"LOGIN_REQUIRED: 米哈游云原神登录态已失效 (retcode={ex.Retcode}): {ex.ApiMessage}",
                exitCode: 21,
                innerException: ex);
        }

        // 1. 钱包与畅玩卡配额检查
        var wallet = await GetWalletAsync(creds, ct).ConfigureAwait(false);
        if (wallet.Quota.Checked)
        {
            onQuotaObserved?.Invoke(wallet.Quota);
            if (wallet.Quota.Exhausted)
            {
                throw new HeadlessTaskFailureException(
                    CloudQuotaInfo.NoPlaytimeErrorCode,
                    $"{CloudQuotaInfo.NoPlaytimeErrorCode}: {CloudQuotaInfo.NoPlaytimeErrorMessage}",
                    exitCode: CloudQuotaInfo.NoPlaytimeExitCode);
            }
        }

        // 2. 状态检查 + 节点信息
        try { await StatusCheckAsync(creds, ct).ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "云原神 statusCheck 非致命失败，继续调度");
        }

        var effectiveOpt = opt;
        if (string.IsNullOrWhiteSpace(effectiveOpt.NodeId))
        {
            try
            {
                var nodes = await GetNodesInfoAsync(creds, ct).ConfigureAwait(false);
                if (nodes.Count > 0)
                {
                    effectiveOpt = effectiveOpt with
                    {
                        NodeId = nodes[0].NodeId,
                        RegionIds = effectiveOpt.RegionIds.Count > 0 ? effectiveOpt.RegionIds : nodes[0].RegionIds
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogDebug(ex, "云原神 getNodesInfo 非致命失败，将使用默认节点调度");
            }
        }

        // 3. 调度前校验
        try { await PreDispatchVerifyAsync(creds, effectiveOpt.BizKey, ct).ConfigureAwait(false); }
        catch (MihoyoApiException ex) when (IsAuthRetcode(ex.Retcode))
        {
            throw new HeadlessTaskFailureException("LOGIN_REQUIRED", $"LOGIN_REQUIRED: {ex.ApiMessage}", exitCode: 21, innerException: ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "云原神 preDispatchVerify 非致命失败，继续 paasDispatch");
        }

        // 4. PaaS 调度
        var dispatch = await PaasDispatchAsync(creds, effectiveOpt, ct).ConfigureAwait(false);
        if (dispatch.SdkParams is not null && string.Equals(dispatch.ResultCode, "FINISHED", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(dispatch.Ticket))
            {
                try { await AckDispatchTicketAsync(creds, dispatch.Ticket, effectiveOpt.BizKey, ct).ConfigureAwait(false); } catch { }
            }
            return dispatch.SdkParams;
        }

        if (string.Equals(dispatch.ResultCode, "MAINTENANCE", StringComparison.OrdinalIgnoreCase))
        {
            throw new HeadlessTaskFailureException("GAME_NOT_READY", "GAME_NOT_READY: 云原神服务器维护中", exitCode: 22);
        }

        if (!string.Equals(dispatch.ResultCode, "QUEUED", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(dispatch.Ticket))
        {
            throw new HeadlessTaskFailureException(
                "GAME_NOT_READY",
                $"GAME_NOT_READY: 云原神 paasDispatch 返回未预期状态 ({dispatch.ResultCode})",
                exitCode: 22);
        }

        // 5. 轮询排队票据
        var ticket = dispatch.Ticket;
        var deadline = Environment.TickCount64 + Math.Max(15, waitTimeoutSec) * 1000L;
        _logger?.LogInformation("云原神原生调度进入排队 (ticket={Ticket}, pos={Pos})", ticket, dispatch.QueuePosition?.ToString() ?? "?");

        try
        {
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

                var poll = await GetDispatchTicketInfoAsync(creds, ticket, effectiveOpt.BizKey, ct).ConfigureAwait(false);
                if (string.Equals(poll.TicketStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase)
                    && poll.SdkParams is not null)
                {
                    try { await AckDispatchTicketAsync(creds, ticket, effectiveOpt.BizKey, ct).ConfigureAwait(false); } catch { }
                    return poll.SdkParams;
                }

                if (poll.TicketStatus is "FAILED" or "GAME_MAINTENANCE" or "OP_KICK_OUT" or "DEVICE_CONFLICT" or "TIMEOUT")
                {
                    throw new HeadlessTaskFailureException(
                        "GAME_NOT_READY",
                        $"GAME_NOT_READY: 云原神排队终止 (ticket_status={poll.TicketStatus})",
                        exitCode: 22);
                }
            }

            try { await LeaveDispatchQueueAsync(creds, ticket, effectiveOpt.BizKey, 0, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new HeadlessTaskFailureException(
                "QUEUE_TIMEOUT",
                $"QUEUE_TIMEOUT: 等待云原神原生调度排队超时 ({waitTimeoutSec}s)",
                exitCode: 124);
        }
        catch (OperationCanceledException)
        {
            try { await LeaveDispatchQueueAsync(creds, ticket, effectiveOpt.BizKey, 0, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    public static MihoyoWalletResult ParseWalletResult(JsonObject data)
    {
        var coinObj = data["coin"] as JsonObject;
        var freeObj = data["free_time"] as JsonObject;
        var cardObj = data["play_card"] as JsonObject;

        var freeMinutes = ReadIntProperty(freeObj, "free_time") ?? ReadIntProperty(data, "free_time");
        var coinNum = ReadIntProperty(coinObj, "coin_num") ?? ReadIntProperty(data, "coin_num");
        var exchange = ReadIntProperty(coinObj, "exchange") ?? 10;
        if (exchange <= 0) exchange = 10;
        var playCardSec = ReadLongProperty(cardObj, "remaining_sec");
        var playCardShortMsg = ReadStringProperty(cardObj, "short_msg") ?? string.Empty;
        var playCardMsg = ReadStringProperty(cardObj, "msg") ?? string.Empty;

        var quota = ParseWalletToCloudQuota(data);
        return new MihoyoWalletResult(
            freeMinutes,
            coinNum,
            exchange,
            playCardSec,
            playCardShortMsg,
            playCardMsg,
            quota,
            data);
    }

    public static CloudQuotaInfo ParseWalletToCloudQuota(JsonObject? data)
    {
        if (data is null) return CloudQuotaInfo.Empty();

        var coinObj = data["coin"] as JsonObject;
        var freeObj = data["free_time"] as JsonObject;
        var cardObj = data["play_card"] as JsonObject;

        var freeMinutes = ReadIntProperty(freeObj, "free_time");
        var coinNum = ReadIntProperty(coinObj, "coin_num");
        var exchange = ReadIntProperty(coinObj, "exchange") ?? 10;
        if (exchange <= 0) exchange = 10;
        int? paidMinutes = coinNum.HasValue
            ? (coinNum.Value <= 0 ? 0 : Math.Max(1, coinNum.Value / exchange))
            : null;

        var playCardSec = ReadLongProperty(cardObj, "remaining_sec");
        var playCardMsg = ReadStringProperty(cardObj, "short_msg") ?? ReadStringProperty(cardObj, "msg") ?? string.Empty;
        var playCardStatus = ReadIntProperty(cardObj, "play_card_status");

        bool? hasPass = null;
        int? passDaysLeft = null;
        var passExpireText = string.Empty;
        if (playCardSec is > 0)
        {
            hasPass = true;
            passDaysLeft = (int)(playCardSec.Value / 86400L);
            passExpireText = passDaysLeft.Value > 0
                ? $"剩余{passDaysLeft.Value}天"
                : $"剩余{Math.Max(1, playCardSec.Value / 3600L)}小时";
        }
        else if (cardObj is not null && (playCardSec == 0 || playCardStatus == 0))
        {
            hasPass = false;
        }

        int? remainingMinutes = (freeMinutes, paidMinutes) switch
        {
            (int f, int p) => f + p,
            (int f, null) when f > 0 => f,
            (null, int p) when p > 0 => p,
            _ => ReadIntProperty(data, "total_time")
        };

        var isChecked = hasPass is not null || freeMinutes is not null || paidMinutes is not null || remainingMinutes is not null;
        var exhausted = isChecked && hasPass == false && remainingMinutes == 0;
        bool? canPlay = exhausted ? false : (hasPass == true || remainingMinutes is > 0 ? true : null);

        var summaryParts = new List<string>();
        if (hasPass == true) summaryParts.Add(string.IsNullOrEmpty(passExpireText) ? "畅玩卡 生效中" : $"畅玩卡 {passExpireText}");
        else if (hasPass == false) summaryParts.Add("未开通畅玩卡");
        if (remainingMinutes is not null) summaryParts.Add($"剩余时长 {CloudQuotaInfo.FormatRemainingMinutes(remainingMinutes)}");
        if (!string.IsNullOrWhiteSpace(playCardMsg)) summaryParts.Add(playCardMsg);

        return new CloudQuotaInfo
        {
            Supported = true,
            Checked = isChecked,
            HasPass = hasPass,
            PassName = hasPass is not null ? "畅玩卡" : string.Empty,
            PassDaysLeft = passDaysLeft,
            PassExpireText = passExpireText,
            RemainingMinutes = remainingMinutes,
            FreeMinutes = freeMinutes,
            PaidMinutes = paidMinutes,
            RemainingText = CloudQuotaInfo.FormatRemainingMinutes(remainingMinutes),
            CanPlay = canPlay,
            Exhausted = exhausted,
            RawSummary = string.Join(" | ", summaryParts)
        };
    }

    public static MihoyoDispatchResult ParseDispatchResult(JsonObject data, string? fallbackTicket = null)
    {
        var resultCode = ReadStringProperty(data, "result_code") ?? string.Empty;
        var ticketStatus = ReadStringProperty(data, "ticket_status") ?? string.Empty;
        var queueInfo = data["queue_info"] as JsonObject;
        var ticket = ReadStringProperty(data, "ticket")
                     ?? ReadStringProperty(queueInfo, "ticket")
                     ?? fallbackTicket
                     ?? string.Empty;
        var queuePos = ReadIntProperty(queueInfo, "branch_queue_len")
                       ?? ReadIntProperty(queueInfo, "queue_len")
                       ?? ReadIntProperty(data, "queue_len");
        var waitSec = ReadIntProperty(queueInfo, "wait_time")
                      ?? ReadIntProperty(queueInfo, "estimated_wait_time");
        var finishResult = data["finish_result"] as JsonObject;

        SdkStartGameParams? sdkParams = null;
        var sdkParamRaw = ReadStringProperty(finishResult, "sdk_param")
                          ?? ReadStringProperty(data, "sdk_param");
        if (!string.IsNullOrWhiteSpace(sdkParamRaw))
        {
            sdkParams = SdkStartGameParams.DecodeBase64(sdkParamRaw);
        }

        return new MihoyoDispatchResult(
            resultCode,
            ticket,
            ticketStatus,
            queuePos,
            waitSec,
            finishResult,
            sdkParams,
            data);
    }

    private async Task<JsonObject> SendJsonAsync(
        HttpMethod method,
        string path,
        MihoyoCloudCredentials creds,
        JsonObject? body,
        CancellationToken ct)
    {
        var url = $"{_baseUrl}{path}";
        using var req = new HttpRequestMessage(method, url);
        ApplyStandardHeaders(req, creds);

        if (body is not null)
        {
            var json = body.ToJsonString();
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode} from {path}: {respText}");
        }

        var root = JsonNode.Parse(respText) as JsonObject
                   ?? throw new InvalidOperationException($"接口 {path} 返回非 JSON 对象响应");
        var retcode = ReadIntProperty(root, "retcode") ?? 0;
        var message = ReadStringProperty(root, "message") ?? string.Empty;
        if (retcode != 0)
        {
            throw new MihoyoApiException(path, retcode, message);
        }

        return root["data"] as JsonObject ?? new JsonObject();
    }

    private void ApplyStandardHeaders(HttpRequestMessage req, MihoyoCloudCredentials creds)
    {
        var deviceId = creds.EnsureDeviceId();
        req.Headers.TryAddWithoutValidation("x-rpc-combo_token", BuildComboTokenHeader(creds, _appKey));
        req.Headers.TryAddWithoutValidation("x-rpc-app_id", creds.AppId);
        req.Headers.TryAddWithoutValidation("x-rpc-client_type", creds.ClientType);
        req.Headers.TryAddWithoutValidation("x-rpc-app_version", creds.AppVersion);
        req.Headers.TryAddWithoutValidation("x-rpc-sys_version", "Windows 10");
        req.Headers.TryAddWithoutValidation("x-rpc-channel", "mihoyo");
        req.Headers.TryAddWithoutValidation("x-rpc-device_id", deviceId);
        req.Headers.TryAddWithoutValidation("x-rpc-device_name", "Chrome");
        req.Headers.TryAddWithoutValidation("x-rpc-device_model", "Chrome");
        req.Headers.TryAddWithoutValidation("x-rpc-vendor_id", "2");
        req.Headers.TryAddWithoutValidation("x-rpc-cg_game_biz", creds.GameBiz);
        req.Headers.TryAddWithoutValidation("x-rpc-op_biz", creds.OpBiz);
        req.Headers.TryAddWithoutValidation("x-rpc-language", "zh-CN");
        req.Headers.TryAddWithoutValidation("x-rpc-cps", "mihoyo");
        if (!string.IsNullOrWhiteSpace(creds.DeviceFp))
        {
            req.Headers.TryAddWithoutValidation("x-rpc-device_fp", creds.DeviceFp);
        }
        req.Headers.TryAddWithoutValidation("Origin", "https://ys.mihoyo.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://ys.mihoyo.com/cloud/");
    }

    private static bool IsAuthRetcode(int retcode)
        => retcode is -100 or -101 or -102 or -201 or -210 or -211 or -213 or -216 or -217 or -10001;

    private static string? ReadStringProperty(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToString();
    }

    private static int? ReadIntProperty(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return unchecked((int)l);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return null;
    }

    private static long? ReadLongProperty(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return null;
    }

    private static double? ReadDoubleProperty(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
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
