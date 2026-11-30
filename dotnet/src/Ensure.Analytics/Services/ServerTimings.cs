using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Ensure.Analytics.Storage;
using Ensure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ensure.Analytics.Services;

/// <summary>What one API request did on the server. Filled in by diagnostic events on the request's async flow.</summary>
internal sealed class RequestStats(object owner)
{
    /// <summary>The recorder that started this request; with several hosts in one process (tests) only it counts.</summary>
    public object Owner { get; } = owner;

    private readonly Dictionary<string, int> _statements = new();
    public int DbCount;
    public double DbMs;
    public double SlowestDbMs;
    public int HttpOutCount;
    public double HttpOutMs;

    public void AddDb(string? sql, double ms)
    {
        lock (this)
        {
            DbCount++;
            DbMs += ms;
            SlowestDbMs = Math.Max(SlowestDbMs, ms);
            if (sql is null) return;
            var key = ServerTimingRecorder.NormaliseSql(sql);
            _statements[key] = _statements.GetValueOrDefault(key) + 1;
        }
    }

    public void AddHttp(double ms)
    {
        lock (this)
        {
            HttpOutCount++;
            HttpOutMs += ms;
        }
    }

    public int RepeatedMax
    {
        get { lock (this) return _statements.Count == 0 ? 0 : _statements.Values.Max(); }
    }
}

/// <summary>
/// Listens to EF Core and HttpClient diagnostic events and attributes them to the API request that caused them,
/// then writes one row per request in the background. Only SQL shapes are compared in memory; no SQL is stored.
/// </summary>
internal sealed partial class ServerTimingRecorder(IServiceProvider services, ILogger<ServerTimingRecorder> logger)
    : BackgroundService, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    internal static readonly AsyncLocal<RequestStats?> Current = new();
    private readonly Channel<AnalyticsServerRequest> _queue =
        Channel.CreateBounded<AnalyticsServerRequest>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly List<IDisposable> _subscriptions = [];
    private IDisposable? _all;

    public void Enqueue(AnalyticsServerRequest row) => _queue.Writer.TryWrite(row);

    public override Task StartAsync(CancellationToken ct)
    {
        _all = DiagnosticListener.AllListeners.Subscribe(this);
        return base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var batch = new List<AnalyticsServerRequest>();
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct))
            {
                while (batch.Count < 200 && _queue.Reader.TryRead(out var row)) batch.Add(row);
                try
                {
                    await using var scope = services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
                    db.ServerRequests.AddRange(batch);
                    await db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Ensure analytics could not store {Count} server timings", batch.Count);
                }
                batch.Clear();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override void Dispose()
    {
        _all?.Dispose();
        lock (_subscriptions)
        {
            foreach (var s in _subscriptions) s.Dispose();
            _subscriptions.Clear();
        }
        base.Dispose();
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        IDisposable? sub = listener.Name switch
        {
            "Microsoft.EntityFrameworkCore" => listener.Subscribe(this, n => n.EndsWith("Database.Command.CommandExecuted", StringComparison.Ordinal) || n.EndsWith("Database.Command.CommandError", StringComparison.Ordinal)),
            "HttpHandlerDiagnosticListener" => listener.Subscribe(this, n => n.StartsWith("System.Net.Http.HttpRequestOut", StringComparison.Ordinal)),
            _ => null,
        };
        if (sub is not null) lock (_subscriptions) _subscriptions.Add(sub);
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> evt)
    {
        var stats = Current.Value;
        if (stats is null || evt.Value is null || !ReferenceEquals(stats.Owner, this)) return;
        try
        {
            if (evt.Key.EndsWith("CommandExecuted", StringComparison.Ordinal) || evt.Key.EndsWith("CommandError", StringComparison.Ordinal))
            {
                var duration = Property(evt.Value, "Duration") is TimeSpan d ? d.TotalMilliseconds : 0;
                var sql = (Property(evt.Value, "Command") as System.Data.Common.DbCommand)?.CommandText;
                stats.AddDb(sql, duration);
            }
            else if (evt.Key == "System.Net.Http.HttpRequestOut.Stop" && Activity.Current is { } a)
            {
                stats.AddHttp((DateTime.UtcNow - a.StartTimeUtc).TotalMilliseconds);
            }
        }
        catch
        {
            // Diagnostics must never break the app.
        }
    }

    private static object? Property(object source, string name) => source.GetType().GetProperty(name)?.GetValue(source);

    internal static string NormaliseSql(string sql)
    {
        var s = NumberRegex().Replace(sql, "?");
        s = StringRegex().Replace(s, "?");
        s = ParamRegex().Replace(s, "?");
        return WhitespaceRegex().Replace(s, " ").Trim();
    }

    [GeneratedRegex(@"\b\d+(\.\d+)?\b")] private static partial Regex NumberRegex();
    [GeneratedRegex(@"'(?:[^']|'')*'")] private static partial Regex StringRegex();
    [GeneratedRegex(@"[@:$]\w+")] private static partial Regex ParamRegex();
    [GeneratedRegex(@"\s+")] private static partial Regex WhitespaceRegex();

    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }
    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }
}

/// <summary>Times each API call the Ensure-enabled app makes (they carry x-ensure-session) and hands it to the recorder.</summary>
internal sealed class ServerTimingMiddleware(RequestDelegate next, ServerTimingRecorder recorder, AnalyticsOptions options, EnsureOptions ensure)
{
    public async Task InvokeAsync(HttpContext http)
    {
        if (!options.RecordServerTimings || http.Request.Path.StartsWithSegments(ensure.BasePath) ||
            !http.Request.Headers.ContainsKey(EnsureHeaders.Session) ||
            !TryParseTraceparent(http.Request.Headers["traceparent"].ToString(), out var traceId, out var parentSpanId))
        {
            await next(http);
            return;
        }

        var stats = new RequestStats(recorder);
        ServerTimingRecorder.Current.Value = stats;
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(http);
        }
        finally
        {
            ServerTimingRecorder.Current.Value = null;
            var now = DateTimeOffset.UtcNow;
            var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            recorder.Enqueue(new AnalyticsServerRequest
            {
                At = now,
                Day = int.Parse(now.UtcDateTime.ToString("yyyyMMdd")),
                TraceId = traceId,
                ParentSpanId = parentSpanId,
                Method = http.Request.Method.Length <= 10 ? http.Request.Method : "OTHER",
                // The route pattern (/api/orders/{id}) never holds values; without one, the path goes through the same scrubbing as routes.
                Route = route is not null ? "/" + route.TrimStart('/') : http.RequestServices.GetRequiredService<PrivacyScrubber>().NormalizeRoute(http.Request.Path),
                Status = http.Response.StatusCode,
                DurationMs = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
                DbCount = stats.DbCount,
                DbMs = Math.Round(stats.DbMs, 1),
                SlowestDbMs = Math.Round(stats.SlowestDbMs, 1),
                RepeatedDbMax = stats.RepeatedMax,
                HttpOutCount = stats.HttpOutCount,
                HttpOutMs = Math.Round(stats.HttpOutMs, 1),
            });
        }
    }

    internal static bool TryParseTraceparent(string header, out string traceId, out string spanId)
    {
        traceId = spanId = "";
        var parts = header.Split('-');
        if (parts.Length < 4 || parts[1].Length != 32 || parts[2].Length != 16) return false;
        if (!parts[1].All(Uri.IsHexDigit) || !parts[2].All(Uri.IsHexDigit)) return false;
        traceId = parts[1].ToLowerInvariant();
        spanId = parts[2].ToLowerInvariant();
        return true;
    }
}
