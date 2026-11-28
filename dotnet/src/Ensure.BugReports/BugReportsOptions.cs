namespace Ensure.BugReports;

public sealed class BugReportsOptions
{
    /// <summary>
    /// Keys accepted on the ingest endpoint in the <c>X-Ensure-Key</c> header. Empty = ingest is open
    /// (fine for local dev; set keys in any shared environment).
    /// </summary>
    public HashSet<string> IngestApiKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>Serve the built-in triage dashboard at /_ensure/bug-reports/dashboard. Guarded by RequireEnsureAccess like the triage API.</summary>
    public bool EnableDashboard { get; set; } = true;

    /// <summary>Folder for the default file-system blob store.</summary>
    public string BlobRoot { get; set; } = "App_Data/ensure-bug-reports";

    /// <summary>Create the bug report tables on startup when they are missing (no migrations needed for the MVP).</summary>
    public bool EnsureDatabaseCreated { get; set; } = true;

    public long MaxRequestBytes { get; set; } = 25 * 1024 * 1024;
    public long MaxScreenshotBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxAttachments { get; set; } = 5;

}
