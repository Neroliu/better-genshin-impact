using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 基于原生 <see cref="ClientWebSocket"/> 的轻量 Chrome DevTools Protocol (CDP) 客户端。
/// 无 Playwright / Selenium / chromedriver 依赖，直接对接本机或 CloudGameManager 共享 Chromium。
/// </summary>
public sealed class CdpClient : IAsyncDisposable
{
    private const int MaxRetainedBufferCapacity = 512 * 1024;
    private readonly ClientWebSocket _ws = new();
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Action<JsonObject>>> _eventHandlers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _loopCts = new();
    private Task? _receiveTask;
    private int _nextId;
    private volatile bool _disposed;

    public CdpClient(ILogger logger)
    {
        _logger = logger;
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        // CDP 仅连接本机回环调试端口，禁用 Proxy 避免受 HTTP_PROXY/ALL_PROXY/AppWebProxy 干扰
        _ws.Options.Proxy = null;
    }

    public bool IsConnected => !_disposed && _ws.State == WebSocketState.Open;

    public event Action<string>? Disconnected;

    public async Task ConnectAsync(Uri wsUri, CancellationToken ct = default)
    {
        await _ws.ConnectAsync(wsUri, ct).ConfigureAwait(false);
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_loopCts.Token), CancellationToken.None);
    }

    public IDisposable OnEvent(string method, Action<JsonObject> handler)
    {
        var token = Guid.NewGuid();
        var map = _eventHandlers.GetOrAdd(method, _ => new ConcurrentDictionary<Guid, Action<JsonObject>>());
        map[token] = handler;
        return new EventSubscription(this, method, token);
    }

    public void OffEvent(string method, Guid token)
    {
        if (_eventHandlers.TryGetValue(method, out var map))
        {
            map.TryRemove(token, out _);
        }
    }

    private sealed class EventSubscription : IDisposable
    {
        private CdpClient? _client;
        private readonly string _method;
        private readonly Guid _token;

        public EventSubscription(CdpClient client, string method, Guid token)
        {
            _client = client;
            _method = method;
            _token = token;
        }

        public void Dispose()
        {
            var client = Interlocked.Exchange(ref _client, null);
            client?.OffEvent(_method, _token);
        }
    }

    public async Task<JsonNode?> SendAsync(
        string method,
        object? parameters = null,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException($"CDP 未连接，无法发送 {method}");
        }

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var payload = new JsonObject
        {
            ["id"] = id,
            ["method"] = method
        };
        if (parameters is not null)
        {
            payload["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _loopCts.Token);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        try
        {
            await _sendLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            try
            {
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }

            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<JsonNode?> EvaluateJsonAsync(
        string expression,
        bool awaitPromise = false,
        CancellationToken ct = default,
        TimeSpan? timeout = null,
        int? contextId = null)
    {
        object evalParams = contextId.HasValue
            ? new
            {
                expression,
                contextId = contextId.Value,
                returnByValue = true,
                awaitPromise,
                userGesture = true
            }
            : new
            {
                expression,
                returnByValue = true,
                awaitPromise,
                userGesture = true
            };

        var res = await SendAsync("Runtime.evaluate", evalParams, ct, timeout).ConfigureAwait(false);

        if (res?["exceptionDetails"] is JsonObject exDetails)
        {
            var desc = exDetails["exception"]?["description"]?.GetValue<string>()
                       ?? exDetails["text"]?.GetValue<string>()
                       ?? "JS execution error";
            throw new InvalidOperationException(desc);
        }

        return res?["result"]?["value"];
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                if (ms.Capacity > MaxRetainedBufferCapacity)
                {
                    ms.Capacity = 0;
                }
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                {
                    continue;
                }

                JsonObject? msg;
                try
                {
                    ms.Position = 0;
                    msg = JsonNode.Parse(ms) as JsonObject;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "CDP JSON 解析失败");
                    continue;
                }

                if (msg is null) continue;

                if (msg["id"] is JsonValue idVal && idVal.TryGetValue<int>(out var id))
                {
                    if (_pending.TryRemove(id, out var tcs))
                    {
                        if (msg["error"] is JsonObject errObj)
                        {
                            var code = errObj["code"]?.GetValue<int>() ?? -1;
                            var errMsg = errObj["message"]?.GetValue<string>() ?? "CDP error";
                            tcs.TrySetException(new InvalidOperationException($"CDP({code}): {errMsg}"));
                        }
                        else
                        {
                            tcs.TrySetResult(msg["result"]);
                        }
                    }
                }
                else if (msg["method"]?.GetValue<string>() is { Length: > 0 } methodName)
                {
                    if (_eventHandlers.TryGetValue(methodName, out var handlers))
                    {
                        var evtParams = msg["params"] as JsonObject ?? new JsonObject();
                        foreach (var handler in handlers.Values)
                        {
                            try
                            {
                                handler(evtParams);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "CDP 事件处理器异常: {Method}", methodName);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CDP 接收循环中断");
        }
        finally
        {
            foreach (var kv in _pending)
            {
                kv.Value.TrySetException(new InvalidOperationException("CDP 连接已断开"));
            }
            _pending.Clear();
            Disconnected?.Invoke("closed");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _loopCts.Cancel(); } catch { }
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "detach", closeCts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch { }

        if (_receiveTask is not null)
        {
            try { await _receiveTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        _eventHandlers.Clear();
        _ws.Dispose();
        _sendLock.Dispose();
        _loopCts.Dispose();
    }
}
