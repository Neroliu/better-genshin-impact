using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using Serilog.Core;
using Serilog.Events;

namespace BetterGenshinImpact.Headless.Runtime;

public sealed record HeadlessLogEntry(
    long Sequence,
    string Timestamp,
    string Level,
    string Source,
    string Message,
    string? Exception);

/// <summary>
/// 进程内实时日志缓冲与 SSE 分发中心（供 /api/backend/logs 与 /api/backend/logs/stream 使用）。
/// </summary>
public sealed class HeadlessLogHub : ILogEventSink
{
    private readonly int _capacity;
    private readonly object _ringLock = new();
    private readonly LinkedList<HeadlessLogEntry> _ring = new();
    private readonly ConcurrentDictionary<Guid, Channel<HeadlessLogEntry>> _subscribers = new();
    private long _seq;

    public HeadlessLogHub(int capacity = 2000)
    {
        _capacity = Math.Max(100, capacity);
    }

    public void Emit(LogEvent logEvent)
    {
        var source = logEvent.Properties.TryGetValue("SourceContext", out var sc)
            ? sc.ToString().Trim('"')
            : "BetterGI";
        var entry = new HeadlessLogEntry(
            Sequence: Interlocked.Increment(ref _seq),
            Timestamp: logEvent.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff"),
            Level: logEvent.Level.ToString().ToUpperInvariant(),
            Source: source,
            Message: logEvent.RenderMessage(),
            Exception: logEvent.Exception?.ToString());

        lock (_ringLock)
        {
            _ring.AddLast(entry);
            while (_ring.Count > _capacity)
            {
                _ring.RemoveFirst();
            }
        }

        foreach (var ch in _subscribers.Values)
        {
            ch.Writer.TryWrite(entry);
        }
    }

    public IReadOnlyList<HeadlessLogEntry> GetRecent(int limit = 200, string? minLevel = null)
    {
        var minRank = LevelRank(minLevel);
        lock (_ringLock)
        {
            IEnumerable<HeadlessLogEntry> q = _ring;
            if (minRank > 0)
            {
                q = q.Where(e => LevelRank(e.Level) >= minRank);
            }
            var list = q.ToList();
            if (limit > 0 && list.Count > limit)
            {
                return list.Skip(list.Count - limit).ToList();
            }
            return list;
        }
    }

    public (Guid Id, ChannelReader<HeadlessLogEntry> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var ch = Channel.CreateBounded<HeadlessLogEntry>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        _subscribers[id] = ch;
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    private static int LevelRank(string? level) => (level ?? string.Empty).ToUpperInvariant() switch
    {
        "VERBOSE" or "TRACE" => 1,
        "DEBUG" => 2,
        "INFORMATION" or "INFO" => 3,
        "WARNING" or "WARN" => 4,
        "ERROR" => 5,
        "FATAL" or "CRITICAL" => 6,
        _ => 0
    };
}
