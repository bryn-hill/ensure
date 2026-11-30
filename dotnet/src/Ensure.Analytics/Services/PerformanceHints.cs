namespace Ensure.Analytics.Services;

/// <summary>A network call as stored and shown in the rebuilt network tab. Times are ms from the load start.</summary>
public sealed record StoredRequest(
    string Url, string Method, int? Status, string Type, double Start, double Duration,
    double? Blocked, double? Dns, double? Connect, double? Tls, double? Wait, double? Receive,
    long? TransferSize, long? EncodedSize, long? DecodedSize, bool Cached, string? Protocol,
    string? TraceId, string? SpanId, double? ServerMs, bool Failed)
{
    public bool IsApi => Type is "fetch" or "xmlhttprequest";
    public double End => Start + Duration;
}

/// <summary>Server side of a call, matched by trace and span id.</summary>
public sealed record ServerTiming(string Route, int Status, double DurationMs, int DbCount, double DbMs, double SlowestDbMs, int RepeatedDbMax, int HttpOutCount, double HttpOutMs);

/// <param name="Request">Index into the load's requests, when the hint is about one call.</param>
public sealed record PerformanceHint(string Severity, string Code, string Message, int? Request = null, int[]? Related = null);

public sealed class PerformanceBudgets
{
    /// <summary>Whole page load (ready and network quiet) above this is flagged.</summary>
    public int SlowPageMs { get; set; } = 3000;
    public int SlowRequestMs { get; set; } = 1000;
    public int SlowServerMs { get; set; } = 500;
    /// <summary>The same SQL this many times in one request is an N+1.</summary>
    public int NPlusOneThreshold { get; set; } = 5;
    /// <summary>The same API call this many times in one page load.</summary>
    public int RepeatedCallThreshold { get; set; } = 3;
    /// <summary>API calls that each wait for the previous one; this many in a row is a waterfall.</summary>
    public int WaterfallLength { get; set; } = 3;
    public long LargeResponseBytes { get; set; } = 1_000_000;
    public int ManyRequests { get; set; } = 100;
}

