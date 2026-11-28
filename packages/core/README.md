# @ensure/core

Shared core for the Ensure tools: config, capture, W3C trace propagation and redaction.

```ts
provideHttpClient(withInterceptors([ensureInterceptor])),
provideEnsure({ appName: 'Orders', release: '1.4.2', redaction: { keys: ['iban'] } }),
```

- `EnsureCapture` records console output, errors, network calls, navigation and user actions (click, submit,
  navigation) as signals, each redacted on the way in. `snapshot()` returns plain copies.
- `ensureInterceptor` gives each user action its own trace ID, sends it as `traceparent` on same-origin requests (and
  `traceOrigins`), and reads back `x-ensure-trace-id` and `Server-Timing` from Ensure's .NET packages.
- `ENSURE_REQUEST_DECORATORS` (multi) lets tools add headers to every request.
- Mark UI you inject with `data-ensure-ignore` so its clicks are not recorded as user actions.

See `CONTRACT.md` at the repo root for the full API.
