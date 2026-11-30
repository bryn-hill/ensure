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
