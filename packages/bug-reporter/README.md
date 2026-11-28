# @ensure/bug-reporter

In-app bug reporting for Angular 20+. One click takes an optional **private screenshot** of the page (rendered from the DOM, with text scrambled before it leaves the browser), lets the reporter **annotate** it (squiggle, pen, highlighter, arrow, box, blur, numbered pins), and sends it with **console, network, errors, breadcrumbs, environment and feature flags** to `Ensure.BugReports` on your .NET backend.

## Setup

```ts
// app.config.ts
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ensureInterceptor, provideEnsure } from '@ensure/core';
import { withBugReporter } from '@ensure/bug-reporter';

providers: [
  provideHttpClient(withInterceptors([ensureInterceptor])),
  provideEnsure(
    { appName: 'Billing', environment: 'staging', release: '4.12.0',
      redaction: { selectors: { redact: ['.account-number'], keep: ['nav'] } } },
    withBugReporter({ apiKey: 'from-your-config' }),
  ),
]
```

A launcher appears bottom right; `Ctrl+Shift+B` (`Cmd+Shift+B`) opens it too. Open it from code with `inject(BugReporter).open()`.

## Privacy

Everything below happens on a cloned DOM in the browser. The live page is never changed and raw text is never uploaded.

| Mode (picker in the dialog) | Text | Typed values | `redact` areas, passwords |
| --- | --- | --- | --- |
| Scrambled (default) | scrambled, except `keep` | masked | blocked out |
| Marked only | scrambled only in `scramble` areas | masked | blocked out |
| Visible | as is | shown | blocked out |

Scrambling swaps each letter for a random letter of the same case and each digit for a random digit, so layout and line breaks look identical. Mark elements with `data-ensure-redact`, `data-ensure-scramble` or `data-ensure-keep`, or pass selectors. Images are blurred in Scrambled mode (`images: 'keep' | 'blur' | 'hide'`). The blur tool pixelates both the clean and the annotated screenshot. Titles, descriptions and logs go through `EnsureRedactor` (emails, tokens, card numbers, sensitive keys) before upload, and again on the server.

## Options (`withBugReporter`)

| Option | Default | |
| --- | --- | --- |
| `launcher` | `true` | Show the floating button |
| `position` | `'bottom-right'` | or `'bottom-left'` |
| `shortcut` | `'ctrl+shift+b'` | `null` to disable |
| `apiKey` | none | Sent as `X-Ensure-Key` |
| `endpoint` | `${endpoint}/bug-reports/reports` | Override the ingest URL |
| `screenshot` | `true` | Whether "Include a screenshot" starts on. The reporter can switch it either way; when off, nothing is captured or sent |
| `allowScreenshot` | `true` | `false` removes screenshots entirely (no capture, toggle or annotation tools) |
| `textMode` | `'scramble-all'` | Starting mode |
| `allowedTextModes` | all three | Hide `visible` in production, for example |
| `images` | blur when scrambling | `keep`, `blur`, `hide` |
| `area` | `'viewport'` | or `'page'` |
| `selectors` | none | Merged with `ENSURE_CONFIG.redaction.selectors` |
| `reporterId` | none | Function returning a non-PII user id |
| `kinds` | Something broke / Looks wrong / Idea | Labels for the kind picker |
| `accent` | `#4f46e5` | Launcher and button colour |

## Adding context from other tools

Tools register `ENSURE_CONTEXT_CONTRIBUTORS` from `@ensure/core` (`withFlags()` adds active flags and experiments); every section ends up on the report. For bug-report-only context, use `BUG_REPORT_CONTEXT`:

```ts
{ provide: BUG_REPORT_CONTEXT, multi: true, useFactory: () => {
    const flags = inject(FlagService);
    return () => ({ flags: flags.snapshot(), context: { tenant: 'acme' } });
} }
```

## Demo

`npm run start:bug-reporter-demo` with `dotnet run --project dotnet/samples/Ensure.BugReports.Sample` (port 5080). The triage dashboard is at http://localhost:5080/_ensure/bug-reports/dashboard.
