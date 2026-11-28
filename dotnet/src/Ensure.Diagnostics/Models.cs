namespace Ensure.Diagnostics;

public sealed record SpanRecord
{
    public required string TraceId { get; init; }
    public required string SpanId { get; init; }
    public string? ParentSpanId { get; init; }
    public required string Name { get; init; }

    /// <summary>http-server, http-client, db, internal, or the ActivitySource name.</summary>
    public required string Kind { get; init; }

    public string? Source { get; init; }
    public DateTimeOffset Start { get; init; }
    public double DurationMs { get; init; }
    public string Status { get; init; } = "unset";
    public string? StatusDescription { get; init; }
    public IReadOnlyDictionary<string, string?> Tags { get; init; } = new Dictionary<string, string?>();
}

public sealed record LogRecord
{
    public required long Id { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public required string Level { get; init; }
    public required string Category { get; init; }
    public int EventId { get; init; }
    public required string Message { get; init; }
    public string? TraceId { get; init; }
    public string? SpanId { get; init; }
    public string? Exception { get; init; }
}

public sealed record DiagnosticHint(string Severity, string Code, string Message, string? SpanId = null);

public sealed record TraceSummary(
    string TraceId,
    string Name,
    DateTimeOffset Start,
    double DurationMs,
    int SpanCount,
    int DbCount,
    int ErrorCount,
    int? StatusCode,
    string? Persona);

public sealed record TraceDetail(TraceSummary Summary, IReadOnlyList<SpanRecord> Spans, IReadOnlyList<LogRecord> Logs, IReadOnlyList<DiagnosticHint> Hints);

public sealed record StreamEvent(string Type, object Data);
