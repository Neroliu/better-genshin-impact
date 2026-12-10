using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Semver;

namespace BetterGenshinImpact.Core.Config;

public class Global
{
    public static string Version { get; } = Assembly.GetEntryAssembly()?.
        GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.
        InformationalVersion!;

    public static string StartUpPath { get; set; } = AppContext.BaseDirectory;

    /// <summary>
    /// 可选的可写数据根目录（无头/容器模式下由 --data-dir 或 BGI_DATA_DIR 设置）。
    /// 非空时，User/、Data/、log/ 路径会重定向到此目录，程序内置 Assets/、GameTask/ 仍保留在 StartUpPath。
    /// </summary>
    public static string? DataPath { get; set; }

    public static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static string Absolute(string relativePath)
    {
        var normalized = OperatingSystem.IsWindows()
            ? relativePath
            : relativePath.Replace('\\', Path.DirectorySeparatorChar);

        if (!string.IsNullOrWhiteSpace(DataPath) && IsWritableDataRelativePath(normalized))
        {
            return Path.Combine(DataPath, normalized);
        }

        return Path.Combine(StartUpPath, normalized);
    }

    private static bool IsWritableDataRelativePath(string normalizedPath)
    {
        var trimmed = normalizedPath.TrimStart(Path.DirectorySeparatorChar, '/');
        return trimmed.Equals("User", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith($"User{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
               || trimmed.Equals("Data", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith($"Data{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
               || trimmed.Equals("log", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith($"log{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    public static string ScriptPath()
    {
        return Absolute("User\\JsScript");
    }

    public static string? ReadAllTextIfExist(string relativePath)
    {
        var path = Absolute(relativePath);
        if (File.Exists(path)) return File.ReadAllText(path);
        return null;
    }

    /// <summary>
    ///     新获取到的版本号与当前版本号比较，判断是否为新版本
    /// </summary>
    /// <param name="currentVersion">新获取到的版本</param>
    /// <returns></returns>
    public static bool IsNewVersion(string currentVersion)
    {
        return IsNewVersion(Version, currentVersion);
    }

    /// <summary>
    ///     新获取到的版本号与当前版本号比较，判断是否为新版本
    /// </summary>
    /// <param name="oldVersion">老版本</param>
    /// <param name="currentVersion">新获取到的版本</param>
    /// <returns>是否需要更新</returns>
    public static bool IsNewVersion(string oldVersion, string currentVersion)
    {
        try
        {
            var oldVersionX = SemVersion.Parse(oldVersion);
            var currentVersionX = SemVersion.Parse(currentVersion);

            if (currentVersionX.CompareSortOrderTo(oldVersionX) > 0)
                // 需要更新
                return true;
        }
        catch
        {
            ///
        }

        // 不需要更新
        return false;
    }

    public static void WriteAllText(string relativePath, string blackListJson)
    {
        var path = Absolute(relativePath);
        File.WriteAllText(path, blackListJson);
    }
}
