namespace Ensure.Analytics.Storage;

public static class AnalyticsEventTypes
{
    public const string PageView = "page_view";
    public const string Click = "click";
    public const string Feature = "feature";
    public const string Custom = "event";
    public static readonly string[] All = [PageView, Click, Feature, Custom];
}

/// <summary>One thing a user did. Holds no free text from the page: routes are normalised and properties scrubbed.</summary>
public sealed class AnalyticsEvent
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>yyyyMMdd (UTC), so daily grouping works the same on every database.</summary>
    public int Day { get; set; }
    public string Type { get; set; } = AnalyticsEventTypes.Custom;
    public string App { get; set; } = "";
    public string? Environment { get; set; }
    public string? Release { get; set; }
    /// <summary>Route template, e.g. /orders/:id. Never a query string.</summary>
    public string Route { get; set; } = "/";
    public string? Feature { get; set; }
    /// <summary>Custom event name, or the action within a feature (open, export, ...).</summary>
    public string? Name { get; set; }

    /// <summary>Signed-in user: Entra object id, or "anon_…" hash when anonymised. Null for signed-out sessions.</summary>
    public string? UserKey { get; set; }
    public string? SessionId { get; set; }
    /// <summary>"|Admin|Billing.Read|" so a role filter is a simple LIKE.</summary>
    public string? Roles { get; set; }
    /// <summary>"|new-nav=on|pricing=B|" flag values when the event happened.</summary>
    public string? Variants { get; set; }

    // Clicks (heatmap)
    /// <summary>CSS selector of the clicked element, built from stable attributes only.</summary>
    public string? Element { get; set; }
    /// <summary>Click x as a fraction of the page width.</summary>
    public float? X { get; set; }
    /// <summary>Click y in CSS pixels from the top of the page.</summary>
    public int? Y { get; set; }
    /// <summary>Click position inside the element, as fractions of its width and height.</summary>
    public float? Rx { get; set; }
    public float? Ry { get; set; }
    /// <summary>mobile | tablet | desktop, from the viewport width.</summary>
    public string? Device { get; set; }
    public int? PageHeight { get; set; }

    public string? PropertiesJson { get; set; }
}

/// <summary>Who the user keys belong to. DisplayName is null when anonymised.</summary>
public sealed class AnalyticsUser
{
    public string UserKey { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? Roles { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
}

public sealed class AnalyticsSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
