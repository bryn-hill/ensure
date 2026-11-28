using System.Text.RegularExpressions;

namespace Ensure.Diagnostics;

/// <summary>Turns a trace into short, actionable hints (N+1 queries, slow requests, errors).</summary>
public static partial class HintAnalyzer
{
    public static IReadOnlyList<DiagnosticHint> Analyse(IReadOnlyList<SpanRecord> spans, IReadOnlyList<LogRecord> logs, DiagnosticsOptions options)
    {
        var hints = new List<DiagnosticHint>();

        var repeated = spans
            .Where(s => s.Kind == "db")
            .GroupBy(s => Normalise(s.Tags.TryGetValue("db.statement", out var sql) ? sql ?? s.Name : s.Name))
            .Where(g => g.Count() >= options.NPlusOneThreshold)
            .OrderByDescending(g => g.Count());
        foreach (var group in repeated)
        {
            var total = Math.Round(group.Sum(s => s.DurationMs), 1);
            hints.Add(new DiagnosticHint(
                "warning",
                "n-plus-one",
                $"Possible N+1: the same query ran {group.Count()} times ({total} ms in total). Consider Include() or one batched query.",
                group.First().SpanId));
        }

        foreach (var server in spans.Where(s => s.Kind == "http-server" && s.DurationMs >= options.SlowRequestMs))
        {
            hints.Add(new DiagnosticHint("info", "slow-request", $"{server.Name} took {Math.Round(server.DurationMs)} ms (budget {options.SlowRequestMs} ms).", server.SpanId));
        }

        foreach (var failed in spans.Where(s => s.Status == "error"))
        {
            hints.Add(new DiagnosticHint("error", "span-error", $"{failed.Name} failed{(failed.StatusDescription is { Length: > 0 } d ? ": " + d : ".")}", failed.SpanId));
        }

        foreach (var log in logs.Where(l => l.Exception is not null).Take(5))
        {
            var firstLine = log.Exception!.Split('\n', 2)[0].Trim();
            hints.Add(new DiagnosticHint("error", "exception", firstLine, log.SpanId));
        }

        return hints;
    }

    internal static string Normalise(string sql)
    {
        var s = NumberRegex().Replace(sql, "?");
        s = StringRegex().Replace(s, "?");
        s = ParamRegex().Replace(s, "?");
        return WhitespaceRegex().Replace(s, " ").Trim();
    }

    [GeneratedRegex(@"\b\d+(\.\d+)?\b")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"'(?:[^']|'')*'")]
    private static partial Regex StringRegex();

    [GeneratedRegex(@"@\w+")]
    private static partial Regex ParamRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
