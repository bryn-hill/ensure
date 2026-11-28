namespace Ensure.BugReports.Domain;

public enum BugReportStatus { New, Triaged, InProgress, Resolved, Closed, WontFix }

public enum BugReportPriority { None, Low, Medium, High, Critical }

/// <summary>A single bug report filed from an app.</summary>
public class BugReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string Title { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Reporter's own category, e.g. "bug", "visual", "idea".</summary>
    public string? Kind { get; set; }

    public BugReportStatus Status { get; set; } = BugReportStatus.New;
    public BugReportPriority Priority { get; set; } = BugReportPriority.None;
    public string? Assignee { get; set; }
    public List<string> Labels { get; set; } = new();

    public string? AppName { get; set; }
    public string? Environment { get; set; }
    public string? Release { get; set; }
    public string? Url { get; set; }
    public string? Route { get; set; }
    public string? UserAgent { get; set; }
    public string? ReporterId { get; set; }
    public string? SessionId { get; set; }
    public string? TraceId { get; set; }

    /// <summary>Hash of the first error message and frame, used to group duplicates.</summary>
    public string? Fingerprint { get; set; }
    public int ErrorCount { get; set; }
    public int ConsoleCount { get; set; }
    public int NetworkCount { get; set; }
    public int FailedRequestCount { get; set; }

    /// <summary>Environment, flags and custom context, as JSON.</summary>
    public string ContextJson { get; set; } = "{}";
    /// <summary>Vector annotations drawn over the screenshot, as JSON.</summary>
    public string AnnotationsJson { get; set; } = "[]";

    public List<BugReportAttachment> Attachments { get; set; } = new();
    public List<BugReportComment> Comments { get; set; } = new();
}

public enum AttachmentKind { Screenshot, AnnotatedScreenshot, Logs, File }

public class BugReportAttachment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BugReportId { get; set; }
    public AttachmentKind Kind { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }
    public string BlobKey { get; set; } = "";
}

public class BugReportComment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BugReportId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Author { get; set; } = "";
    public string Body { get; set; } = "";
}
