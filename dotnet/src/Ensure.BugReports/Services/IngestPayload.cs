using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ensure.BugReports.Services;

/// <summary>
/// The JSON part named "report" in the multipart upload. Mirrors <c>BugReportPayload</c> in
/// packages/bug-reporter. Unknown fields are kept inside <see cref="Context"/>.
/// </summary>
public sealed class IngestPayload
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Kind { get; set; }
    public AppInfo? App { get; set; }
    public PageInfo? Page { get; set; }
    public JsonElement? Client { get; set; }
    public string? ReporterId { get; set; }
    public string? SessionId { get; set; }
    public string? TraceId { get; set; }
    public JsonElement? Flags { get; set; }
    public JsonElement? Context { get; set; }
    public List<ConsoleEntry>? Console { get; set; }
    public List<NetworkEntry>? Network { get; set; }
    public List<ErrorEntry>? Errors { get; set; }
    public List<JsonElement>? Breadcrumbs { get; set; }
    public JsonElement? Annotations { get; set; }

    public sealed class AppInfo
    {
        public string? Name { get; set; }
        public string? Environment { get; set; }
        public string? Release { get; set; }
    }

    public sealed class PageInfo
    {
        public string? Url { get; set; }
        public string? Route { get; set; }
        public string? Title { get; set; }
        public string? UserAgent { get; set; }
    }

    public sealed class ConsoleEntry
    {
        public string? Level { get; set; }
        public long Ts { get; set; }
        public string? Message { get; set; }
        public string? Stack { get; set; }
        public string? TraceId { get; set; }
    }

    public sealed class NetworkEntry
    {
        public long Ts { get; set; }
        public string? Method { get; set; }
        public string? Url { get; set; }
        public int? Status { get; set; }
        public double? DurationMs { get; set; }
        public double? ServerMs { get; set; }
        public string? Error { get; set; }
        public string? TraceId { get; set; }
        public string? ServerTraceId { get; set; }
        public string? RequestBody { get; set; }
        public string? ResponseBody { get; set; }
    }

    public sealed class ErrorEntry
    {
        public long Ts { get; set; }
        public string? Message { get; set; }
        public string? Stack { get; set; }
        public string? Source { get; set; }
        public string? TraceId { get; set; }
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}
