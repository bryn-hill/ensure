import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ErrorHandler, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { EnsureCapture } from './capture';
import { ENSURE_REQUEST_DECORATORS } from './config';
import { collectEnsureContext } from './context';
import { ensureInterceptor, parseServerTiming, shouldTrace } from './interceptor';
import { provideEnsure } from './provide';
import { EnsureRedactor, MASK } from './redactor';
import { RingBuffer } from './ring-buffer';
import { EnsureTrace } from './trace';

function setup(extra: unknown[] = []) {
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(),
      provideHttpClient(withInterceptors([ensureInterceptor])),
      provideHttpClientTesting(),
      provideEnsure({ appName: 'Test', redaction: { patterns: [{ name: 'order', regex: /ORD-\d+/ }] } }),
      ...(extra as never[]),
    ],
  });
  return {
    http: TestBed.inject(HttpClient),
    backend: TestBed.inject(HttpTestingController),
    capture: TestBed.inject(EnsureCapture),
    trace: TestBed.inject(EnsureTrace),
  };
}

describe('RingBuffer', () => {
  it('keeps the newest items, oldest first', () => {
    const b = new RingBuffer<number>(3);
    [1, 2, 3, 4, 5].forEach((n) => b.push(n));
    expect(b.toArray()).toEqual([3, 4, 5]);
    expect(b.size).toBe(3);
    b.clear();
    expect(b.toArray()).toEqual([]);
  });
});

describe('EnsureRedactor', () => {
  let redactor: EnsureRedactor;
  beforeEach(() => {
    setup();
    redactor = TestBed.inject(EnsureRedactor);
  });

  it('removes tokens, emails, cards and key=value secrets', () => {
    const out = redactor.redactText(
      'Bearer abc.def bryn@example.com 4111 1111 1111 1111 password=hunter2 eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig',
    );
    expect(out).not.toContain('abc.def');
    expect(out).not.toContain('bryn@example.com');
    expect(out).not.toContain('4111');
    expect(out).not.toContain('hunter2');
    expect(out).not.toContain('eyJhbGci');
  });

  it('applies custom patterns and keeps ordinary numbers', () => {
    expect(redactor.redactText('ORD-123 total 1234567890123')).toBe(`${MASK} total 1234567890123`);
  });

  it('masks sensitive keys deeply in JSON', () => {
    const out = redactor.redactJson({ user: { name: 'x', password: 'p', tokens: ['a'] }, note: 'mail a@b.co' });
    expect(out).toEqual({ user: { name: 'x', password: MASK, tokens: MASK }, note: 'mail [email]' } as never);
  });

  it('masks auth headers', () => {
    expect(redactor.redactHeaders({ Authorization: 'Bearer x', Accept: 'json' })).toEqual({ Authorization: MASK, Accept: 'json' });
  });
});

describe('EnsureTrace', () => {
  it('makes valid W3C ids and reuses the active action trace', () => {
    const { trace } = setup();
    const action = trace.beginAction('a1', undefined, 1000);
    expect(action.traceId).toMatch(/^[0-9a-f]{32}$/);
    expect(trace.currentTraceId(1500)).toBe(action.traceId);
    expect(trace.traceparent(action.traceId, 'b7ad6b7169203331')).toBe(`00-${action.traceId}-b7ad6b7169203331-01`);
    expect(trace.currentTraceId(1000 + 60_000)).not.toBe(action.traceId);
  });
});

