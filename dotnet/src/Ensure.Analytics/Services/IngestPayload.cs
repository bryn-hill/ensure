using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ensure.Analytics.Services;

public sealed class IngestBatch
{
    public string? App { get; set; }
    public string? Environment { get; set; }
    public string? Release { get; set; }
    public string? SessionId { get; set; }
    public int? ViewportWidth { get; set; }
    /// <summary>Flag values at the time of the batch, e.g. { "new-nav": "on" }.</summary>
    public Dictionary<string, JsonElement>? Variants { get; set; }
    public List<IngestEvent> Events { get; set; } = [];
    /// <summary>Page loads with their network calls (page-load performance).</summary>
    public List<IngestPageLoad> Loads { get; set; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed class IngestEvent
{
    public string? Type { get; set; }
    /// <summary>Epoch milliseconds from the browser. Clamped to the server clock.</summary>
    public long? At { get; set; }
    public string? Route { get; set; }
    public string? Feature { get; set; }
    public string? Name { get; set; }
    public string? Element { get; set; }
    public double? X { get; set; }
    public double? Y { get; set; }
    public double? Rx { get; set; }
    public double? Ry { get; set; }
    public int? PageHeight { get; set; }
    public Dictionary<string, JsonElement>? Props { get; set; }
}

public sealed class IngestPageLoad
{
    public string? Kind { get; set; }
    public long? At { get; set; }
    public string? Route { get; set; }
    public double? Duration { get; set; }
    public double? Ttfb { get; set; }
    public double? Fcp { get; set; }
    public double? Lcp { get; set; }
    public double? DomContentLoaded { get; set; }
    public double? LoadEvent { get; set; }
    public bool? Truncated { get; set; }
    public List<IngestRequest> Requests { get; set; } = [];
}

/// <summary>One network call, shaped like a row in the browser's network tab. Times are ms from the load start.</summary>
public sealed class IngestRequest
{
    public string? Url { get; set; }
    public string? Method { get; set; }
    public int? Status { get; set; }
    /// <summary>document, script, css, img, fetch, xmlhttprequest, font, other…</summary>
    public string? Type { get; set; }
    public double? Start { get; set; }
    public double? Duration { get; set; }
    public double? Blocked { get; set; }
    public double? Dns { get; set; }
    public double? Connect { get; set; }
    public double? Tls { get; set; }
    public double? Wait { get; set; }
    public double? Receive { get; set; }
    public long? TransferSize { get; set; }
    public long? EncodedSize { get; set; }
    public long? DecodedSize { get; set; }
    public bool? Cached { get; set; }
    public string? Protocol { get; set; }
    public string? TraceId { get; set; }
    public string? SpanId { get; set; }
    public double? ServerMs { get; set; }
    public bool? Failed { get; set; }
}
