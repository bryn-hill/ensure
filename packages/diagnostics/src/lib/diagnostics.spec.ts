import { HttpClient, HttpRequest, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ENSURE_CONTEXT_CONTRIBUTORS, EnsureCapture, NetworkEntry, UserAction, ensureInterceptor, provideEnsure } from '@ensure/core';
import { TraceDetail } from './api';
import { matchesHotkey } from './diagnostics-host';
import { EnsureIdentity } from './identity';
import { withDiagnostics } from './options';
import { EnsureDiagnosticsPanel } from './panel.component';
import { buildWaterfall, formatMs } from './waterfall';

const BASE = '/_ensure/diagnostics';

function setup(extra: unknown[] = []) {
  sessionStorage.removeItem('ensure-persona');
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(),
      provideHttpClient(withInterceptors([ensureInterceptor])),
      provideHttpClientTesting(),
      provideEnsure({ appName: 'Spec app', environment: 'Test' }, withDiagnostics({ enabled: false, pollMs: 60_000 })),
      ...(extra as never[]),
    ],
  });
  return { backend: TestBed.inject(HttpTestingController), http: TestBed.inject(HttpClient) };
}

describe('buildWaterfall', () => {
  const action: UserAction = { id: 'a1', timestamp: 1000, traceId: 't'.repeat(32), kind: 'click', label: 'Click', url: '/', requestIds: ['r1'] };
  const req: NetworkEntry = {
    id: 'r1',
    timestamp: 1010,
    method: 'POST',
    url: '/api/orders',
    spanId: 'browserspan00001',
    durationMs: 300,
    status: 200,
    serverTraceId: action.traceId,
    requestHeaders: {},
    pending: false,
  };
  // Server clock is 5 s ahead of the browser.
  const detail: TraceDetail = {
    summary: { traceId: action.traceId, name: 'POST /api/orders', start: '', durationMs: 200, spanCount: 3, dbCount: 1, errorCount: 0 },
    hints: [],
    logs: [],
    spans: [
      { traceId: action.traceId, spanId: 'server', parentSpanId: 'browserspan00001', name: 'POST /api/orders', kind: 'http-server', start: new Date(6060).toISOString(), durationMs: 200, status: 'unset', tags: {} },
      { traceId: action.traceId, spanId: 'db1', parentSpanId: 'server', name: 'INSERT', kind: 'db', start: new Date(6100).toISOString(), durationMs: 40, status: 'ok', tags: {} },
      { traceId: action.traceId, spanId: 'out', parentSpanId: 'server', name: 'GET payments', kind: 'http-client', start: new Date(6150).toISOString(), durationMs: 60, status: 'unset', tags: {} },
    ],
  };

  it('nests server spans under the browser request that caused them, centred to cancel clock skew', () => {
    const wf = buildWaterfall(action, [req], detail);
    expect(wf.rows.map((r) => [r.kind, r.depth])).toEqual([
      ['browser-http', 0],
      ['http-server', 1],
      ['db', 2],
      ['http-client', 2],
    ]);
    const server = wf.rows[1];
    // request runs 10..310; server (200 ms) centred inside starts at 60.
    expect(server.startMs).toBe(60);
    expect(wf.rows[2].startMs).toBe(100);
    expect(wf.totalMs).toBe(310);
    expect(wf.unjoined).toBe(0);
  });

  it('counts requests the server did not join', () => {
    const wf = buildWaterfall(action, [{ ...req, serverTraceId: undefined }], null);
    expect(wf.unjoined).toBe(1);
  });

  it('formats durations', () => {
    expect(formatMs(12.4)).toBe('12 ms');
    expect(formatMs(1530)).toBe('1.5 s');
    expect(formatMs(undefined)).toBe('…');
  });
});

describe('matchesHotkey', () => {
  it('matches exact modifiers only', () => {
    const ev = (init: KeyboardEventInit) => new KeyboardEvent('keydown', init);
    expect(matchesHotkey(ev({ key: 'D', ctrlKey: true, shiftKey: true }), 'ctrl+shift+d')).toBeTrue();
    expect(matchesHotkey(ev({ key: 'd', ctrlKey: true }), 'ctrl+shift+d')).toBeFalse();
    expect(matchesHotkey(ev({ key: 'd', ctrlKey: true, shiftKey: true, altKey: true }), 'ctrl+shift+d')).toBeFalse();
  });
});

describe('EnsureIdentity', () => {
  it('sends the persona header on app requests and exposes persona roles', () => {
    const { backend, http } = setup();
    const identity = TestBed.inject(EnsureIdentity);
    identity.set({ name: 'Billing reader', roles: ['Billing.Read'], groups: [], scopes: [], anonymous: false });

    http.get('/api/invoices').subscribe();
    const req = backend.expectOne('/api/invoices');
    expect(req.request.headers.get('x-ensure-persona')).toBe('Billing reader');
    req.flush([]);

    expect(identity.hasRole('Billing.Read', ['Admin'])).toBeTrue();
    expect(identity.hasRole('Admin', ['Admin'])).toBeFalse();
    identity.set(null);
    expect(identity.hasRole('Admin', ['Admin'])).toBeTrue();
    expect(identity.decorator(new HttpRequest('GET', '/x')).headers.has('x-ensure-persona')).toBeFalse();
  });
});

