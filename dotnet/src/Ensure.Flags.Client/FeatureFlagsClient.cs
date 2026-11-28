using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ensure.Flags.Evaluation;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ensure.Flags.Client;

public sealed class FeatureFlagsClientOptions
{
    /// <summary>Base URL of the flags service, e.g. https://flags.example.com (the client adds /_ensure/flags).</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Path prefix of the service's Ensure endpoints.</summary>
    public string BasePath { get; set; } = "/_ensure/flags";
    /// <summary>A server SDK key (srv-…). Keep it secret.</summary>
    public string SdkKey { get; set; } = "";
    /// <summary>Use Server-Sent Events for near-instant updates. When off, or when the stream fails, the client polls.</summary>
    public bool Streaming { get; set; } = true;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan EventsFlushInterval { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Optional ruleset JSON file used until the first successful fetch (and when offline).</summary>
    public string? BootstrapFile { get; set; }
    /// <summary>Never contact the service; evaluate only from BootstrapFile. Useful in tests.</summary>
    public bool Offline { get; set; }
    /// <summary>Send exposure, metric and usage events. Turn off to disable A/B tracking and last-evaluated stats.</summary>
    public bool SendEvents { get; set; } = true;
    /// <summary>Maximum queued events before older ones are dropped.</summary>
    public int MaxQueuedEvents { get; set; } = 10_000;
}

/// <summary>Evaluates feature flags. Every call is local and never throws; a missing flag returns your default.</summary>
public interface IFeatureFlags
{
    bool Initialized { get; }
    long RulesetVersion { get; }
    Task<bool> WaitForInitializationAsync(TimeSpan timeout, CancellationToken ct = default);

    EvaluationResult Evaluate(string flagKey, EvaluationContext context);
    bool IsEnabled(string flagKey, EvaluationContext context, bool defaultValue = false);
    T GetValue<T>(string flagKey, EvaluationContext context, T defaultValue);
    IReadOnlyDictionary<string, EvaluationResult> EvaluateAll(EvaluationContext context);

    /// <summary>Record a metric event for A/B results, e.g. Track("checkout.completed", ctx, 49.99).</summary>
    void Track(string metricKey, EvaluationContext context, double? value = null);

    /// <summary>Raised after a new ruleset is applied.</summary>
    event EventHandler<long>? RulesetChanged;

    Task FlushAsync(CancellationToken ct = default);
}

/// <summary>
/// The .NET SDK. Holds the environment's full ruleset in memory, swaps it atomically on updates and evaluates locally.
/// Register with <c>services.AddEnsureFlagsClient(...)</c>, which runs the background sync as a hosted service.
/// </summary>
public sealed class FeatureFlagsClient : IFeatureFlags, IHostedService, IAsyncDisposable
{
    private readonly FeatureFlagsClientOptions _options;
    private readonly HttpClient _http;
    private readonly ILogger _log;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<object> _events = new();
    private readonly ConcurrentDictionary<string, byte> _seenExposures = new();
    private readonly ConcurrentDictionary<string, int> _usage = new();
    private volatile Evaluator _evaluator = new(new Ruleset { Version = 0 });
    private string? _etag;
    private CancellationTokenSource? _cts;
    private Task? _sync, _flusher;

    public FeatureFlagsClient(IOptions<FeatureFlagsClientOptions> options, HttpClient http, ILogger<FeatureFlagsClient>? log = null)
    {
        _options = options.Value;
        _http = http;
        _log = log ?? (ILogger)NullLogger.Instance;
        if (!string.IsNullOrEmpty(_options.BaseUrl) && _http.BaseAddress is null) _http.BaseAddress = new Uri(_options.BaseUrl);
        LoadBootstrap();
    }

    /// <summary>Creates a client evaluating a fixed ruleset (tests, offline tools).</summary>
    public static FeatureFlagsClient FromRuleset(Ruleset ruleset)
    {
        var c = new FeatureFlagsClient(Options.Create(new FeatureFlagsClientOptions { Offline = true, SendEvents = false }), new HttpClient());
        c.Apply(ruleset);
        return c;
    }

    public bool Initialized => _ready.Task.IsCompleted;
    public long RulesetVersion => _evaluator.Ruleset.Version;
    public event EventHandler<long>? RulesetChanged;

    public async Task<bool> WaitForInitializationAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var done = await Task.WhenAny(_ready.Task, Task.Delay(timeout, ct));
        return done == _ready.Task;
    }

    public EvaluationResult Evaluate(string flagKey, EvaluationContext context)
    {
        var result = _evaluator.Evaluate(flagKey, context);
        Record(result, context);
        return result;
    }

    public bool IsEnabled(string flagKey, EvaluationContext context, bool defaultValue = false) =>
        GetValue(flagKey, context, defaultValue);

    public T GetValue<T>(string flagKey, EvaluationContext context, T defaultValue)
    {
        var r = Evaluate(flagKey, context);
        if (r.Value is not { } v) return defaultValue;
        try { return v.Deserialize<T>(EnsureJson.Options) ?? defaultValue; }
        catch (JsonException) { return defaultValue; }
        catch (NotSupportedException) { return defaultValue; }
    }

    public IReadOnlyDictionary<string, EvaluationResult> EvaluateAll(EvaluationContext context)
    {
        var all = _evaluator.EvaluateAll(context);
        foreach (var r in all.Values) Record(r, context);
        return all;
    }

