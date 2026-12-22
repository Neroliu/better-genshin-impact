using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input.Backends.WebSdk;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.NativeCloud;

/// <summary>
/// 原生协议模式 <see cref="IWebInputBridge"/>：
/// 将 <see cref="WebSdkInputBackend"/> 的所有 SDK 调用（以及直接的 <c>ClientCore</c> 键鼠调用）
/// 串行翻译为 <c>cgm-webrtc</c> 的 <c>POST /api/sessions/{id}/input</c> JSON 指令。
/// </summary>
public sealed class NativeWebInputBridge : IWebInputBridge, IDisposable
{
    private const long WarnIntervalMs = 10_000;
    private const int DefaultKeyHoldMs = 60;
    private const int DefaultClickHoldMs = 35;

    private static readonly Dictionary<string, (string Key, int Vk)> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["esc"] = ("escape", 27),
        ["escape"] = ("escape", 27),
        ["enter"] = ("enter", 13),
        ["return"] = ("enter", 13),
        ["tab"] = ("tab", 9),
        ["space"] = ("space", 32),
        ["spacebar"] = ("space", 32),
        [" "] = ("space", 32),
        ["shift"] = ("lshift", 160),
        ["lshift"] = ("lshift", 160),
        ["shiftleft"] = ("lshift", 160),
        ["rshift"] = ("rshift", 161),
        ["shiftright"] = ("rshift", 161),
        ["ctrl"] = ("lctrl", 162),
        ["control"] = ("lctrl", 162),
        ["lctrl"] = ("lctrl", 162),
        ["controlleft"] = ("lctrl", 162),
        ["rctrl"] = ("rctrl", 163),
        ["controlright"] = ("rctrl", 163),
        ["alt"] = ("lalt", 164),
        ["lalt"] = ("lalt", 164),
        ["altleft"] = ("lalt", 164),
        ["ralt"] = ("ralt", 165),
        ["altright"] = ("ralt", 165),
        ["meta"] = ("lwin", 91),
        ["cmd"] = ("lwin", 91),
        ["win"] = ("lwin", 91),
        ["metaleft"] = ("lwin", 91),
        ["metaright"] = ("rwin", 92),
        ["up"] = ("up", 38),
        ["arrowup"] = ("up", 38),
        ["down"] = ("down", 40),
        ["arrowdown"] = ("down", 40),
        ["left"] = ("left", 37),
        ["arrowleft"] = ("left", 37),
        ["right"] = ("right", 39),
        ["arrowright"] = ("right", 39),
        ["pgup"] = ("pageup", 33),
        ["pageup"] = ("pageup", 33),
        ["pgdn"] = ("pagedown", 34),
        ["pagedown"] = ("pagedown", 34),
        ["del"] = ("delete", 46),
        ["delete"] = ("delete", 46),
        ["ins"] = ("insert", 45),
        ["insert"] = ("insert", 45),
        ["bs"] = ("backspace", 8),
        ["backspace"] = ("backspace", 8),
        ["caps"] = ("capslock", 20),
        ["capslock"] = ("capslock", 20),
        ["home"] = ("home", 36),
        ["end"] = ("end", 35),
        ["pause"] = ("pause", 19),
        ["printscreen"] = ("printscreen", 44),
        ["numlock"] = ("numlock", 144),
        ["scrolllock"] = ("scrolllock", 145),
        ["plus"] = ("equal", 187),
        ["equal"] = ("equal", 187),
        ["="] = ("equal", 187),
        ["minus"] = ("minus", 189),
        ["-"] = ("minus", 189),
        ["comma"] = ("comma", 188),
        [","] = ("comma", 188),
        ["period"] = ("period", 190),
        ["."] = ("period", 190),
        ["slash"] = ("slash", 191),
        ["/"] = ("slash", 191),
        ["semicolon"] = ("semicolon", 186),
        [";"] = ("semicolon", 186),
        ["quote"] = ("quote", 222),
        ["'"] = ("quote", 222),
        ["bracketleft"] = ("bracketleft", 219),
        ["["] = ("bracketleft", 219),
        ["bracketright"] = ("bracketright", 221),
        ["]"] = ("bracketright", 221),
        ["backslash"] = ("backslash", 220),
        ["\\"] = ("backslash", 220),
        ["backquote"] = ("backquote", 192),
        ["`"] = ("backquote", 192),
        ["~"] = ("backquote", 192),
        ["numpadmultiply"] = ("numpadmultiply", 106),
        ["numpadadd"] = ("numpadadd", 107),
        ["numpadsubtract"] = ("numpadsubtract", 109),
        ["numpaddecimal"] = ("numpaddecimal", 110),
        ["numpaddivide"] = ("numpaddivide", 111)
    };

    private readonly Func<JsonObject, CancellationToken, Task>? _sender;
    private readonly ILogger? _logger;
    private readonly int _width;
    private readonly int _height;
    private readonly object _stateLock = new();
    private readonly HashSet<string> _pressedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pressedButtons = new(StringComparer.Ordinal);
    private readonly Channel<JsonObject>? _queue;
    private readonly CancellationTokenSource? _cts;
    private readonly Task? _pumpTask;

    private double _absX = 0.5;
    private double _absY = 0.5;
    private long _lastWarnTicks = long.MinValue;
    private volatile bool _disposed;

    public NativeWebInputBridge(
        NativeSidecarClient sidecar,
        string sessionId,
        ILogger? logger = null,
        int width = 1920,
        int height = 1080)
        : this(
            (cmd, ct) => sidecar.SendInputAsync(sessionId, cmd, ct),
            logger,
            width,
            height)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
    }

    public NativeWebInputBridge(
        Func<JsonObject, CancellationToken, Task>? sender,
        ILogger? logger = null,
        int width = 1920,
        int height = 1080)
    {
        _sender = sender;
        _logger = logger;
        _width = width > 0 ? width : 1920;
        _height = height > 0 ? height : 1080;

        if (_sender is not null)
        {
            _queue = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
            _cts = new CancellationTokenSource();
            _pumpTask = Task.Run(PumpLoopAsync);
        }
    }

    public (int X, int Y) CurrentPixelPosition
    {
        get
        {
            lock (_stateLock)
            {
                return ToPixel(_absX, _absY);
            }
        }
    }

    public void Invoke(string method, params object[] args)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (_disposed)
        {
            throw new InvalidOperationException("云原神原生协议输入桥已释放");
        }

        var commands = TranslateInvoke(method, args);
        if (_queue is null || commands.Count == 0) return;

        foreach (var cmd in commands)
        {
            _queue.Writer.TryWrite(cmd);
        }
    }

    /// <summary>
    /// 将 <see cref="WebSdkInputBackend"/> 或直接 SDK 方法调用翻译为 <c>cgm-webrtc</c> 输入指令列表。
    /// 纯内存无网络副作用，可直接用于单元测试与 <c>--self-test</c>。
    /// </summary>
    public IReadOnlyList<JsonObject> TranslateInvoke(string method, params object[]? args)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        var a = args ?? Array.Empty<object>();
        var list = new List<JsonObject>(2);

        lock (_stateLock)
        {
            switch (method)
            {
                case "setAbsPosition":
                {
                    if (a.Length >= 2 && TryToDouble(a[0], out var nx) && TryToDouble(a[1], out var ny))
                    {
                        UpdateAbsLocked(nx, ny);
                        var (px, py) = ToPixel(_absX, _absY);
                        list.Add(new JsonObject
                        {
                            ["op"] = "mouse_move",
                            ["x"] = px,
                            ["y"] = py
                        });
                    }
                    break;
                }

                case "mouseMove":
                {
                    // 支持 (dx, dy) / (dx, dy, x, y) / ({x,y}, {x,y})
                    if (a.Length >= 2 && TryExtractPoint(a[0], out var objAbsX, out var objAbsY)
                        && TryExtractPoint(a[1], out var objRelX, out var objRelY))
                    {
                        UpdateAbsLocked(objAbsX, objAbsY);
                        var (px, py) = ToPixel(_absX, _absY);
                        if (Math.Abs(objRelX) > 1e-6 || Math.Abs(objRelY) > 1e-6)
                        {
                            list.Add(new JsonObject
                            {
                                ["op"] = "mouse_move_rel",
                                ["dx"] = objRelX,
                                ["dy"] = objRelY
                            });
                        }
                        else
                        {
                            list.Add(new JsonObject
                            {
                                ["op"] = "mouse_move",
                                ["x"] = px,
                                ["y"] = py
                            });
                        }
                        break;
                    }

                    double dx = 0;
                    double dy = 0;
                    if (a.Length >= 1) _ = TryToDouble(a[0], out dx);
                    if (a.Length >= 2) _ = TryToDouble(a[1], out dy);

                    var absUpdated = false;
                    if (a.Length >= 4 && TryToDouble(a[2], out var x) && TryToDouble(a[3], out var y))
                    {
                        UpdateAbsLocked(x, y);
                        absUpdated = true;
                    }

                    if (Math.Abs(dx) > 1e-6 || Math.Abs(dy) > 1e-6)
                    {
                        list.Add(new JsonObject
                        {
                            ["op"] = "mouse_move_rel",
                            ["dx"] = dx,
                            ["dy"] = dy
                        });
                    }
                    else if (absUpdated)
                    {
                        var (px, py) = ToPixel(_absX, _absY);
                        list.Add(new JsonObject
                        {
                            ["op"] = "mouse_move",
                            ["x"] = px,
                            ["y"] = py
                        });
                    }
                    break;
                }

                case "mouseDown":
                {
                    var btn = NormalizeButton(a.Length >= 1 ? a[0]?.ToString() : "left");
                    ApplyOptionalPointLocked(a, 1);
                    list.Add(BuildMouseButtonCommandLocked("mouse_down", btn));
                    break;
                }

                case "mouseUp":
                {
                    var btn = NormalizeButton(a.Length >= 1 ? a[0]?.ToString() : "left");
                    ApplyOptionalPointLocked(a, 1);
                    list.Add(BuildMouseButtonCommandLocked("mouse_up", btn));
                    break;
                }

                case "mouseLeftButtonDown":
                    ApplyOptionalPointLocked(a, 0);
                    list.Add(BuildMouseButtonCommandLocked("mouse_down", "left"));
                    break;

                case "mouseLeftButtonUp":
                    ApplyOptionalPointLocked(a, 0);
                    list.Add(BuildMouseButtonCommandLocked("mouse_up", "left"));
                    break;

                case "mouseRightButtonDown":
                    ApplyOptionalPointLocked(a, 0);
                    list.Add(BuildMouseButtonCommandLocked("mouse_down", "right"));
                    break;

                case "mouseRightButtonUp":
                    ApplyOptionalPointLocked(a, 0);
                    list.Add(BuildMouseButtonCommandLocked("mouse_up", "right"));
                    break;

                case "mouseMiddleButtonDown":
                    ApplyOptionalPointLocked(a, 0);
                    list.Add(BuildMouseButtonCommandLocked("mouse_down", "middle"));
                    break;

                case "mouseMiddleButtonUp":
                    ApplyOptionalPointLocked(a, 0);
                    list.Add(BuildMouseButtonCommandLocked("mouse_up", "middle"));
                    break;

                case "click":
                {
                    var btn = NormalizeButton(a.Length >= 1 ? a[0]?.ToString() : "left");
                    var holdMs = a.Length >= 2 && TryToInt(a[1], out var h) ? Math.Max(0, h) : DefaultClickHoldMs;
                    ApplyOptionalPointLocked(a, 2);
                    var (px, py) = ToPixel(_absX, _absY);
                    list.Add(new JsonObject
                    {
                        ["op"] = "mouse_click",
                        ["button"] = btn,
                        ["x"] = px,
                        ["y"] = py,
                        ["hold_ms"] = holdMs
                    });
                    break;
                }

                case "scroll":
                case "mouseScroll":
                {
                    var delta = a.Length >= 1 && TryToInt(a[0], out var d) ? d : 0;
                    if (delta != 0)
                    {
                        int ticks;
                        int stepDelta;
                        if (Math.Abs(delta) < 120)
                        {
                            ticks = 1;
                            stepDelta = delta;
                        }
                        else
                        {
                            ticks = Math.Max(1, Math.Abs(delta) / 120);
                            stepDelta = delta >= 0 ? 120 : -120;
                        }
                        var (px, py) = ToPixel(_absX, _absY);
                        list.Add(new JsonObject
                        {
                            ["op"] = "mouse_wheel",
                            ["delta"] = stepDelta,
                            ["ticks"] = ticks,
                            ["x"] = px,
                            ["y"] = py
                        });
                    }
                    break;
                }

                case "keyDown":
                case "keyboardKeyDown":
                {
                    var (key, vk) = NormalizeKeyWithVk(a.Length >= 1 ? a[0] : null);
                    if (!string.IsNullOrEmpty(key))
                    {
                        _pressedKeys.Add(key);
                        list.Add(BuildKeyCommand("key_down", key, vk));
                    }
                    break;
                }

                case "keyUp":
                case "keyboardKeyUp":
                {
                    var (key, vk) = NormalizeKeyWithVk(a.Length >= 1 ? a[0] : null);
                    if (!string.IsNullOrEmpty(key))
                    {
                        _pressedKeys.Remove(key);
                        list.Add(BuildKeyCommand("key_up", key, vk));
                    }
                    break;
                }

                case "tapKey":
                {
                    var (key, vk) = NormalizeKeyWithVk(a.Length >= 1 ? a[0] : null);
                    var holdMs = a.Length >= 2 && TryToInt(a[1], out var h) ? Math.Max(0, h) : DefaultKeyHoldMs;
                    if (!string.IsNullOrEmpty(key))
                    {
                        var cmd = BuildKeyCommand("key_press", key, vk);
                        cmd["hold_ms"] = holdMs;
                        list.Add(cmd);
                    }
                    break;
                }

                case "releaseAll":
                {
                    foreach (var key in _pressedKeys)
                    {
                        var (_, vk) = NormalizeKeyWithVk(key);
                        list.Add(BuildKeyCommand("key_up", key, vk));
                    }
                    _pressedKeys.Clear();

                    var (px, py) = ToPixel(_absX, _absY);
                    foreach (var btn in _pressedButtons)
                    {
                        list.Add(new JsonObject
                        {
                            ["op"] = "mouse_up",
                            ["button"] = btn,
                            ["x"] = px,
                            ["y"] = py
                        });
                    }
                    _pressedButtons.Clear();
                    break;
                }

                default:
                    _logger?.LogDebug("NativeWebInputBridge 忽略未映射的 SDK 调用: {Method}", method);
                    break;
            }
        }

        return list;
    }

    public static string NormalizeKey(object? raw) => NormalizeKeyWithVk(raw).Key;

    public static (string Key, int? Vk) NormalizeKeyWithVk(object? raw)
    {
        if (raw is null) return (string.Empty, null);
        string? text;
        int? explicitVk = null;
        if (raw is string s)
        {
            text = s;
        }
        else if (raw is JsonObject jObj)
        {
            text = jObj["code"]?.GetValue<string>() ?? jObj["key"]?.GetValue<string>();
            if (TryToInt(jObj["keyCode"], out var kc) && kc > 0) explicitVk = kc;
        }
        else if (raw is IDictionary<string, object?> dict)
        {
            text = (dict.TryGetValue("code", out var c) ? c?.ToString() : null)
                   ?? (dict.TryGetValue("key", out var k) ? k?.ToString() : null);
            if (dict.TryGetValue("keyCode", out var kcObj) && TryToInt(kcObj, out var kc) && kc > 0) explicitVk = kc;
        }
        else
        {
            text = raw.ToString();
        }

        var trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return (string.Empty, explicitVk);

        if (KeyMap.TryGetValue(trimmed, out var mapped))
        {
            return (mapped.Key, explicitVk ?? mapped.Vk);
        }

        // DOM KeyA..KeyZ -> "a".."z" (VK 65..90)
        if (trimmed.Length == 4 && trimmed.StartsWith("Key", StringComparison.OrdinalIgnoreCase)
            && char.IsAsciiLetter(trimmed[3]))
        {
            var upper = char.ToUpperInvariant(trimmed[3]);
            return (char.ToLowerInvariant(upper).ToString(), explicitVk ?? upper);
        }

        // DOM Digit0..Digit9 -> "0".."9" (VK 48..57)
        if (trimmed.Length == 6 && trimmed.StartsWith("Digit", StringComparison.OrdinalIgnoreCase)
            && char.IsAsciiDigit(trimmed[5]))
        {
            var d = trimmed[5];
            return (d.ToString(), explicitVk ?? d);
        }

        // DOM Numpad0..Numpad9 -> "numpad0".."numpad9" (VK 96..105)
        if (trimmed.Length == 7 && trimmed.StartsWith("Numpad", StringComparison.OrdinalIgnoreCase)
            && char.IsAsciiDigit(trimmed[6]))
        {
            var digit = trimmed[6] - '0';
            return ($"numpad{digit}", explicitVk ?? (96 + digit));
        }

        // F1..F12 -> "f1".."f12" (VK 112..123)
        if (trimmed.Length is 2 or 3 && (trimmed[0] == 'F' || trimmed[0] == 'f')
            && int.TryParse(trimmed[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var fn)
            && fn is >= 1 and <= 12)
        {
            return ($"f{fn}", explicitVk ?? (111 + fn));
        }

        // Single ASCII letter or digit
        if (trimmed.Length == 1)
        {
            var ch = trimmed[0];
            if (char.IsAsciiLetter(ch))
            {
                var upper = char.ToUpperInvariant(ch);
                return (char.ToLowerInvariant(upper).ToString(), explicitVk ?? upper);
            }
            if (char.IsAsciiDigit(ch))
            {
                return (ch.ToString(), explicitVk ?? ch);
            }
        }

        return (trimmed.ToLowerInvariant(), explicitVk);
    }

    private static JsonObject BuildKeyCommand(string op, string key, int? vk)
    {
        var cmd = new JsonObject
        {
            ["op"] = op,
            ["key"] = key
        };
        if (vk is > 0)
        {
            cmd["vk"] = vk.Value;
        }
        return cmd;
    }

    private static string NormalizeButton(string? raw)
    {
        return (raw ?? "left").Trim().ToLowerInvariant() switch
        {
            "right" => "right",
            "middle" => "middle",
            _ => "left"
        };
    }

    private JsonObject BuildMouseButtonCommandLocked(string op, string button)
    {
        if (op == "mouse_down") _pressedButtons.Add(button);
        else if (op == "mouse_up") _pressedButtons.Remove(button);

        var (px, py) = ToPixel(_absX, _absY);
        return new JsonObject
        {
            ["op"] = op,
            ["button"] = button,
            ["x"] = px,
            ["y"] = py
        };
    }

    private void ApplyOptionalPointLocked(object[] args, int startIndex)
    {
        if (args.Length <= startIndex) return;
        if (TryExtractPoint(args[startIndex], out var ox, out var oy))
        {
            UpdateAbsLocked(ox, oy);
            return;
        }
        if (args.Length >= startIndex + 2
            && TryToDouble(args[startIndex], out var x)
            && TryToDouble(args[startIndex + 1], out var y))
        {
            UpdateAbsLocked(x, y);
        }
    }

    private void UpdateAbsLocked(double x, double y)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y)) return;
        _absX = x > 1.0 ? Math.Clamp(x / _width, 0d, 1d) : Math.Clamp(x, 0d, 1d);
        _absY = y > 1.0 ? Math.Clamp(y / _height, 0d, 1d) : Math.Clamp(y, 0d, 1d);
    }

    private (int X, int Y) ToPixel(double nx, double ny)
    {
        var px = Math.Clamp((int)Math.Round(nx * _width), 0, Math.Max(0, _width - 1));
        var py = Math.Clamp((int)Math.Round(ny * _height), 0, Math.Max(0, _height - 1));
        return (px, py);
    }

    private static bool TryExtractPoint(object? raw, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (raw is JsonObject jObj
            && jObj["x"] is JsonValue jx && jx.TryGetValue<double>(out var dx)
            && jObj["y"] is JsonValue jy && jy.TryGetValue<double>(out var dy))
        {
            x = dx;
            y = dy;
            return true;
        }
        if (raw is IDictionary<string, object?> dict
            && dict.TryGetValue("x", out var ox) && TryToDouble(ox, out var ddx)
            && dict.TryGetValue("y", out var oy) && TryToDouble(oy, out var ddy))
        {
            x = ddx;
            y = ddy;
            return true;
        }
        return false;
    }

    private static bool TryToDouble(object? raw, out double value)
    {
        value = 0;
        if (raw is null) return false;
        switch (raw)
        {
            case double d:
                value = d;
                return !double.IsNaN(d) && !double.IsInfinity(d);
            case float f:
                value = f;
                return !float.IsNaN(f) && !float.IsInfinity(f);
            case int i:
                value = i;
                return true;
            case long l:
                value = l;
                return true;
            case decimal m:
                value = (double)m;
                return true;
            case JsonValue jv when jv.TryGetValue<double>(out var jd):
                value = jd;
                return !double.IsNaN(jd) && !double.IsInfinity(jd);
            case string s:
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            default:
                return double.TryParse(raw.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
    }

    private static bool TryToInt(object? raw, out int value)
    {
        value = 0;
        if (raw is null) return false;
        switch (raw)
        {
            case int i:
                value = i;
                return true;
            case long l:
                value = unchecked((int)l);
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                value = (int)Math.Round(d);
                return true;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                value = (int)Math.Round(f);
                return true;
            case JsonValue jv when jv.TryGetValue<int>(out var ji):
                value = ji;
                return true;
            default:
                return TryToDouble(raw, out var dd) && (value = (int)Math.Round(dd)) == value;
        }
    }

    private async Task PumpLoopAsync()
    {
        if (_queue is null || _cts is null || _sender is null) return;
        try
        {
            await foreach (var cmd in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    await _sender(cmd, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var now = Environment.TickCount64;
                    var last = Interlocked.Read(ref _lastWarnTicks);
                    if (last == long.MinValue || now - last >= WarnIntervalMs)
                    {
                        Interlocked.Exchange(ref _lastWarnTicks, now);
                        _logger?.LogWarning("云原神原生协议输入投递失败: {Op} -> {Error}",
                            cmd["op"]?.ToString() ?? "?", ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue?.Writer.TryComplete();
        try { _cts?.Cancel(); } catch { }
        try { _pumpTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts?.Dispose();
    }
}
