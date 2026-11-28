using Ensure.BugReports;
using Ensure.Core;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEnsure(o => o.AppName = "Ensure sample")
    .AddBugReports(
        db => db.UseSqlite(builder.Configuration.GetConnectionString("Ensure") ?? "Data Source=App_Data/ensure.db"),
        o =>
        {
            foreach (var key in builder.Configuration.GetSection("Ensure:BugReports:IngestApiKeys").Get<string[]>() ?? [])
                o.IngestApiKeys.Add(key);
        });

// The Angular demo runs on another port in dev.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:4200"])
    .AllowAnyHeader().AllowAnyMethod()));

Directory.CreateDirectory(Path.Combine(builder.Environment.ContentRootPath, "App_Data"));
var app = builder.Build();
app.UseCors();
app.MapEnsure();
app.MapGet("/", () => Results.Redirect("/_ensure/bug-reports/dashboard"));

// Demo API used by examples/bug-reporter-demo.
app.MapGet("/api/demo/invoices", () => new[]
{
    new { customer = "Hendricks Ltd", number = "INV-2291", amount = "£1,200.00", status = "Paid" },
    new { customer = "Marlow Foods", number = "INV-2292", amount = "£860.50", status = "Overdue" },
    new { customer = "Orbit Studio", number = "INV-2293", amount = "£2,310.00", status = "Draft" },
});
app.MapGet("/api/demo/rates", () => Results.Problem("Rates provider timed out", statusCode: 503));
app.Run();

public partial class Program;
