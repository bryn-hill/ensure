import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { BugReporter } from '@ensure/bug-reporter';
import { DiagnosticsHost, EnsureIdentity } from '@ensure/diagnostics';
import { EnsureFlagDirective, EnsureFlags } from '@ensure/flags';
import { EnsureFeatureDirective } from '@ensure/analytics';
import { firstValueFrom } from 'rxjs';

interface Product { id: number; name: string; price: number; rating: number }
interface Me { authenticated: boolean; key: string; name?: string; email?: string; roles: string[] }
interface ServerFlag { key: string; value: unknown; variation: number | null; reason: string; ruleId?: string | null; experiment?: string | null }
interface ServerFlags { initialized: boolean; rulesetVersion: number; flags: ServerFlag[] }
interface Simulation { visitors: number; byVariation: Record<string, { users: number; conversions: number }> }

@Component({
  selector: 'app-root',
  imports: [FormsModule, EnsureFlagDirective, EnsureFeatureDirective],
  template: `
    <header class="top">
      <div class="brand"><span class="logo"></span>Acme Outfitters <small>Ensure playground</small></div>
      <nav class="top-nav">
        <a href="/flags-admin/" target="_blank">Flags admin</a>
        <a href="/_ensure/bug-reports/dashboard" target="_blank">Bug reports</a>
        <a href="/_ensure/analytics/dashboard" target="_blank">Analytics</a>
        <button type="button" class="link" (click)="openPanel()">Diagnostics <kbd>Ctrl Shift D</kbd></button>
      </nav>
      <div class="who">
        <span>{{ me()?.name ?? 'Signed out' }}</span>
        <span class="persona" [class.on]="!!identity.persona()">{{ identity.persona()?.name ?? 'Your own roles' }}</span>
      </div>
    </header>

    <div class="banner">{{ banner() }}</div>

    <main>
      <section class="intro">
        <h1>Try every Ensure tool on one page</h1>
        <ol>
          <li><b>Switch persona</b> in the diagnostics panel (Identity tab). The banner, refund button, beta strip and the server's flags all follow it.</li>
          <li><b>Change a flag</b> in the <a href="/flags-admin/" target="_blank">flags admin</a>. This page updates within a couple of seconds, no reload.</li>
          <li><b>Run the A/B test</b>: simulate visitors below, then open Experiments → Checkout button in the admin for results.</li>
          <li><b>See what gets used</b>: click around, then press <kbd>Alt Shift H</kbd> for the click heatmap on this page, or open the <a href="/_ensure/analytics/dashboard" target="_blank">analytics dashboard</a> for feature usage by role.</li>
          <li><b>Report a bug</b> with the button bottom left (or Ctrl Shift B). The screenshot is scrambled before it leaves the browser, and the report carries your flags and experiment.</li>
        </ol>
      </section>

      <div class="grid">
        <!-- FLAGS + A/B -->
        <section class="card">
          <h2>Feature flags and A/B test</h2>
          <p class="muted">You are visitor <code>{{ visitorKey() }}</code>. The <code>{{ 'checkout.button-style' }}</code> experiment puts you in
            <b>{{ buttonStyle() }}</b>.</p>
          <div class="row">
            <button type="button" ensureFeature="checkout.complete" class="checkout" [class.bold]="buttonStyle() === 'bold'" (click)="checkout()">Complete checkout</button>
            <button type="button" (click)="newVisitor()">Be a new visitor</button>
            <button type="button" (click)="beMe()" [disabled]="visitorKey() === me()?.key">Back to me</button>
          </div>
          <div class="row">
            <button type="button" ensureFeature="experiment.simulate" (click)="simulate(500)" [disabled]="simulating()">Simulate 500 visitors</button>
            @if (simulation(); as s) {
              <span class="muted">
                @for (v of variationsOf(s); track v.name) { {{ v.name }}: {{ v.conversions }}/{{ v.users }} converted. }
              </span>
            }
          </div>

          <h3>Browser vs server</h3>
          <p class="muted">Browser values come from <code>&#64;ensure/flags</code>; server values from the .NET SDK for your signed-in identity and persona (not the simulated visitor).
            Overrides from the diagnostics Flags tab only change the browser.</p>
          <table>
            <thead><tr><th>Flag</th><th>Browser</th><th>Server</th><th>Why (server)</th></tr></thead>
            <tbody>
              @for (row of flagRows(); track row.key) {
                <tr>
                  <td><code>{{ row.key }}</code></td>
                  <td>{{ show(row.browser) }} @if (row.overridden) { <span class="tag">override</span> }</td>
                  <td>{{ show(row.server) }}</td>
                  <td class="muted">{{ row.reason }}</td>
                </tr>
              }
            </tbody>
          </table>
          <button type="button" (click)="loadServerFlags()">Refresh server flags</button>
        </section>

        <!-- DIAGNOSTICS -->
        <section class="card">
          <h2>Diagnostics</h2>
          <p class="muted">Each button makes the API do something worth seeing in the panel's Trace, Network, Logs and Errors tabs.</p>
          <div class="actions">
            <button type="button" ensureFeature="products.load" (click)="loadProducts()">Load products</button>
            <button type="button" ensureFeature="products.search" (click)="search()">Search “acme” (N+1)</button>
            <button type="button" ensureFeature="orders.place" (click)="placeOrder()">Place order (PII in logs)</button>
            <button type="button" (click)="boom()">Server exception</button>
            <button type="button" (click)="clientError()">Browser exception</button>
          </div>

          <h3>Refunds</h3>
          <p class="muted">Needs the <code>CanRefund</code> policy and the <code>refunds.enabled</code> flag, both role based.</p>
          <div class="row">
            <button type="button" *ensureFlag="'refunds.enabled'; else noRefunds" ensureFeature="orders.refund" class="primary" (click)="refund()">Refund last order</button>
            <ng-template #noRefunds><span class="muted">Refund button hidden by <code>refunds.enabled</code>.</span></ng-template>
            <button type="button" (click)="refund()">Call the refund API anyway</button>
          </div>

          @if (status()) { <p class="status" [class.bad]="statusBad()">{{ status() }}</p> }

          <ul class="products">
            @for (p of products(); track p.id) {
              <li><span>{{ p.name }}</span><span>£{{ p.price }}</span>
                @if (showRatings()) { <span class="rating">★ {{ p.rating.toFixed(1) }}</span> }</li>
            }
          </ul>
          <div class="beta" *ensureFlag="'beta.recommendations'">Beta: people who bought a kettle also bought the Acme toaster.</div>
        </section>

        <!-- BUG REPORTER -->
        <section class="card">
          <h2>Bug reporter</h2>
          <p class="muted">Make something go wrong, then report it. Console output, failed requests and errors are attached automatically.</p>
          <div class="account">
            <div><small>Payout account</small><div class="account-number">GB29 NWBK 6016 1331 9268 19</div></div>
            <div><small>Balance</small><div class="big">£12,480.00</div></div>
          </div>
          <label>Email <input name="email" [(ngModel)]="email" /></label>
          <label>Card number <input name="card" [(ngModel)]="card" /></label>
          <label>Password <input name="pw" type="password" value="hunter2-secret" /></label>
          <div class="actions">
            <button type="button" ensureFeature="currency.convert" (click)="convertCurrency()">Convert currency (503)</button>
            <button type="button" (click)="clientError()">Throw an error</button>
            <button type="button" ensureFeature="bug-report.open" class="primary" (click)="reporter.open()">Report a bug</button>
          </div>
          <p class="muted">Triage reports at <a href="/_ensure/bug-reports/dashboard" target="_blank">/_ensure/bug-reports/dashboard</a>.</p>
        </section>
      </div>
    </main>
  `,
})
export class App {
  private readonly http = inject(HttpClient);
  private readonly flags = inject(EnsureFlags);
  protected readonly identity = inject(EnsureIdentity);
  protected readonly reporter = inject(BugReporter);
  private readonly diagnostics = inject(DiagnosticsHost);