    public void Track(string metricKey, EvaluationContext context, double? value = null)
    {
        if (!_options.SendEvents) return;
        var key = ContextKey(context);
        if (key is null) return;
        Enqueue(new { kind = "track", metricKey, contextKey = key, value, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    private void Record(EvaluationResult r, EvaluationContext context)
    {
        if (!_options.SendEvents || r.Reason.Kind == ReasonKind.FlagNotFound) return;
        _usage.AddOrUpdate(r.FlagKey, 1, (_, n) => n + 1);
        if (r.Reason.ExperimentKey is { } exp && ContextKey(context) is { } ck && r.VariationIndex is int v)
        {
            // One exposure per experiment, user and variation is enough; the service keeps the first.
            var dedupe = $"{exp}|{ck}|{v}";
            if (_seenExposures.Count > 50_000) _seenExposures.Clear();
            if (_seenExposures.TryAdd(dedupe, 0))
                Enqueue(new { kind = "exposure", experimentKey = exp, flagKey = r.FlagKey, variation = v, contextKey = ck, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        }
    }

    /// <summary>The identity experiments count: the user key, else the first kind's key.</summary>
    private static string? ContextKey(EvaluationContext c) =>
        c.KeyOf(EvaluationContext.DefaultKind) ?? c.Kinds.Keys.Select(c.KeyOf).FirstOrDefault(k => k is not null);

    private void Enqueue(object e)
    {
        _events.Enqueue(e);
        while (_events.Count > _options.MaxQueuedEvents && _events.TryDequeue(out _)) { }
    }

    // ------------------------------------------------------------ sync

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Offline) { _ready.TrySetResult(true); return Task.CompletedTask; }
        if (string.IsNullOrEmpty(_options.SdkKey)) throw new InvalidOperationException("Ensure.Flags.Client needs an SdkKey (a server key, srv-…).");
        _cts = new CancellationTokenSource();
        _sync = Task.Run(() => SyncLoopAsync(_cts.Token));
        if (_options.SendEvents) _flusher = Task.Run(() => FlushLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null || _cts.IsCancellationRequested) return;
        _cts.Cancel();
        try { await FlushAsync(cancellationToken); } catch (Exception ex) { _log.LogDebug(ex, "Final flush failed"); }
        foreach (var t in new[] { _sync, _flusher })
            if (t is not null) try { await t.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); } catch { /* shutting down */ }
    }

    public async ValueTask DisposeAsync()
    {
        // DI disposes this once per registration that resolves it (client, IFeatureFlags, hosted service).
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await StopAsync(CancellationToken.None);
        _cts?.Dispose();
    }

    private int _disposed;

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await FetchAsync(ct);
                backoff = TimeSpan.FromSeconds(1);
                if (_options.Streaming) await StreamAsync(ct);
                else await Task.Delay(_options.PollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning("Ensure flags sync failed ({Message}); serving last known flags, retrying in {Delay}s", ex.Message, backoff.TotalSeconds);
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, _options.BasePath.TrimEnd('/') + path);
        req.Headers.TryAddWithoutValidation("X-Ensure-Key", _options.SdkKey);
        return req;
    }

    private async Task FetchAsync(CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "/sdk/ruleset");
        if (_etag is not null) req.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(_etag));
        using var res = await _http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.NotModified) { _ready.TrySetResult(true); return; }
        res.EnsureSuccessStatusCode();
        var ruleset = await res.Content.ReadFromJsonAsync<Ruleset>(EnsureJson.Options, ct) ?? throw new InvalidDataException("Empty ruleset");
        _etag = res.Headers.ETag?.Tag;
        Apply(ruleset);
    }

    private async Task StreamAsync(CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "/sdk/stream");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
        // A silent stream (proxy cut it without closing) is detected by the missing heartbeat.
        var idle = TimeSpan.FromSeconds(75);
        while (!ct.IsCancellationRequested)
        {
            using var lineTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lineTimeout.CancelAfter(idle);
            string? line;
            try { line = await reader.ReadLineAsync(lineTimeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("Flag stream went quiet"); }
            if (line is null) throw new IOException("Flag stream closed");
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var version = JsonDocument.Parse(line[5..].Trim()).RootElement.GetProperty("version").GetInt64();
            if (version != RulesetVersion) await FetchAsync(ct);
        }
    }

    private void Apply(Ruleset ruleset)
    {
        _evaluator = new Evaluator(ruleset);
        _ready.TrySetResult(true);
        try { RulesetChanged?.Invoke(this, ruleset.Version); }
        catch (Exception ex) { _log.LogWarning(ex, "A RulesetChanged handler threw"); }
    }

    private void LoadBootstrap()
    {
        if (_options.BootstrapFile is not { } path || !File.Exists(path)) return;
        try
        {
            var ruleset = JsonSerializer.Deserialize<Ruleset>(File.ReadAllText(path), EnsureJson.Options);
            if (ruleset is not null) _evaluator = new Evaluator(ruleset);
            if (_options.Offline) _ready.TrySetResult(true);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Could not read flags bootstrap file {Path}", path); }
    }

    // ------------------------------------------------------------ events

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_options.EventsFlushInterval, ct); }
            catch (OperationCanceledException) { return; }
            try { await FlushAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogDebug(ex, "Flag events flush failed; will retry"); }
        }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (!_options.SendEvents || _options.Offline) return;
        foreach (var key in _usage.Keys.ToList())
            if (_usage.TryRemove(key, out var count)) Enqueue(new { kind = "usage", flagKey = key, count });
        while (!_events.IsEmpty)
        {
            var batch = new List<object>(500);
            while (batch.Count < 500 && _events.TryDequeue(out var e)) batch.Add(e);
            using var req = Request(HttpMethod.Post, "/sdk/events");
            req.Content = JsonContent.Create(new { events = batch }, options: EnsureJson.Options);
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                foreach (var e in batch) Enqueue(e); // keep for the next attempt
                return;
            }
        }
    }
}
