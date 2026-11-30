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

/// <summary>
/// One page load (first load or in-app navigation) with every network call made for it, so the network tab can be
/// rebuilt per user. URLs are stored as templates without query strings; no headers or bodies are kept.
/// </summary>
public sealed class AnalyticsPageLoad
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public int Day { get; set; }
    public string App { get; set; } = "";
    public string? Environment { get; set; }
    public string? Release { get; set; }
    public string Route { get; set; } = "/";
    /// <summary>load (full page load) | navigation (in-app route change).</summary>
    public string Kind { get; set; } = "load";
    public string? UserKey { get; set; }
    public string? SessionId { get; set; }
    public string? Roles { get; set; }
    public string? Variants { get; set; }
    public string? Device { get; set; }

    /// <summary>Until the page was ready and the network went quiet.</summary>
    public int DurationMs { get; set; }
    public int? TtfbMs { get; set; }
    public int? FcpMs { get; set; }
    public int? LcpMs { get; set; }
    public int? DomContentLoadedMs { get; set; }
    public int? LoadEventMs { get; set; }
    public int RequestCount { get; set; }
    public int ApiRequestCount { get; set; }
    public int FailedRequestCount { get; set; }
    public long TransferBytes { get; set; }
    /// <summary>The page stopped being watched before the network went quiet (15 s cap or user left).</summary>
    public bool Truncated { get; set; }
    /// <summary>"|slow-request|waterfall|" for filtering and counts.</summary>
    public string? HintCodes { get; set; }
    public string RequestsJson { get; set; } = "[]";
}

/// <summary>Server side of an API call from the app, joined to the browser's request by trace and span id.</summary>
public sealed class AnalyticsServerRequest
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public int Day { get; set; }
    public string TraceId { get; set; } = "";
    /// <summary>The browser's span id for the call (the traceparent parent id).</summary>
    public string? ParentSpanId { get; set; }
    public string Method { get; set; } = "";
    /// <summary>Endpoint route pattern, e.g. /api/orders/{id}.</summary>
    public string Route { get; set; } = "";
    public int Status { get; set; }
    public double DurationMs { get; set; }
    public int DbCount { get; set; }
    public double DbMs { get; set; }
    public double SlowestDbMs { get; set; }
    /// <summary>How often the most repeated SQL statement ran (N+1 signal).</summary>
    public int RepeatedDbMax { get; set; }
    public int HttpOutCount { get; set; }
    public double HttpOutMs { get; set; }
}
