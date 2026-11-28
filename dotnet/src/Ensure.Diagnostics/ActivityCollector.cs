using System.Diagnostics;
using Ensure.Core;
using Microsoft.Extensions.Hosting;

namespace Ensure.Diagnostics;

/// <summary>Listens to every ActivitySource (ASP.NET Core, HttpClient, your own) and stores finished spans.</summary>
internal sealed class ActivityCollector(DiagnosticsStore store, IEnsureRedactor redactor)
    : IHostedService, IDisposable, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    internal const string InternalTag = "ensure.internal";
    private ActivityListener? _listener;
    private IDisposable? _allListeners;
    private readonly List<IDisposable> _subscriptions = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = OnStopped,
        };
        ActivitySource.AddActivityListener(_listener);
        // .NET 8's HttpClient activity carries no URL tags; its diagnostic events do.
        _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _listener?.Dispose();
        _listener = null;
        _allListeners?.Dispose();
        _allListeners = null;
        lock (_subscriptions)
        {
            foreach (var s in _subscriptions) s.Dispose();
            _subscriptions.Clear();
        }
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != "HttpHandlerDiagnosticListener") return;
        lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this, name => name.StartsWith("System.Net.Http.HttpRequestOut", StringComparison.Ordinal)));
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> evt)
    {
        var activity = Activity.Current;
        if (activity?.OperationName != "System.Net.Http.HttpRequestOut" || evt.Value is null) return;
        if (evt.Key == "System.Net.Http.HttpRequestOut.Start" && Property(evt.Value, "Request") is HttpRequestMessage request)
        {
            if (activity.GetTagItem("url.full") is null && request.RequestUri is not null)
            {
                activity.SetTag("url.full", request.RequestUri.GetLeftPart(UriPartial.Path));
                activity.SetTag("server.address", request.RequestUri.Host);
            }
            activity.SetTag("http.request.method", request.Method.Method);
        }
        else if (evt.Key == "System.Net.Http.HttpRequestOut.Stop")
        {
            if (Property(evt.Value, "Response") is HttpResponseMessage response)
            {
                activity.SetTag("http.response.status_code", (int)response.StatusCode);
                if ((int)response.StatusCode >= 500) activity.SetStatus(ActivityStatusCode.Error, $"HTTP {(int)response.StatusCode}");
            }
            else if (Property(evt.Value, "RequestTaskStatus") is TaskStatus.Faulted)
            {
                activity.SetStatus(ActivityStatusCode.Error, "Request failed");
            }
        }
    }

    private static object? Property(object source, string name) => source.GetType().GetProperty(name)?.GetValue(source);

    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }
    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }

    private void OnStopped(Activity activity)
    {
        if (activity.IdFormat != ActivityIdFormat.W3C) return;
        if (activity.GetTagItem(InternalTag) is not null) return;
        if (activity.Parent?.GetTagItem(InternalTag) is not null) return;

        var tags = new Dictionary<string, string?>();
        foreach (var (key, value) in activity.EnumerateTagObjects())
        {
            var text = value?.ToString();
            tags[key] = redactor.IsSensitiveKey(key) ? redactor.Mask : redactor.RedactText(text);
        }

        var kind = activity.OperationName switch
        {
            "Microsoft.AspNetCore.Hosting.HttpRequestIn" => "http-server",
            "System.Net.Http.HttpRequestOut" => "http-client",
            _ when activity.Kind == ActivityKind.Server => "http-server",
            _ when activity.Kind == ActivityKind.Client && activity.Source.Name.Contains("Http", StringComparison.OrdinalIgnoreCase) => "http-client",
            _ when tags.ContainsKey("db.system") || tags.ContainsKey("db.statement") => "db",
            _ => "internal",
        };

        var name = activity.DisplayName;
        if (kind == "http-client" && tags.TryGetValue("url.full", out var url) && url is not null)
        {
            tags.TryGetValue("http.request.method", out var method);
            name = $"{method ?? "HTTP"} {StripQuery(url)}";
        }

        store.AddSpan(new SpanRecord
        {
            TraceId = activity.TraceId.ToHexString(),
            SpanId = activity.SpanId.ToHexString(),
            ParentSpanId = activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString(),
            Name = name,
            Kind = kind,
            Source = string.IsNullOrEmpty(activity.Source.Name) ? activity.OperationName : activity.Source.Name,
            Start = activity.StartTimeUtc,
            DurationMs = Math.Round(activity.Duration.TotalMilliseconds, 2),
            Status = activity.Status switch
            {
                ActivityStatusCode.Error => "error",
                ActivityStatusCode.Ok => "ok",
                _ => "unset",
            },
            StatusDescription = activity.StatusDescription,
            Tags = tags,
        });
    }

    private static string StripQuery(string url)
    {
        var i = url.IndexOf('?');
        return i < 0 ? url : url[..i];
    }
}
