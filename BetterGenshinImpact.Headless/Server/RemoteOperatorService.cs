using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Headless.CdpCloud;

namespace BetterGenshinImpact.Headless.Server;

/// <summary>
/// 远程 CDP / ysInputInject 操控接口（对齐 OK-WW / M7A / SRAServer 的 /api/operator/*）。
/// </summary>
public sealed class RemoteOperatorService
{
    private readonly CdpBrowserSession _session;

    private static readonly Dictionary<string, string> MethodDocs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["click"] = "点击游戏画面归一化坐标或 1080P 像素坐标: {x, y, button?}",
        ["key_press"] = "通过 ysInputInject 按下并释放按键: {code, hold_ms?}",
        ["key_down"] = "按下按键: {code}",
        ["key_up"] = "抬起按键: {code}",
        ["mouse_move"] = "相对视角移动: {dx, dy}",
        ["scroll"] = "滚轮滚动: {delta}",
        ["release_all"] = "释放全部按键与鼠标键: {}",
        ["send_ime"] = "发送云端 IME 文本: {text}",
        ["send_clipboard"] = "发送云端剪贴板文本: {text}",
        ["sdk_call"] = "直接调用 window.__ysInputInject[sdk_method](...args): {sdk_method, args?}",
        ["page_click"] = "通过 CDP 原生点击网页 DOM 像素坐标（用于登录/弹窗）: {x, y}",
        ["page_drag"] = "通过 CDP 原生拖拽网页 DOM（用于人机滑块）: {x, y, end_x, end_y}",
        ["page_text"] = "通过 CDP 向当前焦点输入框键入文本: {text}",
        ["sdk_status"] = "读取 window.__ysInputInject.status()"
    };

    public RemoteOperatorService(CdpBrowserSession session)
    {
        _session = session;
    }

    public IReadOnlyDictionary<string, string> ListMethods() => MethodDocs;

    public string? GetHelp(string method) => MethodDocs.TryGetValue(method, out var doc) ? doc : null;

    public async Task<object?> CallAsync(string method, JsonObject? args, CancellationToken ct = default)
    {
        args ??= new JsonObject();
        var lower = (method ?? string.Empty).Trim().ToLowerInvariant();
        if (!_session.IsConnected || _session.Client is null)
        {
            throw new InvalidOperationException("云原神浏览器尚未连接");
        }

        switch (lower)
        {
            case "sdk_status":
                return await _session.RefreshSdkStatusAsync(ct).ConfigureAwait(false);

            case "click":
            {
                var x = args["x"]?.GetValue<double>() ?? 960;
                var y = args["y"]?.GetValue<double>() ?? 540;
                var nx = x > 1.0 ? Math.Clamp(x / CdpBrowserSession.TargetWidth, 0, 1) : Math.Clamp(x, 0, 1);
                var ny = y > 1.0 ? Math.Clamp(y / CdpBrowserSession.TargetHeight, 0, 1) : Math.Clamp(y, 0, 1);
                var button = args["button"]?.GetValue<string>() ?? "left";
                var bridge = _session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪");
                bridge.Invoke("setAbsPosition", nx, ny);
                bridge.Invoke("click", button);
                return new { clicked = true, nx, ny, button };
            }

            case "key_press":
            {
                var code = args["code"]?.GetValue<string>() ?? args["key"]?.GetValue<string>()
                    ?? throw new ArgumentException("缺少 code 参数");
                var holdMs = args["hold_ms"]?.GetValue<int>();
                var bridge = _session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪");
                if (holdMs.HasValue) bridge.Invoke("tapKey", code, holdMs.Value);
                else bridge.Invoke("tapKey", code);
                return new { ok = true, code };
            }

            case "key_down":
            {
                var code = args["code"]?.GetValue<string>() ?? throw new ArgumentException("缺少 code 参数");
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("keyDown", code);
                return new { ok = true, code };
            }

            case "key_up":
            {
                var code = args["code"]?.GetValue<string>() ?? throw new ArgumentException("缺少 code 参数");
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("keyUp", code);
                return new { ok = true, code };
            }

            case "mouse_move":
            {
                var dx = args["dx"]?.GetValue<double>() ?? 0;
                var dy = args["dy"]?.GetValue<double>() ?? 0;
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("mouseMove", dx, dy);
                return new { ok = true, dx, dy };
            }

            case "scroll":
            {
                var delta = args["delta"]?.GetValue<int>() ?? 0;
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("scroll", delta);
                return new { ok = true, delta };
            }

            case "release_all":
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("releaseAll");
                return new { ok = true };

            case "send_ime":
            {
                var text = args["text"]?.GetValue<string>() ?? string.Empty;
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("sendIme", text);
                return new { ok = true };
            }

            case "send_clipboard":
            {
                var text = args["text"]?.GetValue<string>() ?? string.Empty;
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke("sendClipboard", text);
                return new { ok = true };
            }

            case "sdk_call":
            {
                var sdkMethod = args["sdk_method"]?.GetValue<string>() ?? throw new ArgumentException("缺少 sdk_method");
                var sdkArgs = new List<object>();
                if (args["args"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item is JsonValue v)
                        {
                            if (v.TryGetValue<double>(out var d)) sdkArgs.Add(d);
                            else if (v.TryGetValue<bool>(out var b)) sdkArgs.Add(b);
                            else if (v.TryGetValue<string>(out var s)) sdkArgs.Add(s);
                        }
                    }
                }
                (_session.InputBridge ?? throw new InvalidOperationException("SDK 输入桥未就绪")).Invoke(sdkMethod, sdkArgs.ToArray());
                return new { ok = true, sdk_method = sdkMethod };
            }

            case "page_click":
            {
                var x = args["x"]?.GetValue<double>() ?? 0;
                var y = args["y"]?.GetValue<double>() ?? 0;
                await CloudGenshinLoginService.ClickPageAsync(_session.Client, x, y, ct).ConfigureAwait(false);
                return new { ok = true, x, y };
            }

            case "page_drag":
            {
                var x = args["x"]?.GetValue<double>() ?? 0;
                var y = args["y"]?.GetValue<double>() ?? 0;
                var ex = args["end_x"]?.GetValue<double>() ?? x;
                var ey = args["end_y"]?.GetValue<double>() ?? y;
                await CloudGenshinLoginService.DragPageAsync(_session.Client, x, y, ex, ey, ct).ConfigureAwait(false);
                return new { ok = true, x, y, end_x = ex, end_y = ey };
            }

            case "page_text":
            {
                var text = args["text"]?.GetValue<string>() ?? string.Empty;
                await _session.Client.SendAsync("Input.insertText", new { text }, ct).ConfigureAwait(false);
                return new { ok = true };
            }

            default:
                throw new ArgumentException($"未知的 operator 方法: {method}");
        }
    }
}
