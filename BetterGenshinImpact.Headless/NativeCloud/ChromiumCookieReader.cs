using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BetterGenshinImpact.Headless.CdpCloud;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.NativeCloud;

public sealed record ChromiumCookieEntry(
    string HostKey,
    string Name,
    string Value,
    string Path,
    long ExpiresUtc,
    bool IsSecure,
    bool IsHttpOnly);

public sealed record ChromiumMihoyoCookieSnapshot(
    string SourceDbPath,
    IReadOnlyList<ChromiumCookieEntry> Cookies,
    string DeviceId,
    string DeviceFp)
{
    public bool HasCookies => Cookies.Count > 0;

    public string BuildCookieHeader(string? targetHost = null)
    {
        if (Cookies.Count == 0) return string.Empty;

        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in Cookies)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) continue;
            if (!string.IsNullOrWhiteSpace(targetHost) && !HostMatchesCookie(targetHost, c.HostKey))
            {
                continue;
            }
            selected[c.Name] = c.Value;
        }

        return string.Join("; ", selected.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    public static bool HostMatchesCookie(string targetHost, string cookieHostKey)
    {
        var host = targetHost.Trim().TrimStart('.').ToLowerInvariant();
        var key = cookieHostKey.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(key)) return false;
        if (key.StartsWith('.'))
        {
            var suffix = key[1..];
            return host.Equals(suffix, StringComparison.Ordinal)
                   || host.EndsWith("." + suffix, StringComparison.Ordinal);
        }
        return host.Equals(key, StringComparison.Ordinal);
    }
}

/// <summary>
/// 零额外 NuGet 依赖的 Chromium <c>Default/Cookies</c> SQLite 读取器（通过 P/Invoke 调用系统 <c>libsqlite3</c>）：
/// 支持明文 Cookie 以及 Linux Chromium <c>v10</c>/<c>v11</c> AES-128-CBC（PBKDF2-SHA1, <c>"peanuts"</c>, <c>"saltysalt"</c>, 1 次迭代），
/// 并自动兼容 Chromium 130+ 在密文明文前缀附加 32 字节 <c>SHA256(host_key)</c> 的格式。
/// </summary>
public static class ChromiumCookieReader
{
    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;

    private static readonly byte[] LinuxPeanutsKey = Rfc2898DeriveBytes.Pbkdf2(
        Encoding.UTF8.GetBytes("peanuts"),
        Encoding.UTF8.GetBytes("saltysalt"),
        iterations: 1,
        HashAlgorithmName.SHA1,
        outputLength: 16);

    private static readonly byte[] LinuxIv = Enumerable.Repeat((byte)' ', 16).ToArray();

    private static int _resolverInitialized;

    static ChromiumCookieReader()
    {
        EnsureDllResolver();
    }

    private static void EnsureDllResolver()
    {
        if (Interlocked.Exchange(ref _resolverInitialized, 1) != 0) return;
        NativeLibrary.SetDllImportResolver(typeof(ChromiumCookieReader).Assembly, ResolveSqliteLibrary);
    }

    private static IntPtr ResolveSqliteLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, "sqlite3_native", StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        string[] candidates = OperatingSystem.IsLinux()
            ? new[] { "libsqlite3.so.0", "libsqlite3.so", "sqlite3" }
            : OperatingSystem.IsMacOS()
                ? new[] { "libsqlite3.dylib", "sqlite3" }
                : new[] { "sqlite3.dll", "e_sqlite3.dll", "sqlite3" };

        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 按优先级枚举指定账号可能存在的 Chromium <c>Cookies</c> SQLite 文件路径。
    /// </summary>
    public static IReadOnlyList<string> ResolveCandidateCookieDbPaths(string dataDir, string accountTag)
    {
        var safeTag = CdpBrowserSession.SanitizeAccountTag(accountTag);
        var profileDirs = new List<string>();

        static void AddDir(List<string> list, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var full = Path.GetFullPath(dir.Trim());
            if (!list.Contains(full, StringComparer.Ordinal))
            {
                list.Add(full);
            }
        }

        // 1. 显式单账号 Profile 目录覆盖
        AddDir(profileDirs, Environment.GetEnvironmentVariable("BGI_BROWSER_PROFILE_DIR"));
        AddDir(profileDirs, Environment.GetEnvironmentVariable("CGM_BROWSER_PROFILE_DIR"));

        // 2. 与 CdpBrowserSession 一致的 Profile 根目录（BGI_PROFILE_ROOT 或 {dataDir}/profiles）
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            var profileRoot = CdpBrowserSession.ResolveProfileRoot(dataDir);
            AddDir(profileDirs, Path.Combine(profileRoot, safeTag));
            if (!string.Equals(safeTag, "default", StringComparison.Ordinal))
            {
                AddDir(profileDirs, profileRoot);
            }
        }

