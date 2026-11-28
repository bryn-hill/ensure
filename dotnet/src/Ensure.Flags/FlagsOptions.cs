using Microsoft.EntityFrameworkCore;

namespace Ensure.Flags;

public sealed class FlagsOptions
{
    /// <summary>Configure the database, e.g. o.UseNpgsql(cs) or o.UseSqlite("Data Source=flags.db"). Required.</summary>
    public Action<DbContextOptionsBuilder>? ConfigureDatabase { get; set; }

    /// <summary>Create tables on startup when they don't exist (EnsureCreated). Turn off if you manage the schema yourself.</summary>
    public bool CreateSchemaOnStartup { get; set; } = true;

    /// <summary>
    /// How often each instance checks environment versions in the database. This is what spreads a change made on one
    /// instance to SDKs connected to another, without Redis. Lower is faster; 2–5 seconds is typical.
    /// </summary>
    public TimeSpan VersionPollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Interval between SSE heartbeat comments, so proxies don't close idle streams.</summary>
    public TimeSpan StreamHeartbeat { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>Largest batch accepted by the events endpoint.</summary>
    public int MaxEventsPerRequest { get; set; } = 1000;

    /// <summary>
    /// If set and no access tokens exist yet, an Owner token with this value is created at startup so the first admin can sign in.
    /// Rotate it afterwards from the admin UI.
    /// </summary>
    public string? BootstrapToken { get; set; }

    /// <summary>Create a demo project ("demo") with dev/staging/production and a few flags when the database is empty.</summary>
    public bool SeedDemoData { get; set; }

    /// <summary>Optional Microsoft Graph access so the admin UI can search Entra ID users and groups by name.</summary>
    public Services.EntraDirectoryOptions Entra { get; set; } = new();

    /// <summary>CORS policy name applied to the browser SDK endpoints. They accept any origin; client keys are public and no cookies are used.</summary>
    public const string SdkCorsPolicy = "Ensure.Flags.Sdk";
}
