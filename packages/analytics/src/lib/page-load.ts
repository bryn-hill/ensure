import { DestroyRef, Injectable, inject } from '@angular/core';
import { NavigationEnd, NavigationStart } from '@angular/router';
import { EnsureCapture, NetworkEntry } from '@ensure/core';
import { ENSURE_ANALYTICS_OPTIONS, activeRouter } from './options';

/** One network call, like a row in the browser's network tab. Times are ms from the start of the page load. */
export interface PageLoadRequest {
  url: string;
  method: string;
  status?: number;
  type: string;
  start: number;
  duration: number;
  blocked?: number;
  dns?: number;
  connect?: number;
  tls?: number;
  wait?: number;
  receive?: number;
  transferSize?: number;
  encodedSize?: number;
  decodedSize?: number;
  cached?: boolean;
  protocol?: string;
  traceId?: string;
  spanId?: string;
  serverMs?: number;
  failed?: boolean;
}

export interface PageLoad {
  kind: 'load' | 'navigation';
  at: number;
  route: string;
  duration: number;
  ttfb?: number;
  fcp?: number;
  lcp?: number;
  domContentLoaded?: number;
  loadEvent?: number;
  truncated?: boolean;
  requests: PageLoadRequest[];
}

/** Ensure's own tooling calls are not part of the app's page load. */
const OWN_CALLS = /\/_ensure\/(analytics|diagnostics|bug-reports)\b/;

const r1 = (n: number | undefined) => (n === undefined || !isFinite(n) ? undefined : Math.round(n * 10) / 10);
const pos = (n: number) => (n > 0 ? r1(n) : undefined);

