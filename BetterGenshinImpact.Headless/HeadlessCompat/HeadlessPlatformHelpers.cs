using System;
using System.Diagnostics;
using System.Drawing;

namespace BetterGenshinImpact.Helpers;

/// <summary>无头 Linux 平台安全的 OS 版本助手（避免调用 Windows ntdll.dll）。</summary>
public static class OsVersionHelper
{
    private static readonly Version _osVersion = Environment.OSVersion.Version;
    public static bool IsWindowsNT => false;
    public static bool IsWindowsXP => false;
    public static bool IsWindowsXP_OrGreater => false;
    public static bool IsWindowsVista => false;
    public static bool IsWindowsVista_OrGreater => false;
    public static bool IsWindows7 => false;
    public static bool IsWindows7_OrGreater => false;
    public static bool IsWindows8 => false;
    public static bool IsWindows8_OrGreater => false;
    public static bool IsWindows81 => false;
    public static bool IsWindows81_OrGreater => false;
    public static bool IsWindows10 => false;
    public static bool IsWindows10_OrGreater => false;
    public static bool IsWindows10_1507 => false;
    public static bool IsWindows10_1507_OrGreater => false;
    public static bool IsWindows10_1511 => false;
    public static bool IsWindows10_1511_OrGreater => false;
    public static bool IsWindows10_1607 => false;
    public static bool IsWindows10_1607_OrGreater => false;
    public static bool IsWindows10_1703 => false;
    public static bool IsWindows10_1703_OrGreater => false;
    public static bool IsWindows10_1709 => false;
    public static bool IsWindows10_1709_OrGreater => false;
    public static bool IsWindows10_1803 => false;
    public static bool IsWindows10_1803_OrGreater => false;
    public static bool IsWindows10_1809 => false;
    public static bool IsWindows10_1809_OrGreater => false;
    public static bool IsWindows10_1903 => false;
    public static bool IsWindows10_1903_OrGreater => false;
    public static bool IsWindows10_1909 => false;
    public static bool IsWindows10_1909_OrGreater => false;
    public static bool IsWindows10_2004 => false;
    public static bool IsWindows10_2004_OrGreater => false;
    public static bool IsWindows10_2009 => false;
    public static bool IsWindows10_2009_OrGreater => false;
    public static bool IsWindows10_21H1 => false;
    public static bool IsWindows10_21H1_OrGreater => false;
    public static bool IsWindows11 => false;
    public static bool IsWindows11_OrGreater => false;
    public static bool IsWindows11_22523 => false;
    public static bool IsWindows11_22523_OrGreater => false;
    public static Version GetOSVersion() => _osVersion;
    public static void ThrowIfNotVista() { }
    public static void ThrowIfNotWin7() { }
    public static void ThrowIfNotXP() { }
}

/// <summary>无头云原神虚拟主屏尺寸（固定 1920x1080 物理像素，与 CDP 视口 1:1 对齐）。</summary>
public class PrimaryScreen
{
    public static Size WorkingArea => new(1920, 1080);
}

/// <summary>无头云原神固定 1.0x DPI 缩放。</summary>
public class DpiHelper
{
    public static float GetScaleY(nint gameWindowHandle) => 1.0f;
    public static DpiScaleF GetScale(nint hWnd = 0) => new(1.0f, 1.0f);
}

[DebuggerDisplay("{ToString()}")]
public readonly struct DpiScaleF(float x = 1f, float y = 1f)
{
    private readonly float x = x;
    public float X => x;
    private readonly float y = y;
    public float Y => y;
    public DpiScaleF Reserve() => new(1f / x, 1f / y);
    public override string ToString() => $"{X},{Y}";
}
