# Ensure playground

One app that wires all three Ensure tools together, so you can try every feature in a couple of minutes:
feature flags with a running A/B test, the diagnostics panel with Entra ID persona switching, and the bug reporter
with scrambled screenshots and annotations. The tools also feed each other: flags follow the persona, and flag values
and experiment assignments show up in the diagnostics panel and on every bug report.

![The playground page](../../docs/playground/playground.png)

## Run it

Pick one. Either way, open **http://localhost:5100**.

```bash
# Docker, nothing else needed
docker compose up --build

# Or locally: Node 22+ and the .NET 8 SDK (or newer)
npm ci
npm run playground
```

`npm run playground` builds the Angular libraries, the playground page and the flags admin UI, then starts the .NET
host. For hot reload while changing the page, keep the host running and use `npm run playground:dev` (port 4200,
proxied to the host on 5100).

| URL | What |
| --- | --- |
| http://localhost:5100 | The playground page |
| http://localhost:5100/flags-admin/ | Flags admin: flags, segments, experiments and results, audit log |
| http://localhost:5100/_ensure/bug-reports/dashboard | Bug report triage dashboard |
| http://localhost:5100/_ensure/analytics/dashboard | Analytics: feature usage by role, pages, heatmaps, users |
| Alt Shift H on the page | Click heatmap over the live page |
| Ctrl Shift D on the page | Diagnostics panel |
| Ctrl Shift B on the page | Bug reporter |

Data (flags, experiment events, bug reports) is kept in SQLite under `dotnet/samples/Ensure.Playground/App_Data`, or
in the `playground-data` volume with Docker. Delete it to start fresh; the flags project is seeded again on startup.

## Things to try

1. **Persona switching drives flags.** Open the diagnostics panel, go to Identity, pick **Beta tester**. The banner
   changes, a beta strip appears and the refund button disappears. The "Browser vs server" table shows the browser
   SDK and the .NET SDK agreeing. Pick **Billing reader** and press "Call the refund API anyway": 403 from the
   `CanRefund` policy.
2. **Live flag changes.** In the flags admin, turn off `products.show-ratings` in Development. The stars disappear
   from the page within a second or two, without a reload.
3. **A/B test.** Press "Simulate 500 visitors" a few times, then open Experiments → Checkout button in the admin.
   The bold button converts at 12% and classic at 9%, so after about 2,000 visitors (four presses) the results should call it.
   "Be a new visitor" changes your own visitor key, so you can see the variant flip, and "Complete checkout" tracks
   a real conversion.
4. **Overrides.** In the panel's Flags tab, flip a flag. Only this browser tab changes; the server column doesn't.
5. **Diagnostics traces.** "Search acme" does a deliberate N+1 (see the hint on the Trace tab), "Place order" logs an
   email and card number that the panel shows masked and makes an outbound HTTP call, "Server exception" lands on
   the Errors tab with its trace.
6. **Bug reports.** Press "Convert currency (503)" or "Throw an error", then "Report a bug". Text in the screenshot
   is scrambled and the payout account is blocked out before anything leaves the browser. Annotate, send, and open
   the dashboard: the report has the console, failed request, error, and the flags and experiment you had.
7. **Analytics.** The host seeds 30 days of usage and page loads by six demo users. The Performance tab shows page speed, every load per user, and each load's network tab with the server's database queries (try a demo load with the N+1 hint), plus Download HAR. Click a few buttons, then press Alt Shift H:
   the heatmap is drawn over the real page, with click counts on the most-used buttons. Open the
   [analytics dashboard](http://localhost:5100/_ensure/analytics/dashboard): Features shows adoption by role and
   lists `reports.export` as unused; pick a feature for its trend, roles and the A/B variant split. Start the host with
   `Playground__AnonymizeAnalytics=true` to see anonymised mode (names gone, ids hashed).

## What's in it

| Piece | Where |
| --- | --- |
| .NET host | `dotnet/samples/Ensure.Playground`: `Ensure.Diagnostics`, `Ensure.BugReports`, `Ensure.Flags` (the flags service, in-process) and `Ensure.Flags.Client` (the .NET SDK, pointed at itself), `Ensure.Analytics`, plus a small shop API |
| Angular page | `samples/playground`: `provideEnsure(withDiagnostics(), withFlags(), withBugReporter(), withAnalytics())` |
| Flags seed | `PlaygroundFlags.cs`: project `playground`, five flags, the `checkout-button` experiment, fixed local SDK keys |
| Analytics seed | `PlaygroundAnalytics.cs`: 30 days of demo usage the first time the analytics database is empty |
| Sign-in | `DevEntraHandler` signs everyone in as one developer with Entra-style claims, standing in for Microsoft.Identity.Web |

The SDK keys are fixed so nothing needs configuring. That is fine for a local playground and nowhere else.
