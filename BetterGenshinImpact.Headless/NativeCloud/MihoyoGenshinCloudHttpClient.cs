using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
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

    [JsonPropertyName("aid")]
    public string Aid { get; set; } = string.Empty;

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

    [JsonPropertyName("passport_cookies")]
    public Dictionary<string, string>? PassportCookies { get; set; }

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

    public string ResolveAid()
    {
        if (!string.IsNullOrWhiteSpace(Aid)) return Aid.Trim();
        var fromLogin = ComboLoginResult?["aid"]?.ToString();
        if (!string.IsNullOrWhiteSpace(fromLogin)) return fromLogin.Trim();
        return OpenId.Trim();
    }

    public JsonObject BuildEffectiveComboLoginResult()
    {
        var obj = ComboLoginResult?.DeepClone() as JsonObject ?? new JsonObject();
        if (obj["app_id"] is null && !string.IsNullOrWhiteSpace(AppId)) obj["app_id"] = AppId;
        if (obj["channel_id"] is null && !string.IsNullOrWhiteSpace(ChannelId)) obj["channel_id"] = ChannelId;
        if (obj["open_id"] is null && !string.IsNullOrWhiteSpace(OpenId)) obj["open_id"] = OpenId;
        if (obj["combo_token"] is null && !string.IsNullOrWhiteSpace(ComboToken)) obj["combo_token"] = ComboToken;
        if (obj["device_id"] is null && !string.IsNullOrWhiteSpace(DeviceId)) obj["device_id"] = DeviceId;
        return obj;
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
        var envAid = Environment.GetEnvironmentVariable("BGI_MIHOYO_AID")
                     ?? Environment.GetEnvironmentVariable("CGM_MIHOYO_AID");
        var envComboToken = Environment.GetEnvironmentVariable("BGI_MIHOYO_COMBO_TOKEN")
                            ?? Environment.GetEnvironmentVariable("CGM_MIHOYO_COMBO_TOKEN");
        var envAppId = Environment.GetEnvironmentVariable("BGI_MIHOYO_APP_ID");
        var envChannelId = Environment.GetEnvironmentVariable("BGI_MIHOYO_CHANNEL_ID");
        var envDeviceId = Environment.GetEnvironmentVariable("BGI_MIHOYO_DEVICE_ID");
        var envDeviceFp = Environment.GetEnvironmentVariable("BGI_MIHOYO_DEVICE_FP");
        var envLoginJson = Environment.GetEnvironmentVariable("BGI_MIHOYO_COMBO_LOGIN_JSON");

        if (!string.IsNullOrWhiteSpace(envOpenId)) creds.OpenId = envOpenId.Trim();
        if (!string.IsNullOrWhiteSpace(envAid)) creds.Aid = envAid.Trim();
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
                    if (string.IsNullOrWhiteSpace(creds.Aid))
                        creds.Aid = loginObj["aid"]?.ToString() ?? string.Empty;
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

/// <summary>
/// <c>proto.common.PingSvrInfo</c>（来自 <c>/dispatcher/api/listPingServer</c> 响应的 <c>sdk_param</c> Base64 Protobuf 或 JSON <c>ping_svr</c>）。
/// 字段号与米哈游云原神线上 <c>cg-sdk</c> 1..9 完全一致。
/// </summary>
public sealed record MihoyoPingServerInfo(
    uint PingServerId,
    string Addr,
    string DisplayName,
    string RegionId,
    long ProvinceId,
    uint IspType,
    string NodeId,
    string WssUrl,
    bool IsIpv6 = false)
{
    public static List<MihoyoPingServerInfo> DecodeListPingSvrRspBase64(string base64OrUrlSafe)
    {
        if (string.IsNullOrWhiteSpace(base64OrUrlSafe))
            return new List<MihoyoPingServerInfo>();

        var normalized = base64OrUrlSafe.Trim().Replace('-', '+').Replace('_', '/');
        var mod = normalized.Length % 4;
        if (mod == 2) normalized += "==";
        else if (mod == 3) normalized += "=";

        var bytes = Convert.FromBase64String(normalized);
        return DecodeListPingSvrRspProtobuf(bytes);
    }

    /// <summary>解码 <c>proto.msg.ListPingSvrRsp</c>（repeated field 1: <c>proto.common.PingSvrInfo</c>）。</summary>
    public static List<MihoyoPingServerInfo> DecodeListPingSvrRspProtobuf(ReadOnlySpan<byte> data)
    {
        var list = new List<MihoyoPingServerInfo>();
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 0x07);
            if (fieldNumber <= 0)
                throw new FormatException($"无效的 ListPingSvrRsp Protobuf 字段号: {fieldNumber}");

            if (fieldNumber == 1 && wireType == 2)
            {
                var len = checked((int)ReadVarint(data, ref offset));
                if (len < 0 || offset + len > data.Length)
                    throw new FormatException($"ListPingSvrRsp PingSvrInfo 长度越界: len={len}");
                list.Add(DecodePingSvrInfoProtobuf(data.Slice(offset, len)));
                offset += len;
            }
            else
            {
                SkipField(data, ref offset, wireType);
            }
        }
        return list;
    }

    public static MihoyoPingServerInfo DecodePingSvrInfoProtobuf(ReadOnlySpan<byte> data)
    {
        uint pingServerId = 0;
        var addr = string.Empty;
        var displayName = string.Empty;
        var regionId = string.Empty;
        long provinceId = 0;
        uint ispType = 0;
        var nodeId = string.Empty;
        var wssUrl = string.Empty;
        var isIpv6 = false;

        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 0x07);
            if (fieldNumber <= 0)
                throw new FormatException($"无效的 PingSvrInfo Protobuf 字段号: {fieldNumber}");

            switch (fieldNumber)
            {
                case 1 when wireType == 0:
                    pingServerId = unchecked((uint)ReadVarint(data, ref offset));
                    break;
                case 2 when wireType == 2:
                    addr = ReadString(data, ref offset);
                    break;
                case 3 when wireType == 2:
                    displayName = ReadString(data, ref offset);
                    break;
                case 4 when wireType == 2:
                    regionId = ReadString(data, ref offset);
                    break;
                case 5 when wireType == 0:
                    provinceId = unchecked((long)ReadVarint(data, ref offset));
                    break;
                case 6 when wireType == 0:
                    ispType = unchecked((uint)ReadVarint(data, ref offset));
                    break;
                case 7 when wireType == 2:
                    nodeId = ReadString(data, ref offset);
                    break;
                case 8 when wireType == 2:
                    wssUrl = ReadString(data, ref offset);
                    break;
                case 9 when wireType == 0:
                    isIpv6 = ReadVarint(data, ref offset) != 0;
                    break;
                default:
                    SkipField(data, ref offset, wireType);
                    break;
            }
        }

        return new MihoyoPingServerInfo(
            pingServerId,
            addr,
            displayName,
            regionId,
            provinceId,
            ispType,
            nodeId,
            wssUrl,
            isIpv6);
    }

    public static byte[] EncodeListPingSvrRspProtobuf(IEnumerable<MihoyoPingServerInfo> items)
    {
        using var ms = new MemoryStream();
        foreach (var item in items)
        {
            var itemBytes = item.EncodeProtobuf();
            WriteVarint(ms, (1UL << 3) | 2UL);
            WriteVarint(ms, (ulong)itemBytes.Length);
            ms.Write(itemBytes, 0, itemBytes.Length);
        }
        return ms.ToArray();
    }

    public byte[] EncodeProtobuf()
    {
        using var ms = new MemoryStream();
        if (PingServerId != 0) WriteVarintField(ms, 1, PingServerId);
        WriteStringField(ms, 2, Addr);
        WriteStringField(ms, 3, DisplayName);
        WriteStringField(ms, 4, RegionId);
        if (ProvinceId != 0) WriteVarintField(ms, 5, unchecked((ulong)ProvinceId));
        if (IspType != 0) WriteVarintField(ms, 6, IspType);
        WriteStringField(ms, 7, NodeId);
        WriteStringField(ms, 8, WssUrl);
        if (IsIpv6) WriteVarintField(ms, 9, 1);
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
            if ((b & 0x80) == 0) return value;
            shift += 7;
            if (shift >= 64) throw new FormatException("Protobuf varint 超过 64 位上限");
        }
        throw new FormatException("Protobuf varint 数据截断");
    }

    private static string ReadString(ReadOnlySpan<byte> data, ref int offset)
    {
        var len = checked((int)ReadVarint(data, ref offset));
        if (len < 0 || offset + len > data.Length)
            throw new FormatException($"Protobuf length-delimited 字段越界: len={len}");
        var s = Encoding.UTF8.GetString(data.Slice(offset, len));
        offset += len;
        return s;
    }

    private static void SkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint(data, ref offset);
                break;
            case 1:
                if (offset + 8 > data.Length) throw new FormatException("Protobuf fixed64 字段截断");
                offset += 8;
                break;
            case 2:
                var len = checked((int)ReadVarint(data, ref offset));
                if (len < 0 || offset + len > data.Length) throw new FormatException("Protobuf length-delimited 跳过越界");
                offset += len;
                break;
            case 5:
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
    JsonObject Raw,
    bool Recommend = false);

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
    public string QueueType { get; init; } = string.Empty;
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
    public const string DefaultPassportApiBaseUrl = "https://passport-api.mihoyo.com";
    public const string DefaultSdkApiBaseUrl = "https://hk4e-sdk.mihoyo.com/hk4e_cn";
    public const string DefaultLoginPlatformAppId = "c76ync6mutq8";
    /// <summary>ys web.js <c>appEnv.appKey</c>：仅用于 dispatcher 接口（preDispatchVerify/paasDispatch/ticket/leaveQueue）签名。</summary>
    public const string DefaultAppKey = "7511caf05a67bb7ca33b1970ce6222a8";
    /// <summary>ys combo-web.js <c>app_key</c>：用于 <c>x-rpc-combo_token</c> 与 <c>combo/granter/login/v2/login</c> 签名。</summary>
    public const string DefaultComboAppKey = "d0d3a7342df2026a70f650b907800111";
    public const string DefaultAppId = "4";
    public const string DefaultChannelId = "1";
    public const string DefaultGameBiz = "hk4e_cn";
    public const string DefaultOpBiz = "clgm_cn";
    public const string DefaultClientType = "16";
    /// <summary>ys web.js mod 26975 <c>r.MK()</c> (<c>CloudWebPC = 22</c>)：用于 passport <c>webVerifyForGame</c> 与 combo-web <c>webLogin</c>/<c>v2/login</c>。</summary>
    public const string DefaultPassportClientType = "22";
    public const string DefaultAccountSdkVersion = "2.60.0";
    /// <summary>ys combo-web.js (<c>combo-web.8c4c099d.js</c>) <c>sdk_version</c>。</summary>
    public const string DefaultComboMdkVersion = "2.58.1";
    public const string DefaultAppVersion = "7.3.0";
    public const string DefaultCgSdkVersion = "6.1.0.66";
    /// <summary><c>proto.enumerate.ClientTerminalType.CTT_WEB_PC = 5</c>（用于 <c>StartGameReq.terminal_type</c>）。</summary>
    public const int DefaultTerminalType = 5;
    /// <summary><c>WebPC = 16</c>（用于 HTTP <c>listPingServer</c> <c>ext_data.platform</c>）。</summary>
    public const int DefaultPingPlatform = 16;
    public const int DefaultSpeedClientType = 7; // Web = 7, Mobile = 8
    public const int DefaultDesktopNetState = 4; // WIFI = 1, NET_4G = 2, UNKNOWN = 4
    public const int DefaultDesktopDpi = 96;
    public const int DefaultBitRate = 5_120_000;
    public const float DefaultBitrateMultiplier = 1.875f;

    public static int ResolveNativeBitRate()
    {
        var raw = Environment.GetEnvironmentVariable("BGI_NATIVE_BIT_RATE")
                  ?? Environment.GetEnvironmentVariable("CGM_NATIVE_BIT_RATE");
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Clamp(parsed, 2_000_000, 20_000_000);
        }
        return DefaultBitRate;
    }

    public static float ResolveNativeBitrateMultiplier()
    {
        var raw = Environment.GetEnvironmentVariable("BGI_NATIVE_BITRATE_MULTIPLIER")
                  ?? Environment.GetEnvironmentVariable("CGM_NATIVE_BITRATE_MULTIPLIER");
        if (!string.IsNullOrWhiteSpace(raw)
            && float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Clamp(parsed, 0.5f, 4.0f);
        }
        return DefaultBitrateMultiplier;
    }

    public JsonObject? LastQueueEstimate { get; private set; }

    /// <summary>
    /// 与浏览器 <c>JSON.stringify</c> 逐字节一致（不转义 <c>+</c>/<c>&amp;</c> 为 <c>\u002B</c>/<c>\u0026</c>）。
    /// </summary>
    private static readonly JsonSerializerOptions RelaxedCompactJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private readonly ILogger<MihoyoGenshinCloudHttpClient>? _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string _passportBaseUrl;
    private readonly string _sdkBaseUrl;
    private readonly string _appKey;
    private readonly string _comboAppKey;

    public MihoyoGenshinCloudHttpClient(
        ILogger<MihoyoGenshinCloudHttpClient>? logger = null,
        HttpClient? httpClient = null,
        string? baseUrl = null,
        string? appKey = null,
        string? comboAppKey = null,
        string? passportBaseUrl = null,
        string? sdkBaseUrl = null)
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
        _passportBaseUrl = string.IsNullOrWhiteSpace(passportBaseUrl) ? DefaultPassportApiBaseUrl : passportBaseUrl.Trim().TrimEnd('/');
        _sdkBaseUrl = string.IsNullOrWhiteSpace(sdkBaseUrl) ? DefaultSdkApiBaseUrl : sdkBaseUrl.Trim().TrimEnd('/');
        _appKey = string.IsNullOrWhiteSpace(appKey) ? DefaultAppKey : appKey.Trim();
        _comboAppKey = string.IsNullOrWhiteSpace(comboAppKey) ? DefaultComboAppKey : comboAppKey.Trim();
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
    /// <c>ai={app_id};ci={channel_id};oi={open_id};ct={combo_token};si={hmac};bi={gameBiz}</c>（使用 combo-web <c>app_key</c> 签名）。
    /// </summary>
    public static string BuildComboTokenHeader(
        string appId,
        string channelId,
        string openId,
        string comboToken,
        string gameBiz = DefaultGameBiz,
        string appKey = DefaultComboAppKey)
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

    public static string BuildComboTokenHeader(MihoyoCloudCredentials creds, string appKey = DefaultComboAppKey)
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

    /// <summary>
    /// 从既有 Chromium 浏览器登录态（<c>Default/Cookies</c> 中 <c>.mihoyo.com</c> Cookie）引导换取内存态 <c>combo_login_result</c>：
    /// 1) <c>POST passport-api.mihoyo.com/account/ma-cn-session/web/webVerifyForGame</c> 校验并刷新通行证会话；
    /// 2) 优先 <c>POST hk4e-sdk.mihoyo.com/hk4e_cn/combo/granter/login/webLogin</c>（对齐线上 <c>combo-web</c>），
    ///    若返回无 <c>combo_token</c> 且 step1 含 <c>(aid/uid, token)</c>，则自动回退到 <c>combo/granter/login/v2/login</c>（使用 <c>DefaultComboAppKey</c> 签名）。
    /// </summary>
    /// <summary>
    /// 优先尝试从已保存的 <see cref="MihoyoCloudCredentials.PassportCookies"/> 换取/刷新 <c>combo_token</c>（纯 HTTP 零浏览器），
    /// 若缺失或失效则回退读取 Chromium <c>Default/Cookies</c>。
    /// </summary>
    public async Task<MihoyoCloudCredentials?> TryBootstrapFromSavedCookiesOrChromiumAsync(
        string dataDir,
        string accountTag,
        MihoyoCloudCredentials? seedCreds = null,
        CancellationToken ct = default)
    {
        if (seedCreds?.PassportCookies is { Count: > 0 } savedCookies)
        {
            var items = savedCookies
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .Select(kv => new ChromiumCookieEntry(".mihoyo.com", kv.Key, kv.Value, "/", 0, true, false))
                .ToList();
            if (items.Count > 0)
            {
                var snap = new ChromiumMihoyoCookieSnapshot(
                    SourceDbPath: "passport_cookies",
                    Cookies: items,
                    DeviceId: seedCreds.DeviceId,
                    DeviceFp: seedCreds.DeviceFp);
                var fromSaved = await BootstrapFromCookiesAsync(snap, seedCreds, ct).ConfigureAwait(false);
                if (fromSaved is { IsComplete: true })
                {
                    MihoyoCloudCredentials.SaveToDisk(dataDir, accountTag, fromSaved);
                    return fromSaved;
                }
            }
        }

        var fromChrome = await TryBootstrapFromChromiumCookiesAsync(dataDir, accountTag, seedCreds, ct).ConfigureAwait(false);
        if (fromChrome is { IsComplete: true })
        {
            MihoyoCloudCredentials.SaveToDisk(dataDir, accountTag, fromChrome);
        }
        return fromChrome;
    }

    public async Task<MihoyoCloudCredentials?> TryBootstrapFromChromiumCookiesAsync(
        string dataDir,
        string accountTag,
        MihoyoCloudCredentials? seedCreds = null,
        CancellationToken ct = default)
    {
        var snapshot = ChromiumCookieReader.TryReadMihoyoCookiesForAccount(dataDir, accountTag, _logger);
        if (snapshot is null || !snapshot.HasCookies)
        {
            _logger?.LogDebug("未在账号 {Account} 的 Chromium Profile 中找到 .mihoyo.com Cookies", accountTag);
            return null;
        }

        _logger?.LogInformation("已从 Chromium Profile 读取 {Count} 条 .mihoyo.com Cookies ({Path})，尝试换取原生 combo_token",
            snapshot.Cookies.Count, snapshot.SourceDbPath);
        return await BootstrapFromCookiesAsync(snapshot, seedCreds, ct).ConfigureAwait(false);
    }

    public async Task<MihoyoCloudCredentials?> BootstrapFromCookiesAsync(
        ChromiumMihoyoCookieSnapshot snapshot,
        MihoyoCloudCredentials? seedCreds = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.HasCookies) return null;

        var deviceId = !string.IsNullOrWhiteSpace(snapshot.DeviceId)
            ? snapshot.DeviceId.Trim()
            : (!string.IsNullOrWhiteSpace(seedCreds?.DeviceId) ? seedCreds.DeviceId.Trim() : Guid.NewGuid().ToString("D"));
        var deviceFp = !string.IsNullOrWhiteSpace(snapshot.DeviceFp)
            ? snapshot.DeviceFp.Trim()
            : (seedCreds?.DeviceFp?.Trim() ?? string.Empty);
        var appId = !string.IsNullOrWhiteSpace(seedCreds?.AppId) ? seedCreds.AppId.Trim() : DefaultAppId;
        var channelId = !string.IsNullOrWhiteSpace(seedCreds?.ChannelId) ? seedCreds.ChannelId.Trim() : DefaultChannelId;

        var cookieJar = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in snapshot.Cookies)
        {
            if (!string.IsNullOrWhiteSpace(c.Name))
            {
                cookieJar[c.Name] = c.Value;
            }
        }

        string BuildJarHeader() => string.Join("; ", cookieJar.Select(kv => $"{kv.Key}={kv.Value}"));

        void MergeSetCookies(HttpResponseMessage resp)
        {
            if (!resp.Headers.TryGetValues("Set-Cookie", out var setCookies)) return;
            foreach (var raw in setCookies)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var firstPart = raw.Split(';', 2)[0];
                var eq = firstPart.IndexOf('=');
                if (eq <= 0) continue;
                var name = firstPart[..eq].Trim();
                var val = firstPart[(eq + 1)..].Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    cookieJar[name] = val;
                }
            }
        }

        // Step 1: POST passport-api.mihoyo.com/account/ma-cn-session/web/webVerifyForGame
        var verifiedAid = string.Empty;
        var verifiedToken = string.Empty;
        try
        {
            using var verifyReq = new HttpRequestMessage(HttpMethod.Post, $"{_passportBaseUrl}/account/ma-cn-session/web/webVerifyForGame")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            verifyReq.Headers.TryAddWithoutValidation("Cookie", BuildJarHeader());
            ApplyPassportVerifyHeaders(verifyReq, deviceId, deviceFp);

            using var verifyResp = await _http.SendAsync(verifyReq, ct).ConfigureAwait(false);
            MergeSetCookies(verifyResp);
            var verifyBody = await verifyResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (verifyResp.IsSuccessStatusCode && JsonNode.Parse(verifyBody) is JsonObject verifyRoot)
            {
                var retcode = ReadIntProperty(verifyRoot, "retcode") ?? -1;
                if (retcode == 0 && verifyRoot["data"] is JsonObject verifyData)
                {
                    var userInfo = verifyData["user_info"] as JsonObject;
                    var tokenObj = verifyData["token"] as JsonObject;
                    verifiedAid = ReadStringProperty(userInfo, "aid")
                                  ?? ReadStringProperty(userInfo, "uid")
                                  ?? ReadStringProperty(verifyData, "aid")
                                  ?? string.Empty;
                    verifiedToken = ReadStringProperty(tokenObj, "token")
                                    ?? ReadStringProperty(verifyData, "game_token")
                                    ?? ReadStringProperty(verifyData, "token")
                                    ?? string.Empty;
                }
                else
                {
                    _logger?.LogWarning("webVerifyForGame 返回 retcode={Retcode}: {Msg}",
                        retcode, ReadStringProperty(verifyRoot, "message") ?? string.Empty);
                    return null;
                }
            }
            else
            {
                _logger?.LogWarning("webVerifyForGame HTTP {Code} 失败", (int)verifyResp.StatusCode);
                return null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "webVerifyForGame 调用异常，无法从 Chromium Cookies 换取原生凭据");
            return null;
        }

        // Step 2a: 优先调用 combo/granter/login/webLogin（对齐线上 combo-web Wn()）
        JsonObject? comboData = null;
        try
        {
            var webLoginBody = new JsonObject
            {
                ["app_id"] = int.TryParse(appId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var appIdNum) ? appIdNum : 4,
                ["channel_id"] = int.TryParse(channelId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var chIdNum) ? chIdNum : 1
            };
            using var wlReq = new HttpRequestMessage(HttpMethod.Post, $"{_sdkBaseUrl}/combo/granter/login/webLogin")
            {
                Content = new StringContent(webLoginBody.ToJsonString(), Encoding.UTF8, "application/json")
            };
            wlReq.Headers.TryAddWithoutValidation("Cookie", BuildJarHeader());
            ApplyComboSdkHeaders(wlReq, deviceId, deviceFp, channelId);

            using var wlResp = await _http.SendAsync(wlReq, ct).ConfigureAwait(false);
            var wlText = await wlResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (wlResp.IsSuccessStatusCode && JsonNode.Parse(wlText) is JsonObject wlRoot
                && (ReadIntProperty(wlRoot, "retcode") ?? -1) == 0
                && wlRoot["data"] is JsonObject wlData
                && !string.IsNullOrWhiteSpace(ReadStringProperty(wlData, "combo_token")))
            {
                comboData = wlData;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "combo/granter/login/webLogin 失败，准备尝试 v2/login 回退");
        }

        // Step 2b: 回退调用 combo/granter/login/v2/login（使用 DefaultComboAppKey 签名）
        if (comboData is null && !string.IsNullOrWhiteSpace(verifiedAid) && !string.IsNullOrWhiteSpace(verifiedToken))
        {
            try
            {
                var payload = BuildComboV2LoginPayload(appId, channelId, verifiedAid, verifiedToken, deviceId, _comboAppKey);
                using var v2Req = new HttpRequestMessage(HttpMethod.Post, $"{_sdkBaseUrl}/combo/granter/login/v2/login")
                {
                    Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
                };
                v2Req.Headers.TryAddWithoutValidation("Cookie", BuildJarHeader());
                ApplyComboSdkHeaders(v2Req, deviceId, deviceFp, channelId);

                using var v2Resp = await _http.SendAsync(v2Req, ct).ConfigureAwait(false);
                var v2Text = await v2Resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (v2Resp.IsSuccessStatusCode && JsonNode.Parse(v2Text) is JsonObject v2Root
                    && (ReadIntProperty(v2Root, "retcode") ?? -1) == 0
                    && v2Root["data"] is JsonObject v2Data
                    && !string.IsNullOrWhiteSpace(ReadStringProperty(v2Data, "combo_token")))
                {
                    comboData = v2Data;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "combo/granter/login/v2/login 回退调用失败");
            }
        }

        if (comboData is null)
        {
            return null;
        }

        var openId = ReadStringProperty(comboData, "open_id") ?? verifiedAid;
        var comboToken = ReadStringProperty(comboData, "combo_token") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(openId) || string.IsNullOrWhiteSpace(comboToken))
        {
            return null;
        }

        // 构造对齐线上 combo-web `_createComboLoginSuccResult` 的 combo_login_result
        var loginResult = BuildComboLoginResultObject(comboData, appId, channelId, openId, comboToken, deviceId, verifiedAid);

        return new MihoyoCloudCredentials
        {
            AppId = appId,
            ChannelId = channelId,
            OpenId = openId,
            Aid = string.IsNullOrWhiteSpace(verifiedAid) ? openId : verifiedAid,
            ComboToken = comboToken,
            GameBiz = seedCreds?.GameBiz is { Length: > 0 } gb ? gb : DefaultGameBiz,
            OpBiz = seedCreds?.OpBiz is { Length: > 0 } ob ? ob : DefaultOpBiz,
            ClientType = seedCreds?.ClientType is { Length: > 0 } ctStr ? ctStr : DefaultClientType,
            AppVersion = seedCreds?.AppVersion is { Length: > 0 } av ? av : DefaultAppVersion,
            DeviceId = deviceId,
            DeviceFp = deviceFp,
            ComboLoginResult = loginResult,
            PassportCookies = new Dictionary<string, string>(cookieJar, StringComparer.Ordinal)
        };
    }

    public static JsonObject BuildComboV2LoginPayload(
        string appId,
        string channelId,
        string uid,
        string token,
        string deviceId,
        string comboAppKey = DefaultComboAppKey)
    {
        var dataJson = new JsonObject
        {
            ["uid"] = uid,
            ["token"] = token,
            ["guest"] = false
        }.ToJsonString(RelaxedCompactJsonOptions);

        var signMap = new Dictionary<string, string>(4, StringComparer.Ordinal)
        {
            ["app_id"] = appId,
            ["channel_id"] = channelId,
            ["data"] = dataJson,
            ["device"] = deviceId
        };
        var sign = SignParameters(signMap, comboAppKey);

        return new JsonObject
        {
            ["app_id"] = int.TryParse(appId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid) ? aid : 4,
            ["channel_id"] = int.TryParse(channelId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cid) ? cid : 1,
            ["data"] = dataJson,
            ["device"] = deviceId,
            ["sign"] = sign
        };
    }

    private static JsonObject BuildComboLoginResultObject(
        JsonObject comboData,
        string appId,
        string channelId,
        string openId,
        string comboToken,
        string deviceId,
        string verifiedAid)
    {
        var merged = new JsonObject
        {
            ["device_id"] = deviceId,
            ["app_id"] = appId,
            ["channel_id"] = channelId,
            ["open_id"] = openId,
            ["combo_token"] = comboToken
        };
        if (!string.IsNullOrWhiteSpace(verifiedAid))
        {
            merged["aid"] = verifiedAid;
        }

        foreach (var kv in comboData)
        {
            if (kv.Key is "heartbeat" or "fatigue_remind") continue;
            merged[kv.Key] = kv.Value?.DeepClone();
        }

        if (ReadStringProperty(comboData, "data") is { Length: > 0 } innerDataStr)
        {
            try
            {
                if (JsonNode.Parse(innerDataStr) is JsonObject innerObj)
                {
                    foreach (var kv in innerObj)
                    {
                        merged[kv.Key] = kv.Value?.DeepClone();
                    }
                }
            }
            catch
            {
                // Keep raw data field when inner JSON is not an object
            }
        }

        return merged;
    }

    public static void ApplyPassportVerifyHeaders(HttpRequestMessage req, string deviceId, string? deviceFp = null)
    {
        req.Headers.TryAddWithoutValidation("x-rpc-app_id", DefaultLoginPlatformAppId);
        req.Headers.TryAddWithoutValidation("x-rpc-app_version", string.Empty);
        req.Headers.TryAddWithoutValidation("x-rpc-game_biz", DefaultGameBiz);
        req.Headers.TryAddWithoutValidation("x-rpc-sdk_version", DefaultAccountSdkVersion);
        req.Headers.TryAddWithoutValidation("x-rpc-client_type", DefaultPassportClientType);
        req.Headers.TryAddWithoutValidation("x-rpc-device_id", deviceId);
        if (!string.IsNullOrWhiteSpace(deviceFp))
        {
            req.Headers.TryAddWithoutValidation("x-rpc-device_fp", deviceFp);
        }
        req.Headers.TryAddWithoutValidation("Origin", "https://ys.mihoyo.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://ys.mihoyo.com/cloud/");
    }

    public static void ApplyComboSdkHeaders(HttpRequestMessage req, string deviceId, string? deviceFp, string channelId)
    {
        req.Headers.TryAddWithoutValidation("x-rpc-device_id", deviceId);
        if (!string.IsNullOrWhiteSpace(deviceFp))
        {
            req.Headers.TryAddWithoutValidation("x-rpc-device_fp", deviceFp);
        }
        req.Headers.TryAddWithoutValidation("x-rpc-language", "zh-cn");
        req.Headers.TryAddWithoutValidation("x-rpc-client_type", DefaultPassportClientType);
        req.Headers.TryAddWithoutValidation("x-rpc-game_biz", DefaultGameBiz);
        req.Headers.TryAddWithoutValidation("x-rpc-channel_id", channelId);
        req.Headers.TryAddWithoutValidation("x-rpc-mdk_version", DefaultComboMdkVersion);
        req.Headers.TryAddWithoutValidation("Origin", "https://ys.mihoyo.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://ys.mihoyo.com/cloud/");
    }

    public Task<JsonObject> LoginAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
        => SendJsonAsync(HttpMethod.Post, "/gamer/api/login", creds, new JsonObject(), ct);

    /// <summary>
    /// 自动查询未读弹窗通知并领取每日/版本免费时长（<c>type == 2 &amp;&amp; func_type == 9 &amp;&amp; num &gt; 0</c>）。
    /// 非致命辅助方法：任何接口异常仅记录调试日志，绝不阻断正常调度。
    /// </summary>
    public async Task<int> ClaimRewardNotificationsAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
    {
        var claimedMinutes = 0;
        JsonObject data;
        try
        {
            data = await SendJsonAsync(
                HttpMethod.Get,
                "/gamer/api/listNotifications?status=NotificationStatusUnread&type=NotificationTypePopup&is_sort=true",
                creds,
                null,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "云原神 listNotifications 非致命失败，跳过通知领取");
            return 0;
        }

        if (data["list"] is not JsonArray listArr) return 0;
        foreach (var node in listArr)
        {
            if (node is not JsonObject item) continue;
            var notifId = ReadStringProperty(item, "id")?.Trim();
            var status = ReadStringProperty(item, "status");
            var typeStr = ReadStringProperty(item, "type");
            if (string.IsNullOrWhiteSpace(notifId)
                || !string.Equals(status, "NotificationStatusUnread", StringComparison.Ordinal)
                || !string.Equals(typeStr, "NotificationTypePopup", StringComparison.Ordinal))
            {
                continue;
            }

            var msgRaw = ReadStringProperty(item, "msg");
            if (string.IsNullOrWhiteSpace(msgRaw)) continue;
            JsonObject? msgObj;
            try
            {
                msgObj = JsonNode.Parse(msgRaw) as JsonObject;
            }
            catch
            {
                continue;
            }
            if (msgObj is null) continue;

            var num = ReadIntProperty(msgObj, "num") ?? 0;
            var msgType = ReadIntProperty(msgObj, "type");
            var funcType = ReadIntProperty(msgObj, "func_type");
            if (msgType == 2 && funcType == 9 && num > 0)
            {
                try
                {
                    await SendJsonAsync(
                        HttpMethod.Post,
                        "/gamer/api/ackNotification",
                        creds,
                        new JsonObject { ["id"] = notifId },
                        ct).ConfigureAwait(false);
                    claimedMinutes += num;
                    _logger?.LogInformation(
                        "已自动领取云原神免费时长通知: +{Minutes}分钟 (id={Id}, msg={Msg})",
                        num, notifId, ReadStringProperty(msgObj, "msg") ?? string.Empty);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogDebug(ex, "云原神 ackNotification({Id}) 非致命失败", notifId);
                }
            }
        }

        return claimedMinutes;
    }

    public static JsonObject? ParseQueueEstimate(JsonObject? verifyData)
    {
        if (verifyData is null) return null;
        static JsonObject? Extract(JsonObject? q)
        {
            if (q is null) return null;
            return new JsonObject
            {
                ["queue_type"] = ReadStringProperty(q, "queue_type") ?? string.Empty,
                ["queue_length"] = ReadIntProperty(q, "queue_length") ?? ReadIntProperty(q, "queue_len"),
                ["queue_rank"] = ReadIntProperty(q, "queue_rank"),
                ["branch_queue_len"] = ReadIntProperty(q, "branch_queue_len"),
                ["waiting_time_min"] = ReadIntProperty(q, "waiting_time_min"),
                ["query_interval"] = ReadIntProperty(q, "query_interval")
            };
        }

        var normal = Extract(verifyData["queue_info"] as JsonObject);
        var coin = Extract(verifyData["prior_queue_info"] as JsonObject);
        if (normal is null && coin is null) return null;
        var result = new JsonObject();
        if (normal is not null) result["normal"] = normal;
        if (coin is not null) result["coin"] = coin;
        return result;
    }

    public async Task<MihoyoWalletResult> GetWalletAsync(MihoyoCloudCredentials creds, CancellationToken ct = default)
    {
        var data = await SendJsonAsync(HttpMethod.Get, "/wallet/wallet/get", creds, null, ct).ConfigureAwait(false);
        return ParseWalletResult(data);
    }

    public static JsonObject BuildStatusCheckPayload(string bizKey = DefaultGameBiz)
        => new()
        {
            ["biz_key"] = string.IsNullOrWhiteSpace(bizKey) ? DefaultGameBiz : bizKey.Trim()
        };

    public Task<JsonObject> StatusCheckAsync(
        MihoyoCloudCredentials creds,
        string? bizKey = null,
        CancellationToken ct = default)
    {
        var effectiveBiz = string.IsNullOrWhiteSpace(bizKey) ? creds.GameBiz : bizKey;
        return SendJsonAsync(HttpMethod.Post, "/dispatcher/api/statusCheck", creds, BuildStatusCheckPayload(effectiveBiz), ct);
    }

    public static JsonObject BuildListPingServerPayload(
        string bizKey = DefaultGameBiz,
        int platform = DefaultPingPlatform)
    {
        var extData = new JsonObject
        {
            ["platform"] = platform > 0 ? platform : DefaultPingPlatform
        }.ToJsonString(RelaxedCompactJsonOptions);
        return new JsonObject
        {
            ["biz_key"] = string.IsNullOrWhiteSpace(bizKey) ? DefaultGameBiz : bizKey.Trim(),
            ["ext_data"] = extData
        };
    }

    /// <summary>
    /// 从 <c>/dispatcher/api/listPingServer</c> 响应解析测速节点列表：
    /// 优先解码 <c>sdk_param</c>（Base64 Protobuf <c>proto.msg.ListPingSvrRsp</c>，对齐线上 <c>ys web.js</c> <c>ee()</c>），
    /// 若缺失则回退解析 JSON 数组 <c>ping_svr</c>/<c>ping_svr_infos</c>/<c>list</c>。
    /// </summary>
    public static List<MihoyoPingServerInfo> ParsePingServersResponse(JsonObject? data)
    {
        var result = new List<MihoyoPingServerInfo>();
        if (data is null) return result;

        var sdkParam = ReadStringProperty(data, "sdk_param");
        if (!string.IsNullOrWhiteSpace(sdkParam))
        {
            try
            {
                var decoded = MihoyoPingServerInfo.DecodeListPingSvrRspBase64(sdkParam);
                if (decoded.Count > 0)
                {
                    result.AddRange(decoded);
                    return result;
                }
            }
            catch
            {
                // Fall back to JSON fields when sdk_param is not valid protobuf
            }
        }

        var arr = data["ping_svr"] as JsonArray
                  ?? data["ping_svr_infos"] as JsonArray
                  ?? data["list"] as JsonArray;
        if (arr is not null)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var pingServerId = unchecked((uint)(ReadLongProperty(obj, "ping_server_id") ?? 0));
                var addr = ReadStringProperty(obj, "addr") ?? string.Empty;
                var displayName = ReadStringProperty(obj, "display_name") ?? string.Empty;
                var regionId = ReadStringProperty(obj, "region_id") ?? string.Empty;
                var provinceId = ReadLongProperty(obj, "province_id") ?? 0;
                var ispType = unchecked((uint)(ReadLongProperty(obj, "isp_type") ?? 0));
                var nodeId = ReadStringProperty(obj, "node_id") ?? string.Empty;
                var wssUrl = ReadStringProperty(obj, "wss_url") ?? string.Empty;
                var isIpv6 = ReadBoolProperty(obj, "is_ipv6") ?? false;
                if (!string.IsNullOrWhiteSpace(nodeId) || pingServerId != 0 || !string.IsNullOrWhiteSpace(wssUrl))
                {
                    result.Add(new MihoyoPingServerInfo(
                        pingServerId,
                        addr,
                        displayName,
                        regionId,
                        provinceId,
                        ispType,
                        nodeId,
                        wssUrl,
                        isIpv6));
                }
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<MihoyoPingServerInfo>> ListPingServerAsync(
        MihoyoCloudCredentials creds,
        string? bizKey = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(creds);
        var effectiveBiz = string.IsNullOrWhiteSpace(bizKey) ? creds.GameBiz : bizKey;
        var platform = int.TryParse(creds.ClientType, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPlat) && parsedPlat > 0
            ? parsedPlat
            : DefaultPingPlatform;
        var payload = BuildListPingServerPayload(effectiveBiz, platform);
        var data = await SendJsonAsync(HttpMethod.Post, "/dispatcher/api/listPingServer", creds, payload, ct)
            .ConfigureAwait(false);
        return ParsePingServersResponse(data);
    }

    /// <summary>
    /// 测量单个测速节点的 TCP 建连 RTT（毫秒），不可达或超时时回退到 <paramref name="fallbackRttMs"/>（默认 20ms）。
    /// </summary>
    public static async Task<int> MeasurePingServerRttMsAsync(
        MihoyoPingServerInfo server,
        int fallbackRttMs = 20,
        int timeoutMs = 1500,
        CancellationToken ct = default)
    {
        if (!TryExtractHostPort(server, out var host, out var port))
        {
            return fallbackRttMs;
        }

        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 200, 5000));
            var sw = Stopwatch.StartNew();
            await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();
            return Math.Clamp((int)Math.Round(sw.Elapsed.TotalMilliseconds), 1, 5000);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return fallbackRttMs;
        }
    }

    private static bool TryExtractHostPort(MihoyoPingServerInfo server, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        if (!string.IsNullOrWhiteSpace(server.WssUrl)
            && Uri.TryCreate(server.WssUrl.Trim(), UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            host = uri.Host;
            port = uri.Port > 0
                ? uri.Port
                : (string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) || string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ? 80 : 443);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(server.Addr))
        {
            var raw = server.Addr.Trim();
            if (Uri.TryCreate($"tcp://{raw}", UriKind.Absolute, out var addrUri) && !string.IsNullOrWhiteSpace(addrUri.Host))
            {
                host = addrUri.Host;
                port = addrUri.Port > 0 ? addrUri.Port : 443;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 构造 <c>/dispatcher/api/getNodesInfo</c> 所需的 <c>node</c> JSON 字符串（对齐线上 <c>ys web.js</c> + <c>cg-sdk</c> <c>doSpeedTest</c>）。
    /// 注意 <c>province_id</c> 按线上 <c>g.toString()</c> 输出为字符串。
    /// </summary>
    public static string BuildPingResultsNodeJson(
        IReadOnlyList<MihoyoPingServerInfo> servers,
        IReadOnlyDictionary<uint, int>? rttByServerId = null,
        double bandwidthMbps = 50d,
        int defaultRttMs = 20)
    {
        var pingResults = new JsonArray();
        if (servers is not null)
        {
            foreach (var s in servers)
            {
                var rtt = rttByServerId is not null && rttByServerId.TryGetValue(s.PingServerId, out var measured) && measured >= 0
                    ? measured
                    : defaultRttMs;
                pingResults.Add(new JsonObject
                {
                    ["ping_server_id"] = s.PingServerId,
                    ["node_id"] = s.NodeId ?? string.Empty,
                    ["display_name"] = s.DisplayName ?? string.Empty,
                    ["region_id"] = s.RegionId ?? string.Empty,
                    ["province_id"] = s.ProvinceId.ToString(CultureInfo.InvariantCulture),
                    ["isp_type"] = s.IspType,
                    ["rtt"] = rtt,
                    ["loss_rate"] = 0,
                    ["jitter"] = 0,
                    ["out_of_order"] = 0
                });
            }
        }

        var root = new JsonObject
        {
            ["bandwidth"] = bandwidthMbps,
            ["ping_results"] = pingResults
        };
        return root.ToJsonString(RelaxedCompactJsonOptions);
    }

    public static async Task<(string NodeJson, Dictionary<uint, int> RttByServerId)> BuildPingResultsNodeJsonAsync(
        IReadOnlyList<MihoyoPingServerInfo> servers,
        bool measureRtt = true,
        double bandwidthMbps = 50d,
        int fallbackRttMs = 20,
        CancellationToken ct = default)
    {
        var rttMap = new Dictionary<uint, int>();
        if (servers is { Count: > 0 })
        {
            if (measureRtt)
            {
                var tasks = servers.Select(async s =>
                {
                    var rtt = await MeasurePingServerRttMsAsync(s, fallbackRttMs, timeoutMs: 1500, ct).ConfigureAwait(false);
                    return (s.PingServerId, rtt);
                }).ToArray();
                var measured = await Task.WhenAll(tasks).ConfigureAwait(false);
                foreach (var (id, rtt) in measured)
                {
                    rttMap[id] = rtt;
                }
            }
            else
            {
                foreach (var s in servers)
                {
                    rttMap[s.PingServerId] = fallbackRttMs;
                }
            }
        }

        return (BuildPingResultsNodeJson(servers, rttMap, bandwidthMbps, fallbackRttMs), rttMap);
    }

    /// <summary>
    /// 当 <c>getNodesInfo</c> 异常或返回空列表时，从 <c>listPingServer</c> 结果中挑选最低 RTT 节点并提取 <c>node_id</c> 与 <c>region_ids</c> 作为回退，
    /// 确保 <c>preDispatchVerify</c> 与 <c>paasDispatch</c> 不会发送空 <c>node_id=""</c>。
    /// </summary>
    public static MihoyoDispatchNode? SelectFallbackNodeFromPingServers(
        IReadOnlyList<MihoyoPingServerInfo>? servers,
        IReadOnlyDictionary<uint, int>? rttByServerId = null,
        int defaultRttMs = 20)
    {
        if (servers is null || servers.Count == 0) return null;
        var candidates = servers
            .Where(s => !string.IsNullOrWhiteSpace(s.NodeId))
            .Select(s => (
                Server: s,
                Rtt: rttByServerId is not null && rttByServerId.TryGetValue(s.PingServerId, out var r) && r >= 0 ? r : defaultRttMs
            ))
            .OrderBy(x => x.Rtt)
            .ToList();
        if (candidates.Count == 0) return null;

        var best = candidates[0];
        var regionIds = servers
            .Where(s => string.Equals(s.NodeId, best.Server.NodeId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(s.RegionId))
            .Select(s => s.RegionId.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new MihoyoDispatchNode(
            best.Server.NodeId.Trim(),
            string.IsNullOrWhiteSpace(best.Server.DisplayName) ? best.Server.NodeId.Trim() : best.Server.DisplayName,
            regionIds,
            best.Rtt,
            new JsonObject
            {
                ["node_id"] = best.Server.NodeId,
                ["display_name"] = best.Server.DisplayName,
                ["region_id"] = best.Server.RegionId,
                ["rtt"] = best.Rtt
            },
            Recommend: false);
    }

    public static JsonObject BuildGetNodesInfoPayload(
        string bizKey = DefaultGameBiz,
        int speedClientType = DefaultSpeedClientType,
        string? node = null)
        => new()
        {
            ["biz_key"] = string.IsNullOrWhiteSpace(bizKey) ? DefaultGameBiz : bizKey.Trim(),
            ["node"] = node ?? string.Empty,
            ["speed_client_type"] = speedClientType > 0 ? speedClientType : DefaultSpeedClientType
        };

    /// <summary>
    /// 优先选择服务端推荐节点（<c>recommend == true</c>，对齐线上 <c>ys web.js</c> <c>be(e)</c>），其次按 <c>NetValue</c> 升序。
    /// </summary>
    public static MihoyoDispatchNode? SelectBestNode(IReadOnlyList<MihoyoDispatchNode>? nodes)
    {
        if (nodes is null || nodes.Count == 0) return null;
        return nodes
            .OrderByDescending(n => n.Recommend)
            .ThenBy(n => n.NetValue)
            .FirstOrDefault();
    }

    public Task<IReadOnlyList<MihoyoDispatchNode>> GetNodesInfoAsync(
        MihoyoCloudCredentials creds,
        string? bizKey = null,
        int speedClientType = DefaultSpeedClientType,
        CancellationToken ct = default)
        => GetNodesInfoAsync(creds, bizKey, speedClientType, node: null, ct);

    public async Task<IReadOnlyList<MihoyoDispatchNode>> GetNodesInfoAsync(
        MihoyoCloudCredentials creds,
        string? bizKey,
        int speedClientType,
        string? node,
        CancellationToken ct = default)
    {
        var effectiveBiz = string.IsNullOrWhiteSpace(bizKey) ? creds.GameBiz : bizKey;
        var payload = BuildGetNodesInfoPayload(effectiveBiz, speedClientType, node);
        var data = await SendJsonAsync(HttpMethod.Post, "/dispatcher/api/getNodesInfo", creds, payload, ct)
            .ConfigureAwait(false);
        var list = new List<MihoyoDispatchNode>();
        var nodesArr = data["nodes"] as JsonArray ?? data["node_list"] as JsonArray ?? data["list"] as JsonArray;
        if (nodesArr is not null)
        {
            foreach (var item in nodesArr)
            {
                if (item is not JsonObject obj) continue;
                var nodeId = ReadStringProperty(obj, "node_id") ?? ReadStringProperty(obj, "id") ?? string.Empty;
                var name = ReadStringProperty(obj, "name") ?? ReadStringProperty(obj, "region_name") ?? nodeId;
                var netVal = ReadDoubleProperty(obj, "net_value") ?? ReadDoubleProperty(obj, "rtt") ?? 0d;
                var recommend = ReadBoolProperty(obj, "recommend") ?? false;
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
                    list.Add(new MihoyoDispatchNode(nodeId, name, regionIds, netVal, obj, recommend));
                }
            }
        }
        return list
            .OrderByDescending(n => n.Recommend)
            .ThenBy(n => n.NetValue)
            .ToList();
    }

    public JsonObject BuildPreDispatchVerifyPayload(
        string bizKey = DefaultGameBiz,
        string? nodeId = null,
        IReadOnlyList<string>? regionIds = null)
    {
        var effectiveBiz = string.IsNullOrWhiteSpace(bizKey) ? DefaultGameBiz : bizKey.Trim();
        var effectiveNodeId = nodeId?.Trim() ?? string.Empty;
        var regionsArr = new JsonArray();
        if (regionIds is { Count: > 0 })
        {
            foreach (var r in regionIds)
            {
                if (!string.IsNullOrWhiteSpace(r)) regionsArr.Add(r.Trim());
            }
        }

        var signMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["biz_key"] = effectiveBiz,
            ["node_id"] = effectiveNodeId
        };
        if (regionsArr.Count > 0)
        {
            signMap["regions"] = regionsArr.ToJsonString(RelaxedCompactJsonOptions);
        }

        return new JsonObject
        {
            ["biz_key"] = effectiveBiz,
            ["node_id"] = effectiveNodeId,
            ["regions"] = regionsArr,
            ["sign"] = SignParameters(signMap, _appKey)
        };
    }

    public Task<JsonObject> PreDispatchVerifyAsync(
        MihoyoCloudCredentials creds,
        string bizKey = DefaultGameBiz,
        string? nodeId = null,
        IReadOnlyList<string>? regionIds = null,
        CancellationToken ct = default)
    {
        var body = BuildPreDispatchVerifyPayload(bizKey, nodeId, regionIds);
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
        var queueType = NormalizeQueueType(opt.QueueType);

        // 对齐线上 ys web.js mod 50757 `s()` 构造的 hk4e_cn deviceInfo (Base64 UTF-8)
        var deviceInfoJson = new JsonObject
        {
            ["deviceName"] = "Unknown",
            ["systemVersion"] = "Windows 10",
            ["deviceInfo"] = "operatingSystem:Windows 10&deviceModel:Unknown&processorCount:8&processorType:Unknown&systemMemorySize:8&graphicsDeviceName:Unknown"
        }.ToJsonString(RelaxedCompactJsonOptions);
        var deviceInfoB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(deviceInfoJson));

        var userDataObj = new JsonObject
        {
            ["dpi"] = DefaultDesktopDpi,
            ["w"] = opt.Width > 0 ? opt.Width : 1920,
            ["h"] = opt.Height > 0 ? opt.Height : 1080,
            ["lang"] = lang,
            ["di"] = deviceInfoB64
        };
        var userDataJson = userDataObj.ToJsonString(RelaxedCompactJsonOptions);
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
            ["net_state"] = DefaultDesktopNetState,
            ["node_id"] = opt.NodeId ?? string.Empty,
            ["queue_switch"] = opt.QueueSwitch,
            ["queue_type"] = queueType,
            ["regions"] = regionsArr,
            ["resolution"] = resolution,
            ["sign"] = sign,
            ["user_data"] = userDataJson,
            ["using_new_cmd_line"] = true
        };
    }

    private static string NormalizeQueueType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "coin", StringComparison.OrdinalIgnoreCase) || trimmed == "1")
        {
            return "coin";
        }
        return string.Empty;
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

        // 0. 自动领取未读免费时长奖励通知（每日15分钟 / 版本赠送时长等）
        await ClaimRewardNotificationsAsync(creds, ct).ConfigureAwait(false);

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
        try { await StatusCheckAsync(creds, opt.BizKey, ct).ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "云原神 statusCheck 非致命失败，继续调度");
        }

        var effectiveOpt = opt;
        if (string.IsNullOrWhiteSpace(effectiveOpt.NodeId))
        {
            IReadOnlyList<MihoyoPingServerInfo> pingServers = Array.Empty<MihoyoPingServerInfo>();
            Dictionary<uint, int>? rttByServerId = null;
            string? nodeJson = null;

            try
            {
                pingServers = await ListPingServerAsync(creds, effectiveOpt.BizKey, ct).ConfigureAwait(false);
                if (pingServers.Count > 0)
                {
                    (nodeJson, rttByServerId) = await BuildPingResultsNodeJsonAsync(
                        pingServers,
                        measureRtt: _ownsHttpClient,
                        bandwidthMbps: 50d,
                        fallbackRttMs: 20,
                        ct: ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogDebug(ex, "云原神 listPingServer 非致命失败，将直接尝试 getNodesInfo");
            }

            MihoyoDispatchNode? bestNode = null;
            try
            {
                var nodes = await GetNodesInfoAsync(creds, effectiveOpt.BizKey, DefaultSpeedClientType, nodeJson, ct).ConfigureAwait(false);
                bestNode = SelectBestNode(nodes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "云原神 getNodesInfo 失败，准备使用 listPingServer 节点回退");
            }

            if (bestNode is null || string.IsNullOrWhiteSpace(bestNode.NodeId))
            {
                bestNode = SelectFallbackNodeFromPingServers(pingServers, rttByServerId);
            }

            if (bestNode is not null && !string.IsNullOrWhiteSpace(bestNode.NodeId))
            {
                effectiveOpt = effectiveOpt with
                {
                    NodeId = bestNode.NodeId,
                    RegionIds = effectiveOpt.RegionIds.Count > 0 ? effectiveOpt.RegionIds : bestNode.RegionIds
                };
            }
        }

        // 3. 调度前校验（同时记录普通/优先队列预估）
        try
        {
            var verifyData = await PreDispatchVerifyAsync(creds, effectiveOpt.BizKey, effectiveOpt.NodeId, effectiveOpt.RegionIds, ct).ConfigureAwait(false);
            LastQueueEstimate = ParseQueueEstimate(verifyData);
            if (LastQueueEstimate is not null)
            {
                var normalEst = LastQueueEstimate["normal"] as JsonObject;
                var coinEst = LastQueueEstimate["coin"] as JsonObject;
                _logger?.LogInformation(
                    "云原神队列预估: 普通队列人数={NormalLen}/预计{NormalWait}分钟, 优先队列人数={CoinLen}/预计{CoinWait}分钟",
                    normalEst?["queue_length"]?.ToString() ?? "?",
                    normalEst?["waiting_time_min"]?.ToString() ?? "?",
                    coinEst?["queue_length"]?.ToString() ?? "?",
                    coinEst?["waiting_time_min"]?.ToString() ?? "?");
            }
        }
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
            (int f, int p) => Math.Max(0, f) + Math.Max(0, p),
            (int f, null) => Math.Max(0, f),
            (null, int p) => Math.Max(0, p),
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
            var json = body.ToJsonString(RelaxedCompactJsonOptions);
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
        req.Headers.TryAddWithoutValidation("x-rpc-combo_token", BuildComboTokenHeader(creds, _comboAppKey));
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
        req.Headers.TryAddWithoutValidation("x-rpc-language", "zh-cn");
        req.Headers.TryAddWithoutValidation("x-rpc-cps", "pc_mihoyo");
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

    private static bool? ReadBoolProperty(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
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
