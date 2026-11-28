# Ensure Flags

Feature flags and A/B tests for Angular apps with a .NET backend. It runs on its own: one container holds the API and the admin UI, backed by Postgres (or SQLite for a quick local run). Your apps talk to it through the Angular and .NET SDKs.

| Piece | Where | What it does |
| --- | --- | --- |
| Flags service | `dotnet/src/Ensure.Flags.Server` | API, live updates (SSE), admin UI, Postgres or SQLite |
| Service as a library | `dotnet/src/Ensure.Flags` | Host the same service inside your own ASP.NET Core app with `AddEnsure().AddFlags()` |
| .NET SDK | `dotnet/src/Ensure.Flags.Client` | Evaluates locally from a streamed ruleset; `IRequestFlags`, `.RequireFlag()` |
| Angular SDK | `packages/flags` (`@ensure/flags`) | Signals, `*ensureFlag`, `featureGuard()`, exposures and metrics |
| Admin UI | `packages/flags-admin` | Projects, rule builder with live preview, ring rollouts, segments with Entra pickers, experiments, audit log, keys |
| Shared spec | `spec/flags-evaluation` | Cases both evaluators must pass, so C# and TypeScript always agree |

## Run it

With Docker and Postgres:

```bash
cd dotnet/src/Ensure.Flags.Server
ENSURE_FLAGS_BOOTSTRAP_TOKEN=ens_$(openssl rand -hex 24) docker compose up --build
```

Open http://localhost:8080 and sign in with that token. It is an Owner token: create personal tokens under **Keys & tokens**, then remove the bootstrap value. Set `ENSURE_FLAGS_SEED_DEMO=true` to start with a demo project.

Locally, without Docker (SQLite, demo data, no sign-in needed in Development):

```bash
npm ci && npm run build:flags-admin
dotnet run --project dotnet/src/Ensure.Flags.Server --urls http://localhost:5080
# UI development with hot reload, proxied to the server above:
npm run start:flags-admin
```

## Use flags in Angular

```ts
// app.config.ts: on its own
provideEnsureFlags({ clientKey: 'cli-…', endpoint: 'https://flags.example.com/_ensure/flags' })

// or with the rest of Ensure (endpoint defaults to `${ENSURE_CONFIG.endpoint}/flags`)
provideEnsure({ appName: 'Orders' }, withFlags({ clientKey: 'cli-…' }), withBugReporter())
```

```ts
export class Checkout {
  private readonly flags = inject(EnsureFlags);
  readonly newFlow = this.flags.bool('checkout.new-flow');          // Signal<boolean>
  readonly pageSize = this.flags.value('orders.page-size', 25);     // Signal<number>

  async ngOnInit() {
    await this.flags.identify({ user: { key: user.id, country: 'GB' }, org: { key: tenant.id, plan: 'pro' } });
  }

  complete(order: Order) {
    this.flags.track('checkout.completed', order.total);            // A/B metric
  }
}
```

```html
<new-checkout *ensureFlag="'checkout.new-flow'; else oldCheckout" />
<pricing-b *ensureFlag="'pricing.layout'; value: 'B'" />
```

```ts
{ path: 'beta', canMatch: [featureGuard('beta.area', { redirectTo: '/' })], loadComponent: … }
```

How the browser SDK behaves:

- Values come pre-evaluated from `POST /sdk/evaluate` for the current context, so targeting rules (emails, segments) never reach the browser.
- An SSE stream tells it when anything changes; it refetches within a second or so.
- The last values are kept in localStorage, so a reload starts with them. `bootstrap` values cover the very first load.
- Visitors without a key get a stable random id, so rollouts and experiments stay sticky.
- Reading an experiment flag logs one exposure per user and variation. Events are batched and sent every 10 seconds and when the page is hidden.
- `override(key, value)` forces a value in this tab only (the diagnostics panel uses it). Turn it off with `allowOverrides: false`.
- With `withFlags()`, flag values and experiment assignments are added to bug reports and to the diagnostics panel through `ENSURE_CONTEXT_CONTRIBUTORS`. Standalone apps can call `EnsureFlags.reportContext()` themselves.

## Use flags in .NET

```csharp
builder.Services.AddEnsure().AddFlagsClient(o =>
{
    o.BaseUrl = "https://flags.example.com";
    o.SdkKey = builder.Configuration["Flags:ServerKey"]!;   // srv-…, keep it secret
    o.BootstrapFile = "flags-fallback.json";                // optional: used if the service is down at startup
}, ctx => ctx.Enrich = (http, c) => c.Kind("org", http.User.FindFirst("tid")?.Value ?? "none"));

app.MapPost("/orders", (IRequestFlags flags) => flags.IsEnabled("orders.v2") ? … : …);
app.MapGet("/beta", () => …).RequireFlag("beta.area");      // 404 unless on for this caller
```