function stripQuery(url: string): string {
  return url.split(/[?#]/)[0];
}

/** Turns a Resource Timing entry into a network row (query strings are dropped here, the server templatises paths). */
export function requestFromTiming(e: PerformanceResourceTiming, origin: number): PageLoadRequest {
  const has = (a: number, b: number) => a > 0 && b > 0 && b >= a;
  const status = (e as PerformanceResourceTiming & { responseStatus?: number }).responseStatus;
  return {
    url: stripQuery(e.name),
    method: 'GET',
    status: status || undefined,
    type: e.initiatorType === 'navigation' ? 'document' : e.initiatorType || 'other',
    start: r1(e.startTime - origin)!,
    duration: r1(e.duration)!,
    blocked: has(e.startTime, e.domainLookupStart) ? pos(e.domainLookupStart - e.startTime) : undefined,
    dns: has(e.domainLookupStart, e.domainLookupEnd) ? pos(e.domainLookupEnd - e.domainLookupStart) : undefined,
    connect: has(e.connectStart, e.connectEnd) ? pos(e.connectEnd - e.connectStart) : undefined,
    tls: has(e.secureConnectionStart, e.connectEnd) ? pos(e.connectEnd - e.secureConnectionStart) : undefined,
    wait: has(e.requestStart, e.responseStart) ? pos(e.responseStart - e.requestStart) : undefined,
    receive: has(e.responseStart, e.responseEnd) ? pos(e.responseEnd - e.responseStart) : undefined,
    transferSize: e.transferSize || undefined,
    encodedSize: e.encodedBodySize || undefined,
    decodedSize: e.decodedBodySize || undefined,
    // Served from the HTTP cache: nothing transferred but a body exists (only knowable for same-origin or TAO).
    cached: e.transferSize === 0 && e.decodedBodySize > 0 ? true : undefined,
    protocol: e.nextHopProtocol || undefined,
  };
}

/**
 * Joins Resource Timing rows (timings, sizes) with the requests Ensure's interceptor saw (method, status, trace id,
 * server time). Calls the interceptor saw but the browser has no timing for (aborted, CORS) are added from capture.
 */
export function buildRequests(
  timings: PerformanceResourceTiming[],
  captured: NetworkEntry[],
  origin: number,
  timeOrigin: number,
  base: string,
): PageLoadRequest[] {
  const requests = timings.filter((t) => !OWN_CALLS.test(t.name)).map((t) => ({ t, row: requestFromTiming(t, origin) }));
  const used = new Set<NetworkEntry>();
  for (const c of captured) {
    if (OWN_CALLS.test(c.url)) continue;
    let abs: string;
    try {
      abs = stripQuery(new URL(c.url, base).href);
    } catch {
      continue;
    }
    const startedAt = c.timestamp - timeOrigin; // performance-clock ms
    let best: { row: PageLoadRequest; gap: number } | null = null;
    for (const { t, row } of requests) {
      if (row.url !== abs || (t.initiatorType !== 'fetch' && t.initiatorType !== 'xmlhttprequest')) continue;
      const gap = Math.abs(t.startTime - startedAt);
      if (gap < 250 && (!best || gap < best.gap) && !row.traceId) best = { row, gap };
    }
    if (best) {
      Object.assign(best.row, {
        method: c.method,
        status: c.status || best.row.status,
        traceId: c.traceId,
        spanId: c.spanId,
        serverMs: c.serverMs,
        failed: c.status === 0 || !!c.error || undefined,
      });
      used.add(c);
    }
  }
  const extra = captured
    .filter((c) => !used.has(c) && !c.pending && !OWN_CALLS.test(c.url) && c.timestamp - timeOrigin >= origin)
    .map(
      (c): PageLoadRequest => ({
        url: stripQuery(c.url),
        method: c.method,
        status: c.status || undefined,
        type: 'fetch',
        start: r1(c.timestamp - timeOrigin - origin)!,
        duration: r1(c.durationMs ?? 0)!,
        traceId: c.traceId,
        spanId: c.spanId,
        serverMs: c.serverMs,
        failed: c.status === 0 || !!c.error || undefined,
      }),
    );
  return [...requests.map((x) => x.row), ...extra].sort((a, b) => a.start - b.start);
}

interface Pending {
  kind: 'load' | 'navigation';
  origin: number; // performance.now() clock
  at: number;
  route?: string;
  ended: boolean;
  lastActivity: number;
}

const QUIET_MS = 1000;
const MAX_MS = 15_000;

/**
 * Watches each page load (the first one and every in-app navigation) until the page is ready and the network has
 * been quiet for a second, then hands the load and all its calls to the analytics queue.
 */
@Injectable({ providedIn: 'root' })
export class EnsurePageLoads {
  private readonly options = inject(ENSURE_ANALYTICS_OPTIONS);
  private readonly capture = inject(EnsureCapture);
  private readonly router = activeRouter();
  private readonly destroyRef = inject(DestroyRef);

  private current: Pending | null = null;
  private resources: PerformanceResourceTiming[] = [];
  private fcp?: number;
  private lcp?: number;
  private timer: ReturnType<typeof setInterval> | undefined;
  private sink: ((load: PageLoad) => void) | null = null;
  private routeOf: () => string = () => location.pathname;

  start(sink: (load: PageLoad) => void, routeOf: () => string): void {
    if (this.sink || typeof performance === 'undefined' || typeof PerformanceObserver === 'undefined') return;
    this.sink = sink;
    this.routeOf = routeOf;
    try {
      performance.setResourceTimingBufferSize?.(1000);
    } catch {
      /* ignore */
    }
    const observers: PerformanceObserver[] = [];
    const observe = (type: string, cb: (entries: PerformanceEntryList) => void) => {
      try {
        const o = new PerformanceObserver((list) => cb(list.getEntries()));
        o.observe({ type, buffered: true });
        observers.push(o);
      } catch {
        /* entry type not supported in this browser */
      }
    };
    observe('resource', (entries) => {
      for (const e of entries as PerformanceResourceTiming[]) {
        this.resources.push(e);
        if (this.current) this.current.lastActivity = Math.max(this.current.lastActivity, e.responseEnd || e.startTime);
      }
      if (this.resources.length > 2000) this.resources.splice(0, this.resources.length - 2000);
    });
    observe('paint', (entries) => {
      const f = entries.find((e) => e.name === 'first-contentful-paint');
      if (f) this.fcp = f.startTime;
    });
    observe('largest-contentful-paint', (entries) => {
      const last = entries.at(-1);
      if (last) this.lcp = last.startTime;
    });

    // The first load starts at navigation start (time 0 on the performance clock).
    this.current = { kind: 'load', origin: 0, at: Math.round(performance.timeOrigin), ended: !this.router, lastActivity: performance.now() };
    const sub = this.router?.events.subscribe((e) => {
      if (e instanceof NavigationStart) {
        if (this.current && this.current.kind === 'load' && !this.current.ended) return; // first navigation is part of the load
        this.finish(true);
        const now = performance.now();
        this.current = { kind: 'navigation', origin: now, at: Date.now(), ended: false, lastActivity: now };
      } else if (e instanceof NavigationEnd && this.current) {
        this.current.ended = true;
        this.current.route = this.routeOf();
        this.current.lastActivity = Math.max(this.current.lastActivity, performance.now());
      }
    });
    this.timer = setInterval(() => this.tick(), 250);
    const onHide = () => {
      if (document.visibilityState === 'hidden') this.finish(true);
    };
    document.addEventListener('visibilitychange', onHide);
    this.destroyRef.onDestroy(() => {
      clearInterval(this.timer);
      sub?.unsubscribe();
      observers.forEach((o) => o.disconnect());
      document.removeEventListener('visibilitychange', onHide);
    });
  }

  private tick(): void {
    const c = this.current;
    if (!c) return;
    const now = performance.now();
    if (now - c.origin > MAX_MS) return this.finish(true);
    if (!c.ended) return;
    if (c.kind === 'load' && document.readyState !== 'complete') return;
    const sinceStart = Date.now() - (now - c.origin);
    const inFlight = this.capture.network().some((n) => n.pending && n.timestamp >= sinceStart - 50 && !OWN_CALLS.test(n.url));
    if (inFlight) {
      c.lastActivity = now;
      return;
    }
    if (now - c.lastActivity >= QUIET_MS) this.finish(false);
  }

  /** Builds the load from what was seen so far and hands it over. */
  private finish(cutShort: boolean): void {
    const c = this.current;
    if (!c || !this.sink) return;
    this.current = null;
    const origin = c.origin;
    const timings = this.resources.filter((r) => r.startTime >= origin);
    this.resources = []; // everything left is either in this load or from before it
    const captured = this.capture.network().filter((n) => n.timestamp - performance.timeOrigin >= origin - 5);
    const requests = buildRequests(timings, captured, origin, performance.timeOrigin, location.href);

    const load: PageLoad = { kind: c.kind, at: c.at, route: c.route ?? this.routeOf(), duration: 0, truncated: cutShort || undefined, requests };
    if (c.kind === 'load') {
      const nav = performance.getEntriesByType('navigation')[0] as PerformanceNavigationTiming | undefined;
      if (nav) {
        const doc = requestFromTiming(nav as unknown as PerformanceResourceTiming, 0);
        doc.type = 'document';
        requests.unshift(doc);
        load.ttfb = r1(nav.responseStart);
        load.domContentLoaded = pos(nav.domContentLoadedEventEnd);
        load.loadEvent = pos(nav.loadEventEnd);
      }
      load.fcp = r1(this.fcp);
      load.lcp = r1(this.lcp);
    }
    const lastEnd = requests.reduce((m, r) => Math.max(m, r.start + r.duration), 0);
    load.duration = Math.round(Math.max(lastEnd, load.loadEvent ?? 0, c.ended ? 0 : performance.now() - origin));
    if (this.options.pageLoads) this.sink(load);
  }
}
