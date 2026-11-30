# Ensure

Standalone developer tools for Angular apps with a .NET backend, sharing one core:

| Tool | Angular | .NET |
| --- | --- | --- |
| Shared core | `@ensure/core` (`packages/core`) | `Ensure.Core` (`dotnet/src/Ensure.Core`) |
| Developer diagnostics panel | `@ensure/diagnostics` | `Ensure.Diagnostics` |
| Feature flags and A/B tests | `@ensure/flags` | `Ensure.Flags` |
| Bug reporter | `@ensure/bug-reporter` | `Ensure.BugReports` |
| Internal analytics: feature usage and heatmaps ([guide](docs/analytics/README.md)) | `@ensure/analytics` | `Ensure.Analytics` |

`CONTRACT.md` describes the shared core API every tool builds on.

## Try it

The playground wires all the tools into one Angular + .NET app: `docker compose up --build` (or `npm ci && npm run playground`), then open http://localhost:5100. See [samples/playground/README.md](samples/playground/README.md) for what to try.

## Versions

- .NET libraries target `net8.0`, so .NET 8, 9 and 10 apps can use them.
- Angular libraries are built with Angular 20 and need Angular 20 or later. Standalone APIs and signals only.

## Try it

```bash
npm ci && npm run build && npx ng build sample
cd dotnet/samples/Ensure.Sample.Api && dotnet run     # http://localhost:5080, press Ctrl Shift D
```

## Building

```bash
npm ci
npm run build          # Angular libraries into dist/
npm test               # Angular tests in headless Chrome (set CHROME_BIN if Chrome is not on PATH)
dotnet test dotnet/Ensure.sln
```

## Wiring the core into an app

```ts
// app.config.ts
provideHttpClient(withInterceptors([ensureInterceptor])),
provideEnsure({ appName: 'Orders', release: '1.4.2' } /*, withDiagnostics(), withFlags(), withBugReporter() */),
```

```csharp
// Program.cs
builder.Services.AddEnsure(o => o.AppName = "Orders") /* .AddDiagnostics() .AddFlags() .AddBugReports() */;
...
app.MapEnsure();   // every tool's endpoints under /_ensure/{tool}
```