The server SDK downloads the ruleset once, keeps it current over SSE (polling as a fallback, with ETags) and evaluates in memory, so a flag check costs microseconds and keeps working if the service goes away. `IRequestFlags` builds the context from the signed-in user (`sub`, email, name, roles), so the diagnostics persona switcher changes what you see. For tests, `FeatureFlagsClient.FromRuleset(...)` gives an offline client.

## Rules

Evaluation order: **off** → **prerequisites** → **individual targets** → **rules, top to bottom** → **everyone else**.

- Conditions: is one of, contains, starts/ends with, matches regex, < ≤ > ≥, before/after (dates), semver = < >, is in segment. Each can be negated. A missing attribute never matches, even negated.
- Attributes: `country` means `user.country`; `org.plan` means the `org` context's `plan`.
- Percentage rollouts are sticky: murmur3 of `"{salt}.{key}"` into 100,000 buckets (0.001% steps). The salt defaults to the flag key, so the same user lands in different buckets for different flags.
- Segments are reusable groups (include and exclude lists plus rules), shared by every environment.
- Every change bumps the environment's version, writes an audit entry with before and after, and reaches connected SDKs within seconds. Several server instances stay in sync by polling versions; there's no Redis to run.
- Saves carry the version they were based on. If someone else saved in between, you get a conflict instead of overwriting them; the UI lets you rebase your edits on their version.
- Production (any environment marked "requires comment") needs a comment on every change.
- Kill switch: turns a flag off in every environment in one step.

## Entra ID users, groups and ring rollouts

Target people and Entra ID groups, and roll a flag out one group at a time: core stakeholders first, then management, then recruiters, then everyone.

**1. Make segments from Entra groups.** Under **Segments**, each segment has an Entra ID card. Add groups (everyone in any of them gets in) and individual people. They are stored by object id, so renaming a group in Entra changes nothing. A segment can still mix in ordinary rules.

**2. Add a ring rollout to a flag.** On the flag, **+ Ring rollout**, then add the segments in order. Ring 1 gets the flag first. The card shows which rings have it, which is next, and who is still waiting.

**3. Move it along.** **Advance to …** gives the next ring the flag; **Back to …** takes it away again if something goes wrong; after the last ring, **Release to everyone** makes the rule's value the default and removes the ring rule. Each step is its own audited change (`flag.ring.advanced`, `flag.ring.rolled_back`, `flag.ring.released`), with a comment in production. Rings can differ per environment, e.g. everyone in staging while production is still at ring 1. Scripts and pipelines can do the same:

```bash
curl -X POST "$FLAGS/_ensure/flags/admin/projects/orders/flags/orders.bulk-edit/environments/production/rules/rings/rings" \
  -H "Authorization: Bearer $ENS_TOKEN" -H 'Content-Type: application/json' \
  -d '{"action":"advance","comment":"Management next"}'
```

A segment used as a ring can't be deleted, even before its turn. Under the hood a ring rule is an ordinary "in segment" rule that the server rewrites on every save, so both SDKs evaluate it without knowing about rings.

**4. Send the ids from your apps.**