/// <summary>Turns a page load into short, actionable hints, in the same spirit as the diagnostics panel's.</summary>
public static class PerformanceHints
{
    public static List<PerformanceHint> Analyse(
        int durationMs, int? lcpMs, IReadOnlyList<StoredRequest> requests, IReadOnlyDictionary<int, ServerTiming> server, PerformanceBudgets b)
    {
        var hints = new List<PerformanceHint>();
        string Name(StoredRequest r) => $"{r.Method} {Path(r.Url)}";

        if (durationMs >= b.SlowPageMs)
            hints.Add(new("warning", "slow-page", $"The page took {Seconds(durationMs)} to load and settle (budget {Seconds(b.SlowPageMs)})."));
        if (lcpMs >= 2500)
            hints.Add(new("warning", "slow-lcp", $"Largest contentful paint at {Seconds(lcpMs.Value)}: the main content appeared late (good is under 2.5 s)."));

        for (var i = 0; i < requests.Count; i++)
        {
            var r = requests[i];
            if (r.Failed || r.Status is >= 400)
                hints.Add(new("error", "failed-request", $"{Name(r)} failed{(r.Status is > 0 ? $" with {r.Status}" : "")}.", i));
            else if (r.Duration >= b.SlowRequestMs)
                hints.Add(new("warning", "slow-request", $"{Name(r)} took {Seconds(r.Duration)}.", i));

            if (server.TryGetValue(i, out var s))
            {
                if (s.RepeatedDbMax >= b.NPlusOneThreshold)
                    hints.Add(new("warning", "n-plus-one", $"Possible N+1 behind {Name(r)}: the same query ran {s.RepeatedDbMax} times on the server ({s.DbCount} queries, {Math.Round(s.DbMs)} ms in the database). Consider Include() or one batched query.", i));
                else if (s.DurationMs >= b.SlowServerMs)
                    hints.Add(new("info", "slow-server", $"{Name(r)} spent {Math.Round(s.DurationMs)} ms on the server" +
                        (s.DbMs >= s.DurationMs * 0.5 ? $", {Math.Round(s.DbMs)} ms of it in {s.DbCount} database queries." :
                         s.HttpOutMs >= s.DurationMs * 0.5 ? $", {Math.Round(s.HttpOutMs)} ms of it waiting on {s.HttpOutCount} outbound calls." : "."), i));
            }
            else if (r.ServerMs >= b.SlowServerMs)
            {
                hints.Add(new("info", "slow-server", $"{Name(r)} spent {Math.Round(r.ServerMs.Value)} ms on the server.", i));
            }

            var size = Math.Max(r.DecodedSize ?? 0, r.TransferSize ?? 0);
            if (size >= b.LargeResponseBytes)
                hints.Add(new("info", "large-response", $"{Name(r)} is {Bytes(size)}.", i));
            else if (!r.Cached && r.DecodedSize > 100_000 && r.EncodedSize is > 0 && r.EncodedSize >= r.DecodedSize * 0.95 && IsCompressible(r))
                hints.Add(new("info", "not-compressed", $"{Name(r)} ({Bytes(r.DecodedSize!.Value)}) is not compressed. Turn on gzip or Brotli.", i));
        }

        foreach (var group in requests.Select((r, i) => (r, i)).Where(x => x.r.IsApi)
                     .GroupBy(x => (x.r.Method, x.r.Url)).Where(g => g.Count() >= b.RepeatedCallThreshold))
        {
            hints.Add(new("warning", "repeated-call",
                $"{group.Key.Method} {Path(group.Key.Url)} was called {group.Count()} times for one page. Cache it or load it once.",
                group.First().i, group.Select(x => x.i).ToArray()));
        }

        var chain = LongestWaterfall(requests);
        if (chain.Count >= b.WaterfallLength)
        {
            var span = requests[chain[^1]].End - requests[chain[0]].Start;
            hints.Add(new("warning", "waterfall",
                $"{chain.Count} API calls ran one after another ({Seconds(span)}): each waited for the previous one. Start the independent ones together, or return them in one call.",
                chain[0], chain.ToArray()));
        }

        if (requests.Count >= b.ManyRequests)
            hints.Add(new("info", "many-requests", $"{requests.Count} requests for one page."));

        return hints;
    }

    /// <summary>
    /// Longest run of API calls, in start order, where each starts only after the previous one finished. Two calls
    /// in flight together break the run, so parallel loading is never flagged.
    /// </summary>
    internal static List<int> LongestWaterfall(IReadOnlyList<StoredRequest> requests)
    {
        var api = requests.Select((r, i) => (r, i)).Where(x => x.r.IsApi).OrderBy(x => x.r.Start).ToList();
        var best = new List<int>();
        var current = new List<int>();
        foreach (var (r, i) in api)
        {
            if (current.Count > 0)
            {
                var prev = requests[current[^1]];
                // Allow 1 ms of timer jitter, and up to 150 ms of the app's own code between the calls.
                var sequential = r.Start >= prev.End - 1 && r.Start - prev.End <= 150;
                if (!sequential)
                {
                    if (current.Count > best.Count) best = current;
                    current = [];
                }
            }
            current.Add(i);
        }
        return current.Count > best.Count ? current : best;
    }

    private static bool IsCompressible(StoredRequest r) =>
        r.Type is "script" or "css" or "fetch" or "xmlhttprequest" or "document" || r.Url.EndsWith(".js") || r.Url.EndsWith(".css") || r.Url.EndsWith(".svg");

    internal static string Path(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u)) return u.AbsolutePath;
        return url;
    }

    private static string Seconds(double ms) => ms >= 1000 ? $"{ms / 1000:0.0} s" : $"{Math.Round(ms)} ms";

    private static string Bytes(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.0} MB" : $"{n / 1000.0:0} kB";
}
