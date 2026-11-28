using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Ensure.Flags.Evaluation;

/// <summary>
/// Who a flag is evaluated for. Multi-kind: each kind ("user", "org", "device") holds attributes,
/// and each kind should have a "key". JSON form: {"user":{"key":"u1","country":"GB"},"org":{"key":"o1"}}.
/// </summary>
[JsonConverter(typeof(EvaluationContextJsonConverter))]
public sealed class EvaluationContext
{
    public const string DefaultKind = "user";
    private readonly Dictionary<string, Dictionary<string, JsonElement>> _kinds = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, Dictionary<string, JsonElement>> Kinds => _kinds;

    public static EvaluationContext User(string key) => new EvaluationContext().Kind(DefaultKind, key);

    public EvaluationContext Kind(string kind, string key)
    {
        if (!_kinds.TryGetValue(kind, out var attrs))
        {
            attrs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            _kinds[kind] = attrs;
        }
        attrs["key"] = JsonSerializer.SerializeToElement(key);
        return this;
    }

    /// <summary>Set an attribute; "country" sets it on the user kind, "org.plan" on the org kind.</summary>
    public EvaluationContext Set(string attribute, object? value)
    {
        var (kind, name) = SplitReference(attribute);
        if (!_kinds.TryGetValue(kind, out var attrs))
        {
            attrs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            _kinds[kind] = attrs;
        }
        attrs[name] = JsonSerializer.SerializeToElement(value, EnsureJson.Options);
        return this;
    }

    public string? KeyOf(string kind) =>
        _kinds.TryGetValue(kind, out var attrs) && attrs.TryGetValue("key", out var k) ? AsString(k) : null;

    public JsonElement? Get(string attributeReference)
    {
        var (kind, name) = SplitReference(attributeReference);
        if (_kinds.TryGetValue(kind, out var attrs) && attrs.TryGetValue(name, out var v)) return v;
        return null;
    }

    /// <summary>"country" → (user, country); "org.plan" → (org, plan).</summary>
    public static (string Kind, string Name) SplitReference(string reference)
    {
        var dot = reference.IndexOf('.');
        return dot <= 0 ? (DefaultKind, reference) : (reference[..dot], reference[(dot + 1)..]);
    }

    public static string? AsString(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble().ToString(CultureInfo.InvariantCulture),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    public static EvaluationContext FromJson(JsonElement json)
    {
        var ctx = new EvaluationContext();
        if (json.ValueKind != JsonValueKind.Object) return ctx;
        foreach (var kind in json.EnumerateObject())
        {
            if (kind.Value.ValueKind != JsonValueKind.Object) continue;
            var attrs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var a in kind.Value.EnumerateObject()) attrs[a.Name] = a.Value.Clone();
            ctx._kinds[kind.Name] = attrs;
        }
        return ctx;
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var (kind, attrs) in _kinds)
        {
            var k = new JsonObject();
            foreach (var (name, value) in attrs) k[name] = JsonNode.Parse(value.GetRawText());
            o[kind] = k;
        }
        return o;
    }
}

internal sealed class EvaluationContextJsonConverter : JsonConverter<EvaluationContext>
{
    public override EvaluationContext Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return EvaluationContext.FromJson(doc.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, EvaluationContext value, JsonSerializerOptions options) =>
        value.ToJson().WriteTo(writer, options);
}
