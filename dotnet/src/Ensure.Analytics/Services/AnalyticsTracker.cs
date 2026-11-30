using Microsoft.Extensions.Logging;
using System.Text.Json;
using Ensure.Analytics.Storage;
using Microsoft.AspNetCore.Http;

namespace Ensure.Analytics.Services;

/// <summary>Records feature use from .NET code, e.g. when an export or a report runs on the server.</summary>
public interface IAnalyticsTracker
{
    /// <summary>Counts one use of <paramref name="feature"/> by the current user. Never throws.</summary>
    Task FeatureAsync(string feature, string? action = null, IDictionary<string, object?>? properties = null, CancellationToken ct = default);
    /// <summary>Records a named event for the current user. Never throws.</summary>
    Task EventAsync(string name, IDictionary<string, object?>? properties = null, CancellationToken ct = default);
}

internal sealed class AnalyticsTracker(IHttpContextAccessor accessor, AnalyticsIngest ingest, AnalyticsIdentity identity,
    AnalyticsDbContext db, AnalyticsOptions options, ILogger<AnalyticsTracker> logger) : IAnalyticsTracker
{
    public Task FeatureAsync(string feature, string? action, IDictionary<string, object?>? properties, CancellationToken ct) =>
        SendAsync(new IngestEvent { Type = AnalyticsEventTypes.Feature, Feature = feature, Name = action, Props = Props(properties) }, ct);

    public Task EventAsync(string name, IDictionary<string, object?>? properties, CancellationToken ct) =>
        SendAsync(new IngestEvent { Type = AnalyticsEventTypes.Custom, Name = name, Props = Props(properties) }, ct);

    private async Task SendAsync(IngestEvent e, CancellationToken ct)
    {
        try
        {
            var http = accessor.HttpContext;
            AnalyticsUserInfo? user = http is null ? null : await identity.ResolveAsync(http, db, ct);
            if (user is null && options.RequireAuthenticatedUser) return;
            e.Route = http?.Request.Path.Value;
            e.At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var session = http?.Request.Headers[Ensure.Core.EnsureHeaders.Session].ToString();
            await ingest.StoreAsync(user, new IngestBatch { SessionId = string.IsNullOrEmpty(session) ? null : session, Events = [e] }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ensure analytics could not record {Feature}", e.Feature ?? e.Name);
        }
    }

    private static Dictionary<string, JsonElement>? Props(IDictionary<string, object?>? props) =>
        props?.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
}