- .NET: `IRequestFlags` already does. The user key is the Entra object id (`oid`, the same in every app in the tenant), and `groups`, `roles`, `email` (from `preferred_username` when there's no email) and `tenantId` are added from the token.
- Angular with MSAL: `await flags.identify(entraContext(msal.instance.getActiveAccount()?.idTokenClaims))`. Pass extra attributes as a second argument.
- Turn on the groups claim in the app registration (**Token configuration → Add groups claim → Security groups**). Entra leaves groups out of tokens for users in more than 200 groups; add them in `AddFlagsClient(..., ctx => ctx.Enrich = ...)` from Graph if that applies to you.
- What the browser sends decides what someone sees, not what they may do. Keep authorization on the server.
- With the diagnostics panel, switching persona swaps the user's groups, so you can check each ring without extra accounts.

**Search the directory by name (optional).** Without this, the pickers take pasted object ids. With it, editors search Entra users and groups by name. Create an app registration with the Microsoft Graph application permissions `User.Read.All` and `GroupMember.Read.All` (admin consent), and a client secret, then set:

| Setting | Notes |
| --- | --- |
| `Ensure:Flags:Entra:TenantId` | Directory (tenant) id |
| `Ensure:Flags:Entra:ClientId` | Application (client) id |
| `Ensure:Flags:Entra:ClientSecret` | Keep it in an environment variable or secret store (`Ensure__Flags__Entra__ClientSecret`) |
| `Ensure:Flags:Entra:GraphBaseUrl` | Defaults to `https://graph.microsoft.com/v1.0` |

Directory lookups are only used to show names in the admin UI. Evaluation never calls Graph.

## Many projects

Make one project per app. Each has its own flags, segments, environments, SDK keys and audit log, and the project switcher in the sidebar moves between them.

- **All projects** shows every project with its flag and segment counts, running experiments, environments (green when an SDK is connected now) and the last change.
- **New project** can start empty or as a copy of another project: its segments (the usual Entra groups), and optionally its flags, switched off and without rules.
- **Copy to** on a segment or a flag (in its settings) copies it into another project. Segments it depends on come along; keys that already exist there are left alone. Copies are independent afterwards.
- Rename projects, rename environments, choose which ones need a comment, and add environments from the same page.

## A/B tests

An experiment is a percentage rollout with an experiment key, on a flag's fallthrough or on one rule, in one environment.

1. **Experiments → New experiment**: pick the flag, the audience (a rule or everyone else), the split, the control, and metrics. Metrics can be conversions, counts per user or means, and can be guardrails (with lower-is-better, for things like errors).
2. **Start** switches that rule to the experiment split and locks it until the experiment stops, so nobody changes the allocation mid-test.
3. The SDKs log exposures when a user actually reads the flag, and you send metrics with `track()`. Only events after a user's first exposure count.
4. **Results** shows per variation: users, the metric, lift against control, the 95% interval of the difference and the p-value. A two-proportion z-test is used for conversions and Welch's t-test for counts and means. A chi-square sample ratio mismatch check (p < 0.001) warns when exposures don't match the split, and a guardrail alert fires when a variation is significantly worse.
5. **Stop** and choose the variation that the audience gets from then on.

These are fixed-horizon tests: decide the sample size first and don't stop as soon as something turns significant. Sequential testing and CUPED are planned follow-ups.

## Access

| Who | How |
| --- | --- |
| Apps | SDK keys per environment. `cli-…` client keys are public and can only evaluate for a given context. `srv-…` server keys download full rulesets and are stored hashed. |
| People and scripts | Access tokens (`ens_…`) with a role: Viewer, Editor or Owner. Only owners manage tokens and SDK keys. |
| Your identity provider (optional) | Set `Auth:Oidc:Authority` (and `Audience`) to accept JWT bearer tokens. Roles: `Ensure.Access` to view, `Ensure.Flags.Editor` to edit, `Ensure.Flags.Owner` for everything. Sign-in from the admin UI itself (OIDC code flow) is a planned follow-up; today the UI uses access tokens. |

In Development, anonymous requests are treated as Owner so you can try it without setup. Turn that off with `Ensure:AllowAnonymousInDevelopment=false`.

## Configuration

| Setting | Default | Notes |
| --- | --- | --- |
| `ConnectionStrings:Flags` | `Data Source=ensure-flags.db` | Postgres or SQLite connection string |
| `Ensure:Flags:Database:Provider` | `sqlite` (`postgres` in the image) | `postgres` or `sqlite` |
| `Ensure:Flags:BootstrapToken` | none | First Owner token. Must start with `ens_`. Only used while there are no tokens. |
| `Ensure:Flags:SeedDemo` | true in Development | Creates the "Storefront demo" project when the database is empty |
| `Ensure:Flags:VersionPollSeconds` | 3 | How quickly changes made on another instance reach this one's SDK streams |
| `Ensure:Flags:Entra:*` | none | Optional Graph access for searching Entra users and groups (see above) |
| `Auth:Oidc:Authority`, `Audience`, `RoleClaim` | none, none, `roles` | Optional JWT bearer sign-in |

The schema is created on startup (`EnsureCreated`). EF migrations will replace that before the first schema change.

## Defaults this build chose

The plan left these open; this build went with the plan's defaults:

- Admin UI: design C (rule builder with live preview) in the Dracula theme.
- Postgres for real deployments, SQLite for local runs and tests.
- One organisation with many projects; each project has Development, Staging and Production to start.
- Access tokens plus optional OIDC JWT. OIDC sign-in inside the UI comes later.
- Its own SDK API first; an OpenFeature provider can come later.
- Angular 20+ standalone APIs and signals; .NET libraries on net8.0, the server on net10.0.
- Events (exposures, metrics, usage) stored in the flags database; no external analytics needed.
- Frequentist statistics (z-test and Welch), with sequential testing and CUPED later.
- No approval workflow yet: production changes need a comment instead.