  protected readonly me = signal<Me | null>(null);
  protected readonly visitorKey = signal<string>('');
  protected readonly products = signal<Product[]>([]);
  protected readonly status = signal('');
  protected readonly statusBad = signal(false);
  protected readonly serverFlags = signal<ServerFlags | null>(null);
  protected readonly simulation = signal<Simulation | null>(null);
  protected readonly simulating = signal(false);
  protected email = 'jane.cooper@acme.example';
  protected card = '4242 4242 4242 4242';

  protected readonly banner = this.flags.value('banner.message', 'Welcome');
  protected readonly buttonStyle = this.flags.value('checkout.button-style', 'classic');
  protected readonly showRatings = this.flags.bool('products.show-ratings', true);

  protected readonly flagRows = computed(() => {
    const server = new Map((this.serverFlags()?.flags ?? []).map((f) => [f.key, f]));
    const browser = new Map(this.flags.flags().map((f) => [f.key, f]));
    const keys = [...new Set([...server.keys(), ...browser.keys()])].sort();
    return keys.map((key) => {
      const s = server.get(key);
      const b = browser.get(key);
      return {
        key,
        browser: b?.value,
        overridden: b?.source === 'override',
        server: s?.value,
        reason: s ? [s.reason, s.ruleId && `rule “${s.ruleId}”`, s.experiment && `experiment ${s.experiment}`].filter(Boolean).join(', ') : '',
      };
    });
  });

