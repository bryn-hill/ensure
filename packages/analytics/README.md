# Ensure analytics

Internal product analytics for Angular + .NET apps: which features get used, by which Entra ID roles, on which
pages, and where people click. Self-hosted in your own database, with no personal data collected and an
anonymised mode for when names shouldn't be stored either.

![Overview](../../docs/analytics/overview.png)

## What you get

- **Feature usage.** Mark a button or link as a feature and every click counts. The dashboard shows users,
  adoption (share of active users), uses, trend against the previous period, top roles and last use. Features
  you list as known but nobody used are flagged as unused.
- **Heatmaps.** Every click is recorded by element and position. Press **Alt+Shift+H** in the app (Ensure access
  only) to see the heatmap drawn over the live page with click counts on the busiest elements. The dashboard
  also shows click density and the most-clicked elements per page.
- **Pages.** Views, users, clicks and feature uses per route template (`/orders/:id`).
- **Splits.** Filter everything by app, environment, role, device (desktop, tablet, mobile) and flag value, so
  you can compare usage between A/B variants from `@ensure/flags`.
- **Users.** Most active users, their roles and active days, and a button to erase everything about one person.

| Feature detail | Heatmap over the live page |
| --- | --- |
| ![Features](../../docs/analytics/features.png) | ![Overlay](../../docs/analytics/overlay.png) |

## Set up

.NET (any EF Core provider; tables are created on start):

```csharp
builder.Services.AddEnsure(o => o.AppName = "Orders")
    .AddAnalytics(db => db.UseNpgsql(cs), o =>
    {
        o.Anonymize = false;                    // true: hashed ids, no names
        o.KnownFeatures.Add("orders.export");   // shows as "unused" when nobody uses it
    });

app.UseAuthentication();   // before MapEnsure, so events are tied to the signed-in user
app.MapEnsure();           // /_ensure/analytics/...
```

Angular:

```ts
provideHttpClient(withInterceptors([ensureInterceptor])),
provideEnsure({ appName: 'Orders' }, withAnalytics(), withFlags({ clientKey: '…' })),
```

Mark features in templates, either way:

```html
<button ensureFeature="orders.bulk-edit">Bulk edit</button>
<button data-ensure-feature="orders.export" data-ensure-action="csv">Export</button>
```

Or from code: `inject(EnsureAnalytics).feature('orders.export', 'csv')`, and from .NET:
`await tracker.FeatureAsync("orders.export", "csv")` with `IAnalyticsTracker`.

Name features `area.thing` (`orders.bulk-edit`). Names holding an email or a number of three or more digits are
refused, so a feature can never be named after a record or a person.

The dashboard is at `/_ensure/analytics/dashboard`. Like the other tools it is open in Development and needs one of
`EnsureOptions.AccessRoles` (default `Ensure.Access`) elsewhere; outside that, it answers 404.

## Privacy (POPIA)

Analytics is designed so personal information never gets stored, even by mistake:

| What | How it is kept out |
| --- | --- |
| Page text, input values, titles | Never read. Clicks are described by tag, stable attributes (`data-ensure-feature`, `data-testid`, ids without digits) and position among siblings. |
| Ids in URLs | Routes are stored as templates. Anything id-like (GUIDs, numbers, emails, tokens) becomes `:id`, query strings and fragments are dropped. |
| Event properties | Keys that sound personal or secret (name, email, phone, address, id number, password, token…) are dropped. Values are scrubbed for emails, card numbers, SA ID numbers, phone numbers and long numbers. |
| Who the user is | Taken from the server's own Entra ID sign-in (`oid`), never from the browser. Diagnostics personas don't change it. |
| Screenshots | None. The heatmap is drawn over whatever the viewer already sees. |

Both sides apply these rules: the Angular package doesn't collect it, and the .NET side checks again.

**Named or anonymised.** By default the dashboard shows names from Entra ID, since this is for internal users.
Set `Anonymize = true` and users are stored under a keyed hash of their object id instead, with no names. Switching
it on rewrites names and ids already stored on the next start. Roles are kept either way; use `RoleAllowList` if a
role would identify one person.

**Erasure.** "Delete data" on the Users tab, or `DELETE /_ensure/analytics/users/{key}`, removes every event for that
person. In anonymised mode you can pass their Entra object id; it is hashed to find their rows.

**Retention.** Raw events older than `RetentionDays` (default 90) are deleted daily.

## Options

| .NET `AnalyticsOptions` | Default | |
| --- | --- | --- |
| `Anonymize` | `false` | Hashed user ids, no names |
| `AnonymizationKey` | generated, kept in the database | Set it when several hosts share a database |
| `RecordRoles` / `RoleAllowList` | `true` / all roles | Which Entra app roles are stored |
| `KnownFeatures` | empty | Features to report as unused when nobody uses them |
| `RequireAuthenticatedUser` | `false` | Drop events from signed-out visitors |
| `IngestApiKeys` | empty (open) | Required `X-Ensure-Key` values |
| `RetentionDays` | `90` | 0 keeps everything |

| Angular `withAnalytics({...})` | Default | |
| --- | --- | --- |
| `pageViews` | `true` | A page view per router navigation |
| `clicks` | `true` | Click positions for heatmaps (feature clicks are always counted) |
| `sampleRate` | `1` | Share of sessions that send anything |
| `ignore` | `[]` | Selectors whose clicks are never recorded (`[data-ensure-ignore]` always is) |
| `routeOf` | matched Angular route | Custom URL → route mapping |
| `overlay` / `overlayHotkey` | `true` / `alt+shift+h` | The in-app heatmap; `?ensure-heatmap=1` opens it too |

## API

All under `/_ensure/analytics`. Read endpoints take `from`, `to` (yyyy-mm-dd), `app`, `environment`, `role`,
`variant` (`flag=value`) and `device`.

| | |
| --- | --- |
| `POST /events` | Ingest a batch (the Angular package does this) |
| `GET /client-config` | Whether the current user may see the heatmap |
| `GET /overview`, `/features`, `/features/{key}`, `/pages`, `/heatmap?route=`, `/users`, `/facets` | Dashboard data |
| `DELETE /users/{key}` | Erase one user |

## Storage

One table of raw events (`EnsureAnalyticsEvents`), plus `EnsureAnalyticsUsers` and `EnsureAnalyticsSettings`.
Queries run on the raw events with indexes on app/day, route, feature and user, which is comfortable into the low
millions of events. If you outgrow that, daily rollups are the next step.
