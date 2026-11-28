using System.Diagnostics;
using System.Globalization;
using Ensure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Ensure.Diagnostics;

/// <summary>
/// Names and tags the request's Activity, applies a requested persona, and returns the trace ID and Server-Timing to
/// the browser so the panel can join its own timeline to the server's.
/// </summary>
internal sealed class DiagnosticsMiddleware(RequestDelegate next, EnsureOptions ensure, DiagnosticsGate gate, PersonaSwitcher personas, DiagnosticsStore store)
{
    private readonly string _internalPrefix = ensure.BasePath.TrimEnd('/') + "/" + DiagnosticsModule.ModuleName;

    public async Task InvokeAsync(HttpContext http)
    {
        if (!gate.Enabled)
        {
            await next(http);
            return;
        }

        var activity = Activity.Current;
        var isInternal = http.Request.Path.StartsWithSegments(_internalPrefix, StringComparison.OrdinalIgnoreCase);
        if (isInternal) activity?.SetTag(ActivityCollector.InternalTag, true);

        activity?.SetTag("http.request.method", http.Request.Method);
        activity?.SetTag("url.path", http.Request.Path.Value);
        if (http.Request.QueryString.HasValue) activity?.SetTag("url.query", http.Request.QueryString.Value);
        if (http.Request.Headers.TryGetValue(EnsureHeaders.Session, out var session)) activity?.SetTag("ensure.session", session.ToString());

        var persona = personas.Apply(http);
        if (persona.Applied && activity is not null)
        {
            activity.SetTag("ensure.persona", persona.Persona);
            store.SetPersona(activity.TraceId.ToHexString(), persona.Persona!);
        }

        var started = Stopwatch.GetTimestamp();
        http.Response.OnStarting(() =>
        {
            var headers = http.Response.Headers;
            if (activity is not null) headers[EnsureHeaders.TraceId] = activity.TraceId.ToHexString();
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            headers.Append("Server-Timing", "app;dur=" + elapsed.ToString("0.0", CultureInfo.InvariantCulture));
            if (persona.Applied) headers["x-ensure-persona-applied"] = persona.Persona;
            else if (persona.RejectedReason is not null) headers["x-ensure-persona-rejected"] = persona.RejectedReason;
            headers.Append("Access-Control-Expose-Headers", $"{EnsureHeaders.TraceId}, Server-Timing, x-ensure-persona-applied, x-ensure-persona-rejected");
            return Task.CompletedTask;
        });

        try
        {
            await next(http);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("exception.type", ex.GetType().FullName);
            throw;
        }
        finally
        {
            if (activity is not null)
            {
                activity.SetTag("http.response.status_code", http.Response.StatusCode);
                var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
                if (route is not null) activity.SetTag("http.route", route);
                activity.DisplayName = $"{http.Request.Method} {(route is null ? http.Request.Path.Value : "/" + route.TrimStart('/'))}";
                if (http.Response.StatusCode >= 500 && activity.Status == ActivityStatusCode.Unset) activity.SetStatus(ActivityStatusCode.Error, $"HTTP {http.Response.StatusCode}");
            }
        }
    }
}
