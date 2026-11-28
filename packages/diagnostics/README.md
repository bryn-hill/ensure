# @ensure/diagnostics

An in-app developer panel for Angular apps with a .NET backend. One click in the browser is followed through the API,
its EF Core queries and outbound calls on a single timeline, with logs, errors and Entra ID persona switching beside it.

![Trace of one click](../../docs/diagnostics/trace.png)

## Set up

Angular (`app.config.ts`):

```ts
provideHttpClient(withInterceptors([ensureInterceptor])),
provideEnsure(
  { appName: 'Orders', environment: 'Development', release: '1.4.2' },
  withDiagnostics({ checks: { policies: ['CanRefund'], roles: ['Admin'] } }),
),
```

.NET (`Program.cs`, package `Ensure.Diagnostics`):

```csharp
builder.Services.AddEnsure(o => o.AppName = "Orders")
    .AddDiagnostics(o =>
    {
        o.Identity.Personas.Add(new Persona { Name = "Support agent", Roles = ["Orders.Read"], Groups = ["support"] });
        o.Identity.Personas.Add(new Persona { Name = "Billing admin", Roles = ["Billing.ReadWrite"] });
        o.Identity.Personas.Add(new Persona { Name = "Anonymous", Anonymous = true });
        o.Identity.PoliciesToCheck.Add("CanRefund");
    });

app.UseAuthentication();
app.UseEnsureDiagnostics();   // after authentication, before authorization
app.UseAuthorization();
app.MapEnsure();              // endpoints under /_ensure/diagnostics
```

Open the panel with **Ctrl Shift D** or the Ensure pill in the corner (dev mode).

## Tabs

| Tab | What it shows |
| --- | --- |
| Trace | Each click, submit and navigation, with every request it caused and the .NET spans under each: middleware, endpoint, EF Core SQL, outbound HttpClient calls. Hints flag N+1 queries, slow requests and failures. |
| Network | Every HttpClient call with redacted headers and bodies, total and server time, the joined trace ID, Copy as fetch, Replay for GETs. |
| Logs | Browser console and server `ILogger` output in one stream, filterable by level, side and text, linked to traces. |
| Errors | Angular errors, unhandled rejections, failed requests and server exceptions. |
| Identity | Real and effective Entra ID claims, persona switcher, and a check of which policies and roles the current persona passes. |
| Flags | Shown when a flag adapter is provided: `{ provide: ENSURE_DIAGNOSTICS_FLAGS, useExisting: EnsureFlags }`. |
| Env | Browser environment, server runtime (GC, thread pool, uptime), health checks, and configuration with secrets masked. Also lists context other tools contribute through `ENSURE_CONTEXT_CONTRIBUTORS`, such as current flags and experiments. |

![N+1 hint](../../docs/diagnostics/n-plus-one.png)

## Entra ID personas

Personas are simulated: your real sign-in stays, and the server swaps the `roles`, `groups` and `scp` claims for the
persona's on every request (header from the panel, plus a session cookie for full page loads). Authorization policies,
`[Authorize(Roles = ...)]` and `User.IsInRole` all see the persona. The Anonymous persona signs requests out.

On the Angular side, `EnsureIdentity` exposes the persona so your own checks can follow it:

```ts
canRefund = computed(() => this.identity.hasRole('Billing.ReadWrite', this.msalRoles()));
```

Rules: switching is open to everyone in Development, needs `Identity.AllowOutsideDevelopment = true` plus the
`Diagnostics.Impersonate` app role elsewhere, only ever grants a configured persona, and every switch is logged to
the `Ensure.Audit` category. Access checks always use your real identity, so a persona can't lock you out of the panel.

![Identity tab](../../docs/diagnostics/identity.png)

## Production safety

- The .NET side is off outside Development unless `Enabled = true`. When on, its endpoints return 404 to anyone without
  an `EnsureOptions.AccessRoles` role (default `Ensure.Access`).
- The Angular panel mounts in production only after the hotkey is pressed and the server confirms access.
- Everything captured passes through the shared redactor first: auth headers, cookies, JWTs, bearer tokens, emails,
  card numbers, `password=` style pairs and sensitive JSON keys.
- Buffers are fixed size; the activity listener is not started when diagnostics are disabled.

## Not built yet

Router, component and change detection tabs, Core Web Vitals, storage editing, session recording, remote sessions,
a pop-out window, real test-user sign-in for personas, and OpenTelemetry export (phases 2 and 3 of the plan).