describe('EnsureDiagnosticsPanel', () => {
  async function render(extra: unknown[] = []) {
    const ctx = setup(extra);
    const fixture = TestBed.createComponent(EnsureDiagnosticsPanel);
    fixture.componentInstance.open.set(true);
    await fixture.whenStable();
    const root = fixture.nativeElement.shadowRoot as ShadowRoot;
    ctx.backend.match(`${BASE}/logs?take=500`).forEach((r) => r.flush([]));
    return { ...ctx, fixture, root };
  }

  it('lists user actions with their requests and shows the joined server timeline', async () => {
    const { fixture, root, backend, http } = await render();
    const capture = TestBed.inject(EnsureCapture);
    const action = capture.startAction('click', 'Click “Save order”');
    http.post('/api/orders', { qty: 2 }).subscribe();
    const req = backend.expectOne('/api/orders');
    const spanId = req.request.headers.get('traceparent')!.split('-')[2];
    req.flush({ id: 1 }, { headers: { 'x-ensure-trace-id': action.traceId, 'Server-Timing': 'app;dur=40' } });
    await fixture.whenStable();

    const traceReq = backend.match((r) => r.url === `${BASE}/traces/${action.traceId}`);
    expect(traceReq.length).toBeGreaterThan(0);
    traceReq.forEach((r) =>
      r.flush({
        summary: { traceId: action.traceId, name: 'POST /api/orders', start: new Date().toISOString(), durationMs: 40, spanCount: 1, dbCount: 0, errorCount: 0 },
        spans: [{ traceId: action.traceId, spanId: 'srv', parentSpanId: spanId, name: 'POST /orders', kind: 'http-server', start: new Date().toISOString(), durationMs: 40, status: 'unset', tags: {} }],
        logs: [],
        hints: [{ severity: 'warning', code: 'n-plus-one', message: 'Possible N+1: the same query ran 6 times' }],
      } satisfies TraceDetail),
    );
    await fixture.whenStable();

    expect(root.textContent).toContain('Click “Save order”');
    expect(root.textContent).toContain('POST /api/orders');
    expect(root.textContent).toContain('POST /orders');
    expect(root.textContent).toContain('Possible N+1');
    fixture.destroy();
  });

  it('switches persona from the Identity tab and sends it on later requests', async () => {
    const { fixture, root, backend, http } = await render();
    fixture.componentInstance.tab.set('identity');
    await fixture.whenStable();

    backend.expectOne(`${BASE}/identity`).flush({
      real: { authenticated: true, name: 'bryn', roles: ['Admin'], groups: [], scopes: [], claims: [] },
      effective: { authenticated: true, name: 'bryn', roles: ['Admin'], groups: [], scopes: [], claims: [] },
      canImpersonate: true,
      switchingAllowedHere: true,
      impersonationRole: 'Diagnostics.Impersonate',
      personas: [{ name: 'Support agent', roles: ['Orders.Read'], groups: [], scopes: [], anonymous: false }],
      policies: [],
    });
    await fixture.whenStable();

    const button = [...root.querySelectorAll<HTMLButtonElement>('button.persona')].find((b) => b.textContent!.includes('Support agent'))!;
    button.click();
    const sw = backend.expectOne(`${BASE}/identity/switch`);
    expect(sw.request.body).toEqual({ persona: 'Support agent' });
    sw.flush({ persona: 'Support agent' });
    await fixture.whenStable();
    backend.match(() => true).forEach((r) => r.flush(r.request.url.endsWith('/check') ? [] : {}));

    http.get('/api/orders').subscribe();
    expect(backend.expectOne('/api/orders').request.headers.get('x-ensure-persona')).toBe('Support agent');
    expect(root.textContent).toContain('Reload page');
    fixture.destroy();
  });

  it('shows browser errors with a count on the tab', async () => {
    const { fixture, root } = await render();
    TestBed.inject(EnsureCapture).recordError('angular', new Error('Cannot read properties of undefined'));
    fixture.componentInstance.tab.set('errors');
    await fixture.whenStable();
    expect(root.textContent).toContain('Errors (1)');
    expect(root.textContent).toContain('Cannot read properties of undefined');
    fixture.destroy();
  });

  it('shows context from other tools on the Env tab', async () => {
    const { fixture, root } = await render([
      { provide: ENSURE_CONTEXT_CONTRIBUTORS, multi: true, useValue: async () => ({ flags: { 'new-checkout': true }, experiments: { pricing: 'B' } }) },
    ]);
    fixture.componentInstance.tab.set('env');
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    await fixture.whenStable();
    expect(root.textContent).toContain('FLAGS');
    expect(root.textContent).toContain('new-checkout');
    expect(root.textContent).toContain('EXPERIMENTS');
    fixture.destroy();
  });
});