  constructor() {
    // Whenever the persona changes, ask the server who we are now and identify to the flags SDK with that, so
    // browser-side rules (roles is one of ...) follow the persona just like the server's do.
    effect(() => {
      this.identity.persona();
      untracked(() => void this.reidentify());
    });
    // Live flag updates (from the admin UI) bump the version; refresh the server column with them.
    effect(() => {
      this.flags.version();
      untracked(() => this.loadServerFlags());
    });
    this.loadProducts();
  }

  private async reidentify(visitor?: string) {
    try {
      const me = await firstValueFrom(this.http.get<Me>('/api/me'));
      this.me.set(me);
      const key = visitor ?? me.key;
      this.visitorKey.set(key);
      await this.flags.identify({ user: { key, name: me.name, email: me.email, roles: me.roles, anonymous: !me.authenticated } });
    } catch {
      this.me.set(null);
    }
    this.loadServerFlags();
  }

  protected newVisitor() {
    void this.reidentify(`visitor-${Math.random().toString(36).slice(2, 8)}`);
  }

  protected beMe() {
    void this.reidentify();
  }

  protected checkout() {
    this.http.post<{ id: number; total: number }>('/api/orders', { productIds: [1, 3] }).subscribe({
      next: (o) => {
        this.flags.track('checkout.completed');
        this.ok(`Order ${o.id} placed (£${o.total}) with the ${this.buttonStyle()} button. Conversion tracked.`);
      },
      error: (e) => this.fail(e),
    });
  }

  protected simulate(visitors: number) {
    this.simulating.set(true);
    this.http.post<Simulation>(`/api/experiment/simulate?visitors=${visitors}`, {}).subscribe({
      next: (s) => { this.simulation.set(s); this.simulating.set(false); },
      error: (e) => { this.simulating.set(false); this.fail(e); },
    });
  }

  protected variationsOf(s: Simulation) {
    return Object.entries(s.byVariation).map(([name, v]) => ({ name, ...v }));
  }

  protected loadServerFlags() {
    this.http.get<ServerFlags>('/api/server-flags').subscribe({ next: (f) => this.serverFlags.set(f), error: () => {} });
  }

  protected loadProducts() {
    this.http.get<Product[]>('/api/products').subscribe((p) => this.products.set(p));
  }

  protected search() {
    this.http.get<Product[]>('/api/products/search', { params: { q: 'acme' } }).subscribe((p) => {
      this.products.set(p);
      this.ok(`${p.length} products match “acme”. Open the Trace tab to see the N+1 hint.`);
    });
  }

  protected placeOrder() {
    this.http
      .post<{ id: number }>('/api/orders', { productIds: [1, 2, 3], customerEmail: 'bryn@example.com', cardNumber: '4111 1111 1111 1111' })
      .subscribe({ next: (o) => this.ok(`Order ${o.id} saved. The email and card in the server log are masked in the panel.`), error: (e) => this.fail(e) });
  }

  protected refund() {
    this.http.post('/api/orders/refund', {}).subscribe({
      next: () => this.ok('Refunded.'),
      error: (e: HttpErrorResponse) =>
        this.fail(e, e.status === 403 ? 'The CanRefund policy said no for this persona.' : e.status === 404 ? 'refunds.enabled is off for this caller.' : undefined),
    });
  }

  protected boom() {
    this.http.get('/api/boom').subscribe({ error: (e) => this.fail(e, 'The server threw. See the Errors tab.') });
  }

  protected convertCurrency() {
    console.warn('currency missing on row 2, defaulting to GBP');
    this.http.get('/api/rates', { params: { base: 'GBP' } }).subscribe({ error: (e) => { console.error('Rates service failed'); this.fail(e); } });
  }

  protected clientError() {
    const order: { lines?: { qty: number }[] } = {};
    console.warn('About to read lines of an empty order');
    this.status.set(String(order.lines![0].qty));
  }

  protected openPanel() {
    this.diagnostics.open();
  }

  protected show(v: unknown): string {
    return v === undefined ? '–' : typeof v === 'string' ? v : JSON.stringify(v);
  }

  private ok(message: string) {
    this.statusBad.set(false);
    this.status.set(message);
  }

  private fail(e: HttpErrorResponse, message?: string) {
    this.statusBad.set(true);
    this.status.set(`${e.status} ${e.statusText || 'error'}${message ? `: ${message}` : ''}`);
  }
}
