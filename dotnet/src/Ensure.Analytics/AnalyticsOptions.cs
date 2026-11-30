namespace Ensure.Analytics;

public sealed class AnalyticsOptions
{
    /// <summary>
    /// Off (default): the dashboard shows who did what, using the signed-in user's name from Entra ID.
    /// On: users are stored under a keyed hash of their object id, names are never stored, and existing
    /// names and ids are rewritten to hashes on the next start. Turning it off again does not bring names back.
    /// </summary>
    public bool Anonymize { get; set; }

    /// <summary>
    /// Secret for the anonymous user hash. Leave empty to have one generated and kept in the database.
    /// Set it explicitly when several hosts share one database and must agree on the hashes.
    /// </summary>
    public string? AnonymizationKey { get; set; }

    /// <summary>Claims tried in order for the stable user id. Entra ID's object id comes first.</summary>
    public List<string> UserIdClaims { get; } =
        ["oid", "http://schemas.microsoft.com/identity/claims/objectidentifier", "sub", System.Security.Claims.ClaimTypes.NameIdentifier];

    /// <summary>Claims tried in order for the display name (not stored when <see cref="Anonymize"/> is on).</summary>
    public List<string> DisplayNameClaims { get; } = ["name", System.Security.Claims.ClaimTypes.Name];

    /// <summary>Store the user's Entra app roles on each event so usage can be split by role. Roles are not personal data.</summary>
    public bool RecordRoles { get; set; } = true;

    /// <summary>
    /// Only these roles are stored (case-insensitive). Empty = every role claim. Use it to keep out roles that
    /// would identify one person on their own.
    /// </summary>
    public HashSet<string> RoleAllowList { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Features you expect to be used. They appear on the dashboard even with zero uses, which is how unused
    /// features show up. Keys match <c>data-ensure-feature</c> / <c>track()</c> feature names.
    /// </summary>
    public HashSet<string> KnownFeatures { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keys accepted on the ingest endpoint in the <c>X-Ensure-Key</c> header. Empty = open (fine behind your own auth).</summary>
    public HashSet<string> IngestApiKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>Drop events from users who are not signed in. Default false: they count as anonymous sessions.</summary>
    public bool RequireAuthenticatedUser { get; set; }

    /// <summary>Raw events older than this are deleted daily. 0 keeps everything.</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>Serve the dashboard at /_ensure/analytics/dashboard (guarded by RequireEnsureAccess).</summary>
    public bool EnableDashboard { get; set; } = true;

    /// <summary>Create the analytics tables on startup when they are missing.</summary>
    public bool EnsureDatabaseCreated { get; set; } = true;

    /// <summary>Thresholds for the page-load hints (slow calls, N+1, waterfalls, large responses).</summary>
    public Services.PerformanceBudgets Performance { get; } = new();

    /// <summary>
    /// Record the server side of the app's API calls (duration, database queries, outbound calls) so the network
    /// tab can show what each call did on the server. Needs <c>app.UseEnsureAnalytics()</c>.
    /// </summary>
    public bool RecordServerTimings { get; set; } = true;

    public int MaxRequestsPerLoad { get; set; } = 300;
    public int MaxLoadsPerBatch { get; set; } = 20;
    public int MaxEventsPerBatch { get; set; } = 200;
    public int MaxPropertiesPerEvent { get; set; } = 10;
    public int MaxPropertyValueLength { get; set; } = 120;
}