        // 3. CGM 共享浏览器 Profile 根目录或历史 browser_profiles 目录
        var cgmProfileRoot = Environment.GetEnvironmentVariable("CGM_BROWSER_PROFILE_ROOT");
        if (!string.IsNullOrWhiteSpace(cgmProfileRoot))
        {
            AddDir(profileDirs, Path.Combine(cgmProfileRoot.Trim(), safeTag));
        }
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            AddDir(profileDirs, Path.Combine(dataDir, "browser_profiles", safeTag));
        }

        var dbPaths = new List<string>();
        foreach (var dir in profileDirs)
        {
            dbPaths.Add(Path.Combine(dir, "Default", "Cookies"));
            dbPaths.Add(Path.Combine(dir, "Default", "Network", "Cookies"));
            dbPaths.Add(Path.Combine(dir, "Cookies"));
        }

        return dbPaths;
    }

    public static ChromiumMihoyoCookieSnapshot? TryReadMihoyoCookiesForAccount(
        string dataDir,
        string accountTag,
        ILogger? logger = null)
    {
        foreach (var dbPath in ResolveCandidateCookieDbPaths(dataDir, accountTag))
        {
            if (!File.Exists(dbPath)) continue;
            try
            {
                var snapshot = ReadMihoyoCookiesFromDb(dbPath, logger);
                if (snapshot is { HasCookies: true })
                {
                    return snapshot;
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "读取 Chromium Cookies 失败: {DbPath}", dbPath);
            }
        }

        return null;
    }

    /// <summary>
    /// 从指定 Chromium <c>Cookies</c> SQLite 文件读取所有 <c>*.mihoyo.com</c> 有效 Cookie。
    /// 先复制到临时目录再以只读方式打开，避免与运行中的 Chromium 发生文件锁冲突。
    /// </summary>
    public static ChromiumMihoyoCookieSnapshot? ReadMihoyoCookiesFromDb(string cookiesDbPath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(cookiesDbPath) || !File.Exists(cookiesDbPath))
        {
            return null;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi-cookies-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempDbPath = Path.Combine(tempDir, "Cookies");

        try
        {
            CopyFileShareReadWrite(cookiesDbPath, tempDbPath);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var sidecar = cookiesDbPath + suffix;
                if (File.Exists(sidecar))
                {
                    try { CopyFileShareReadWrite(sidecar, tempDbPath + suffix); } catch { }
                }
            }

            return QueryMihoyoCookiesReadOnly(tempDbPath, cookiesDbPath, logger);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CopyFileShareReadWrite(string src, string dst)
    {
        using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static ChromiumMihoyoCookieSnapshot? QueryMihoyoCookiesReadOnly(
        string tempDbPath,
        string originalDbPath,
        ILogger? logger)
    {
        var rc = sqlite3_open_v2(tempDbPath, out var db, SqliteOpenReadOnly, null);
        if (rc != SqliteOk || db == IntPtr.Zero)
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
            logger?.LogDebug("sqlite3_open_v2({DbPath}) 返回 {Code}", originalDbPath, rc);
            return null;
        }

        try
        {
            const string sql = """
                SELECT host_key, name, value, encrypted_value, path, expires_utc, is_secure, is_httponly
                FROM cookies
                WHERE host_key LIKE '%mihoyo.com'
                ORDER BY length(host_key) ASC, creation_utc ASC
                """;

            rc = sqlite3_prepare_v2(db, sql, -1, out var stmt, IntPtr.Zero);
            if (rc != SqliteOk || stmt == IntPtr.Zero)
            {
                logger?.LogDebug("sqlite3_prepare_v2 失败 (rc={Code})", rc);
                return null;
            }

            try
            {
                var nowChromiumUtc = GetCurrentChromiumMicroseconds();
                var entries = new List<ChromiumCookieEntry>();
                var deviceId = string.Empty;
                var deviceFp = string.Empty;

                while (sqlite3_step(stmt) == SqliteRow)
                {
                    var hostKey = ReadColumnText(stmt, 0);
                    var name = ReadColumnText(stmt, 1);
                    var plainValue = ReadColumnText(stmt, 2);
                    var encValue = ReadColumnBlob(stmt, 3);
                    var path = ReadColumnText(stmt, 4);
                    var expiresUtc = sqlite3_column_int64(stmt, 5);
                    var isSecure = sqlite3_column_int64(stmt, 6) != 0;
                    var isHttpOnly = sqlite3_column_int64(stmt, 7) != 0;

                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (expiresUtc > 0 && expiresUtc < nowChromiumUtc) continue;

                    var decoded = DecryptChromiumCookieValue(encValue, hostKey, plainValue);
                    if (string.IsNullOrEmpty(decoded)) continue;

                    entries.Add(new ChromiumCookieEntry(hostKey, name, decoded, path, expiresUtc, isSecure, isHttpOnly));

                    if (string.Equals(name, "_MHYUUID", StringComparison.Ordinal))
                    {
                        deviceId = decoded;
                    }
                    else if (string.Equals(name, "DEVICEFP", StringComparison.Ordinal))
                    {
                        deviceFp = decoded;
                    }
                }

                return new ChromiumMihoyoCookieSnapshot(originalDbPath, entries, deviceId, deviceFp);
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }
        finally
        {
            sqlite3_close(db);
        }
    }

    /// <summary>
    /// 解密单条 Chromium Cookie 值：支持明文、Linux <c>v10</c>/<c>v11</c>（<c>"peanuts"</c> PBKDF2-SHA1 1 轮 + AES-128-CBC）
    /// 以及 Chromium 130+ 的 32 字节 <c>SHA256(host_key)</c> 前缀剥离。
    /// </summary>
    public static string DecryptChromiumCookieValue(
        byte[]? encryptedValue,
        string hostKey,
        string? fallbackPlainValue = null)
    {
        if (encryptedValue is null || encryptedValue.Length == 0)
        {
            return fallbackPlainValue ?? string.Empty;
        }

        // Linux Chromium v10 / v11 prefix
        if (encryptedValue.Length > 3
            && encryptedValue[0] == (byte)'v'
            && encryptedValue[1] == (byte)'1'
            && (encryptedValue[2] == (byte)'0' || encryptedValue[2] == (byte)'1'))
        {
            try
            {
                var cipherLen = encryptedValue.Length - 3;
                if (cipherLen > 0 && cipherLen % 16 == 0)
                {
                    using var aes = Aes.Create();
                    aes.KeySize = 128;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = LinuxPeanutsKey;
                    aes.IV = LinuxIv;

                    using var decryptor = aes.CreateDecryptor();
                    var decrypted = decryptor.TransformFinalBlock(encryptedValue, 3, cipherLen);
                    var slice = StripChromiumDomainHashPrefix(decrypted, hostKey);
                    return Encoding.UTF8.GetString(slice);
                }
            }
            catch
            {
                // 解密失败时尝试回退明文字段
            }

            return fallbackPlainValue ?? string.Empty;
        }

        // 未加密直接存放在 encrypted_value 的情况
        if (!string.IsNullOrEmpty(fallbackPlainValue))
        {
            return fallbackPlainValue;
        }

        return Encoding.UTF8.GetString(encryptedValue);
    }

    private static ReadOnlySpan<byte> StripChromiumDomainHashPrefix(byte[] decrypted, string hostKey)
    {
        if (decrypted.Length >= 32 && !string.IsNullOrEmpty(hostKey))
        {
            var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(hostKey));
            if (decrypted.AsSpan(0, 32).SequenceEqual(expectedHash))
            {
                return decrypted.AsSpan(32);
            }
        }

        return decrypted;
    }

    private static long GetCurrentChromiumMicroseconds()
    {
        // Chromium epoch: 1601-01-01T00:00:00Z, in microseconds
        var epoch = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return (long)((DateTimeOffset.UtcNow - epoch).TotalMilliseconds * 1000.0);
    }

    private static string ReadColumnText(IntPtr stmt, int col)
    {
        var ptr = sqlite3_column_text(stmt, col);
        if (ptr == IntPtr.Zero) return string.Empty;
        var len = sqlite3_column_bytes(stmt, col);
        if (len <= 0) return string.Empty;
        var buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }

    private static byte[] ReadColumnBlob(IntPtr stmt, int col)
    {
        var len = sqlite3_column_bytes(stmt, col);
        if (len <= 0) return Array.Empty<byte>();
        var ptr = sqlite3_column_blob(stmt, col);
        if (ptr == IntPtr.Zero) return Array.Empty<byte>();
        var buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return buf;
    }

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr ppDb,
        int flags,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? zVfs);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(
        IntPtr db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string zSql,
        int nByte,
        out IntPtr ppStmt,
        IntPtr pzTail);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int iCol);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_column_bytes(IntPtr stmt, int iCol);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport("sqlite3_native", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr db);
}
