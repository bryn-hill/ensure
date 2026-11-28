using System.Diagnostics;
using Ensure.Core;
using Microsoft.Extensions.Logging;

namespace Ensure.Diagnostics;

/// <summary>Copies ILogger output into the diagnostics store, tagged with the current trace, and turns EF Core command logs into db spans.</summary>
[ProviderAlias("EnsureDiagnostics")]
public sealed class EnsureLoggerProvider(DiagnosticsStore store, IEnsureRedactor redactor) : ILoggerProvider
{
    internal const string EfCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";
    internal const int EfCommandExecuted = 20101;
    internal const int EfCommandError = 20102;

    public ILogger CreateLogger(string categoryName) => new EnsureLogger(categoryName, store, redactor);

    public void Dispose() { }

    private sealed class EnsureLogger(string category, DiagnosticsStore store, IEnsureRedactor redactor) : ILogger
    {
        // The panel's own chatter would otherwise show up in the panel.
        private readonly bool _ignored = category == typeof(PersonaSwitcher).FullName;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => !_ignored && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var activity = Activity.Current;
            if (activity?.GetTagItem(ActivityCollector.InternalTag) is not null) return;

            var traceId = activity?.TraceId.ToHexString();
            var spanId = activity?.SpanId.ToHexString();
            var message = redactor.RedactText(formatter(state, exception));

            store.AddLog(new LogRecord
            {
                Id = store.NextLogId(),
                Timestamp = DateTimeOffset.UtcNow,
                Level = logLevel.ToString(),
                Category = category,
                EventId = eventId.Id,
                Message = message,
                TraceId = traceId,
                SpanId = spanId,
                Exception = exception is null ? null : redactor.RedactText(exception.ToString()),
            });

            if (traceId is not null && category == EfCommandCategory && eventId.Id is EfCommandExecuted or EfCommandError
                && state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                AddDbSpan(values, traceId, spanId, eventId.Id == EfCommandError, exception);
            }
        }

        private void AddDbSpan(IReadOnlyList<KeyValuePair<string, object?>> values, string traceId, string? parentSpanId, bool failed, Exception? exception)
        {
            string? sql = null;
            double elapsed = 0;
            foreach (var (key, value) in values)
            {
                if (key == "commandText") sql = value?.ToString();
                else if (key == "elapsed" && double.TryParse(value?.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ms)) elapsed = ms;
            }
            if (sql is null) return;

            var redacted = redactor.RedactText(sql);
            var firstLine = redacted.Split('\n', 2)[0].Trim();
            store.AddSpan(new SpanRecord
            {
                TraceId = traceId,
                SpanId = ActivitySpanId.CreateRandom().ToHexString(),
                ParentSpanId = parentSpanId,
                Name = firstLine.Length > 120 ? firstLine[..120] + "…" : firstLine,
                Kind = "db",
                Source = "EF Core",
                Start = DateTimeOffset.UtcNow.AddMilliseconds(-elapsed),
                DurationMs = elapsed,
                Status = failed ? "error" : "ok",
                StatusDescription = exception?.Message,
                Tags = new Dictionary<string, string?> { ["db.system"] = "ef-core", ["db.statement"] = redacted },
            });
        }
    }
}