describe('ensureInterceptor', () => {
  it('stamps traceparent from the active action and records a redacted entry', () => {
    const { http, backend, capture } = setup();
    const action = capture.startAction('click', 'Click “Save”');

    http.post('/api/orders', { item: 'x', password: 'secret' }, { headers: { Authorization: 'Bearer abc' } }).subscribe();
    const req = backend.expectOne('/api/orders');
    expect(req.request.headers.get('traceparent')).toMatch(new RegExp(`^00-${action.traceId}-[0-9a-f]{16}-01$`));
    expect(req.request.headers.get('x-ensure-session')).toBeTruthy();
    req.flush({ id: 7 }, { headers: { 'x-ensure-trace-id': action.traceId, 'Server-Timing': 'app;dur=12.5' } });

    const entry = capture.network().at(-1)!;
    expect(entry.pending).toBeFalse();
    expect(entry.status).toBe(200);
    expect(entry.serverTraceId).toBe(action.traceId);
    expect(entry.serverMs).toBe(12.5);
    expect(entry.actionId).toBe(action.id);
    expect(entry.requestHeaders['Authorization']).toBe(MASK);
    expect(entry.requestBody).not.toContain('secret');
    expect(capture.actions().find((a) => a.id === action.id)!.requestIds).toEqual([entry.id]);
    backend.verify();
  });

  it('leaves third-party origins alone', () => {
    const { http, backend, capture } = setup();
    http.get('https://api.thirdparty.example/x').subscribe();
    const req = backend.expectOne('https://api.thirdparty.example/x');
    expect(req.request.headers.has('traceparent')).toBeFalse();
    req.flush({});
    expect(capture.network().length).toBe(0);
  });

  it('runs request decorators on every request, including Ensure’s own', () => {
    const { http, backend } = setup([
      { provide: ENSURE_REQUEST_DECORATORS, multi: true, useValue: (r: never) => (r as { clone: (o: unknown) => never }).clone({ setHeaders: { 'x-ensure-persona': 'Reader' } }) },
    ]);
    http.get('/_ensure/diagnostics/info').subscribe();
    const req = backend.expectOne('/_ensure/diagnostics/info');
    expect(req.request.headers.get('x-ensure-persona')).toBe('Reader');
    expect(req.request.headers.has('traceparent')).toBeFalse();
    req.flush({});
  });

  it('records server errors in the error list', () => {
    const { http, backend, capture } = setup();
    http.get('/api/boom').subscribe({ error: () => undefined });
    backend.expectOne('/api/boom').flush('nope', { status: 500, statusText: 'Server Error' });
    expect(capture.network().at(-1)!.status).toBe(500);
    expect(capture.errors().at(-1)!.source).toBe('http');
  });

  it('parses Server-Timing and origin rules', () => {
    expect(parseServerTiming('db;dur=3, app;dur=41.2')).toBe(41.2);
    expect(parseServerTiming(null)).toBeUndefined();
    expect(shouldTrace('/api/x', { appName: 'a', endpoint: '/_ensure', capacity: {} as never, maxBodyLength: 1 })).toBeTrue();
    expect(
      shouldTrace('https://orders.example/api', { appName: 'a', endpoint: '/_ensure', capacity: {} as never, maxBodyLength: 1, traceOrigins: [/orders\.example/] }),
    ).toBeTrue();
  });
});

describe('EnsureCapture', () => {
  afterEach(() => TestBed.inject(EnsureCapture).uninstall());

  it('captures console output with redaction', () => {
    const { capture } = setup();
    spyOn(console, 'info').and.callThrough();
    capture.uninstall();
    capture.install();
    console.info('user bryn@example.com signed in', { ok: true });
    const last = capture.console().at(-1)!;
    expect(last.level).toBe('info');
    expect(last.message).toBe('user [email] signed in {"ok":true}');
  });

  it('routes Angular errors through the ErrorHandler', () => {
    const { capture } = setup();
    const handler = TestBed.inject(ErrorHandler);
    spyOn(console, 'error');
    handler.handleError(new TypeError('x is undefined'));
    expect(capture.errors().at(-1)!.message).toBe('TypeError: x is undefined');
  });

  it('turns clicks and navigation into actions with their own trace', () => {
    const { capture } = setup();
    capture.install();
    const button = document.createElement('button');
    button.textContent = 'Save order';
    document.body.appendChild(button);
    button.click();
    const click = capture.actions().at(-1)!;
    expect(click.label).toBe('Click “Save order”');

    history.pushState({}, '', location.pathname + '?ensure-test=1');
    const nav = capture.actions().at(-1)!;
    expect(nav.kind).toBe('navigation');
    expect(nav.traceId).not.toBe(click.traceId);
    expect(capture.navigation().at(-1)!.to).toContain('ensure-test=1');
    history.replaceState({}, '', location.pathname);
    button.remove();
  });

  it('ignores clicks inside Ensure’s own UI', () => {
    const { capture } = setup();
    capture.install();
    const host = document.createElement('div');
    host.setAttribute('data-ensure-ignore', '');
    const inner = document.createElement('button');
    host.appendChild(inner);
    document.body.appendChild(host);
    const before = capture.actions().length;
    inner.click();
    expect(capture.actions().length).toBe(before);
    host.remove();
  });

  it('produces a plain snapshot with environment info', () => {
    const { capture } = setup();
    capture.recordConsole('warn', ['careful']);
    const snap = capture.snapshot();
    expect(snap.environment.appName).toBe('Test');
    expect(snap.console.at(-1)!.message).toBe('careful');
  });
});

describe('collectEnsureContext', () => {
  it('merges sections from sync and async contributors and reports failures', async () => {
    const ctx = await collectEnsureContext([
      () => ({ flags: { checkout: true } }),
      async () => ({ flags: { search: 'v2' }, experiments: { pricing: 'B' } }),
      () => { throw new Error('boom'); },
    ]);
    expect(ctx['flags']).toEqual({ checkout: true, search: 'v2' });
    expect(ctx['experiments']).toEqual({ pricing: 'B' });
    expect(ctx['_errors']).toEqual({ 'contributor 2': 'boom' });
    expect(await collectEnsureContext(null)).toEqual({});
  });
});
