using System.Collections.Concurrent;
using System.Threading.Channels;
using Ensure.Core;

namespace Ensure.Diagnostics;

/// <summary>In-memory store of recent spans and logs, grouped by W3C trace ID, with live subscribers.</summary>
public sealed class DiagnosticsStore
{
    private readonly DiagnosticsOptions _options;
    private readonly ConcurrentDictionary<string, TraceBucket> _traces = new();
    private readonly ConcurrentQueue<string> _order = new();
    private readonly RingBuffer<LogRecord> _logs;
    private readonly ConcurrentDictionary<Guid, Channel<StreamEvent>> _subscribers = new();
    private long _logId;

    public DiagnosticsStore(DiagnosticsOptions options)
    {
        _options = options;
        _logs = new RingBuffer<LogRecord>(options.MaxLogs);
    }

    public long NextLogId() => Interlocked.Increment(ref _logId);

    public void AddSpan(SpanRecord span)
    {
        var bucket = _traces.GetOrAdd(span.TraceId, id =>
        {
            _order.Enqueue(id);
            Trim();
            return new TraceBucket(_options.MaxSpansPerTrace);
        });
        bucket.Spans.Add(span);
        Publish(new StreamEvent("span", span));
    }

    public void AddLog(LogRecord log)
    {
        _logs.Add(log);
        if (log.TraceId is not null)
        {
            _traces.GetOrAdd(log.TraceId, id =>
            {
                _order.Enqueue(id);
                Trim();
                return new TraceBucket(_options.MaxSpansPerTrace);
            }).LogIds.Add(log.Id);
        }
        Publish(new StreamEvent("log", log));
    }

    public void SetPersona(string traceId, string persona)
    {
        if (_traces.TryGetValue(traceId, out var bucket)) bucket.Persona = persona;
        else _traces.GetOrAdd(traceId, id =>
        {
            _order.Enqueue(id);
            Trim();
            return new TraceBucket(_options.MaxSpansPerTrace) { Persona = persona };
        });
    }

    public IReadOnlyList<TraceSummary> RecentTraces(int take)
    {
        return _traces
            .Select(kv => Summarise(kv.Key, kv.Value))
            .Where(s => s is not null)
            .Select(s => s!)
            .OrderByDescending(s => s.Start)
            .Take(take)
            .ToList();
    }

    public TraceDetail? GetTrace(string traceId)
    {
        if (!_traces.TryGetValue(traceId, out var bucket)) return null;
        var summary = Summarise(traceId, bucket) ?? new TraceSummary(traceId, "(logs only)", DateTimeOffset.UtcNow, 0, 0, 0, 0, null, bucket.Persona);
        var spans = bucket.Spans.Snapshot().OrderBy(s => s.Start).ToList();
        var ids = bucket.LogIds.Snapshot().ToHashSet();
        var logs = _logs.Snapshot().Where(l => ids.Contains(l.Id)).ToList();
        return new TraceDetail(summary, spans, logs, HintAnalyzer.Analyse(spans, logs, _options));
    }

    public IReadOnlyList<LogRecord> Logs(string? traceId, string? minLevel, string? category, int take, long? afterId = null)
    {
        IEnumerable<LogRecord> query = _logs.Snapshot();
        if (afterId is not null) query = query.Where(l => l.Id > afterId);
        if (!string.IsNullOrEmpty(traceId)) query = query.Where(l => l.TraceId == traceId);
        if (!string.IsNullOrEmpty(category)) query = query.Where(l => l.Category.Contains(category, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(minLevel) && Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(minLevel, true, out var level))
        {
            query = query.Where(l => Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(l.Level, true, out var lv) && lv >= level);
        }
        return query.TakeLast(take).ToList();
    }

    public void Clear()
    {
        _traces.Clear();
        while (_order.TryDequeue(out _)) { }
        _logs.Clear();
    }

    public (Guid Id, ChannelReader<StreamEvent> Reader) Subscribe()
    {
        var channel = Channel.CreateBounded<StreamEvent>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        var id = Guid.NewGuid();
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }

    public int SubscriberCount => _subscribers.Count;

    private void Publish(StreamEvent evt)
    {
        foreach (var channel in _subscribers.Values) channel.Writer.TryWrite(evt);
    }

    private void Trim()
    {
        while (_order.Count > _options.MaxTraces && _order.TryDequeue(out var oldest))
        {
            _traces.TryRemove(oldest, out _);
        }
    }

    private static TraceSummary? Summarise(string traceId, TraceBucket bucket)
    {
        var spans = bucket.Spans.Snapshot();
        if (spans.Length == 0) return null;
        var root = spans.FirstOrDefault(s => s.Kind == "http-server" && (s.ParentSpanId is null || spans.All(p => p.SpanId != s.ParentSpanId)))
                   ?? spans.OrderBy(s => s.Start).First();
        var start = spans.Min(s => s.Start);
        var end = spans.Max(s => s.Start.AddMilliseconds(s.DurationMs));
        int? status = root.Tags.TryGetValue("http.response.status_code", out var code) && int.TryParse(code, out var c) ? c : null;
        return new TraceSummary(
            traceId,
            root.Name,
            start,
            Math.Round((end - start).TotalMilliseconds, 2),
            spans.Length,
            spans.Count(s => s.Kind == "db"),
            spans.Count(s => s.Status == "error"),
            status,
            bucket.Persona);
    }

    private sealed class TraceBucket(int capacity)
    {
        public RingBuffer<SpanRecord> Spans { get; } = new(capacity);
        public RingBuffer<long> LogIds { get; } = new(capacity * 4);
        public string? Persona { get; set; }
    }
}
