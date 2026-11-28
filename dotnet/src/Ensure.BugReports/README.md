# Ensure.BugReports

Self-hosted ingest, storage and triage for reports from `@ensure/bug-reporter`.

```csharp
builder.Services.AddEnsure(o => o.AppName = "Billing")
    .AddBugReports(
        db => db.UseSqlServer(builder.Configuration.GetConnectionString("Ensure")),   // any EF Core provider
        o => { o.IngestApiKeys.Add(builder.Configuration["Ensure:BugReports:Key"]!); });

app.MapEnsure();   // maps /_ensure/bug-reports/*
```

| Endpoint | Access | |
| --- | --- | --- |
| `POST /_ensure/bug-reports/reports` | open or `X-Ensure-Key` | Multipart: `report` (JSON), `screenshot`, `annotated`, `attachments` |
| `GET /reports?q&status&priority&environment&app&fingerprint&flag&open&page&pageSize` | `RequireEnsureAccess` | List with duplicate counts |
| `GET /reports/{id}` · `PATCH` · `DELETE` | `RequireEnsureAccess` | Detail, triage (status, priority, assignee, labels, title) |
| `POST /reports/{id}/comments` | `RequireEnsureAccess` | |
| `GET /reports/{id}/attachments/{attachmentId}` | `RequireEnsureAccess` | Screenshots, logs.json, files |
| `GET /dashboard` | `RequireEnsureAccess` | Built-in triage UI |

`RequireEnsureAccess` (from Ensure.Core) allows anonymous access in Development and requires one of `EnsureOptions.AccessRoles` elsewhere.

- **Storage**: tables `EnsureBugReports`, `EnsureBugReportAttachments`, `EnsureBugReportComments` are created on startup if missing (safe when other Ensure tools share the database). Blobs go to `App_Data/ensure-bug-reports` through `IBugReportBlobStore`; register your own for Azure Blob or S3.
- **Privacy**: page URLs and request URLs lose their query strings; descriptions, logs and custom context pass through `IEnsureRedactor`; values under sensitive keys are dropped.
- **Duplicates**: reports with the same first error (numbers, ids and line numbers ignored) share a fingerprint.
