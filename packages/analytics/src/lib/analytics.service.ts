import { HttpClient, HttpHeaders } from '@angular/common/http';
import { DestroyRef, Injectable, inject } from '@angular/core';
import { ActivatedRouteSnapshot, NavigationEnd, Router } from '@angular/router';
import { ENSURE_CONFIG, ENSURE_CONTEXT_CONTRIBUTORS, EnsureTrace, collectEnsureContext } from '@ensure/core';
import { ENSURE_ANALYTICS_OPTIONS, activeRouter } from './options';
import { EnsurePageLoads, PageLoad } from './page-load';
import { cleanKey, elementKey, normalizeRoute } from './privacy';

export type AnalyticsEventType = 'page_view' | 'click' | 'feature' | 'event';
export type AnalyticsProps = Record<string, string | number | boolean>;

export interface AnalyticsEvent {
  type: AnalyticsEventType;
  at: number;
  route: string;
  feature?: string;
  name?: string;
  element?: string;
  x?: number;
  y?: number;
  rx?: number;
  ry?: number;
  pageHeight?: number;
  props?: AnalyticsProps;
}

const MAX_QUEUE = 500;
const MAX_BATCH = 200;
/** What counts as "the thing clicked" when the exact target is an icon or a span inside it. */
const INTERACTIVE =
  'a,button,input,select,textarea,label,summary,[role=button],[role=link],[role=tab],[role=menuitem],[role=option],[role=checkbox],[role=switch],[data-ensure-feature],[data-ensure-track]';

/**
 * Records page views, clicks (for heatmaps) and feature use, and sends them in batches to
 * /_ensure/analytics/events. Who the user is comes from the server's own sign-in, never from here.
 */
@Injectable({ providedIn: 'root' })
export class EnsureAnalytics {
  private readonly http = inject(HttpClient);
  private readonly options = inject(ENSURE_ANALYTICS_OPTIONS);
  private readonly config = inject(ENSURE_CONFIG, { optional: true });
  private readonly contributors = inject(ENSURE_CONTEXT_CONTRIBUTORS, { optional: true });
  private readonly trace = inject(EnsureTrace);
  private readonly router = activeRouter();
  private readonly destroyRef = inject(DestroyRef);
  private readonly pageLoads = inject(EnsurePageLoads);

  private loads: PageLoad[] = [];
  private queue: AnalyticsEvent[] = [];
  private started = false;
  private sampledOut = false;
  private sending = false;
  private lastPath: string | null = null;

  /** Base URL of the analytics endpoints, e.g. /_ensure/analytics. */
  get endpoint(): string {
    return `${(this.config?.endpoint ?? '/_ensure').replace(/\/+$/, '')}/analytics`;
  }

  start(): void {
    if (this.started || !this.options.enabled || typeof document === 'undefined') return;
    this.started = true;
    this.sampledOut = Math.random() >= this.options.sampleRate;
    if (this.sampledOut) return;

    const onClick = (e: MouseEvent) => this.onClick(e);
    const onHide = () => {
      if (document.visibilityState === 'hidden') void this.flush();
    };
    document.addEventListener('click', onClick, true);
    document.addEventListener('visibilitychange', onHide);
    const timer = setInterval(() => void this.flush(), this.options.flushIntervalMs);
    if (this.options.pageLoads) {
      this.pageLoads.start(
        (load) => {
          if (this.loads.push({ ...load, route: normalizeRoute(load.route) }) > 20) this.loads.shift();
          // Leaving the page: send now, it may be the last chance.
          if (document.visibilityState === 'hidden') void this.flush();
        },
        () => this.currentRoute(),
      );
    }

    let sub: { unsubscribe(): void } | undefined;
    if (this.options.pageViews) {
      if (this.router) {
        sub = this.router.events.subscribe((e) => {
          if (e instanceof NavigationEnd) this.pageView();
        });
      } else {
        this.pageView();
      }
    }
    this.destroyRef.onDestroy(() => {
      document.removeEventListener('click', onClick, true);
      document.removeEventListener('visibilitychange', onHide);
      clearInterval(timer);
      sub?.unsubscribe();
    });
  }

  /** Counts one use of a feature, e.g. analytics.feature('orders.export', 'csv'). */
  feature(feature: string, action?: string, props?: AnalyticsProps): void {
    const key = cleanKey(feature);
    if (!key) return;
    this.push({ type: 'feature', feature: key, name: cleanKey(action) ?? undefined, props });
  }

  /** Records a named event, e.g. analytics.track('search.run', { results: 12 }). Never pass names, emails or ids. */
  track(name: string, props?: AnalyticsProps): void {
    const key = cleanKey(name);
    if (!key) return;
    this.push({ type: 'event', name: key, props });
  }

  /** Records a page view for the current route. Called on every navigation when pageViews is on. */
  pageView(): void {
    // Query string or fragment changes on the same page are not a new view.
    const path = typeof location !== 'undefined' ? location.pathname : '/';
    if (path === this.lastPath) return;
    this.lastPath = path;
    this.push({ type: 'page_view' });
  }

  /** The route stored with events: '/orders/:id', never the real id or query string. */
  currentRoute(): string {
    const url = typeof location !== 'undefined' ? location.pathname : '/';
    if (this.options.routeOf) return normalizeRoute(this.options.routeOf(url));
    const template = this.routerTemplate();
    return normalizeRoute(template ?? url);
  }

  private routerTemplate(): string | null {
    if (!this.router) return null;
    let node: ActivatedRouteSnapshot | null = this.router.routerState.snapshot.root;
    const parts: string[] = [];
    while (node) {
      const path = node.routeConfig?.path;
      if (path) parts.push(path);
      node = node.firstChild;
    }
    // '**' (not found) or no config: fall back to the URL.
    if (!parts.length || parts.includes('**')) return null;
    return '/' + parts.join('/');
  }

  private onClick(e: MouseEvent): void {
    const target = (e.composedPath?.()[0] ?? e.target) as Element | null;
    if (!target || !(target instanceof Element)) return;
    if (target.closest('[data-ensure-ignore]') || this.isEnsureUi(target)) return;
    if (this.options.ignore.some((s) => safeClosest(target, s))) return;

    const featureEl = target.closest('[data-ensure-feature]');
    if (featureEl) {
      this.feature(featureEl.getAttribute('data-ensure-feature')!, featureEl.getAttribute('data-ensure-action') ?? 'click');
    }
    const named = target.closest('[data-ensure-track]');
    if (named && named !== featureEl) this.track(named.getAttribute('data-ensure-track')!);

    if (!this.options.clicks) return;
    const el = target.closest(INTERACTIVE) ?? target;
    const rect = el.getBoundingClientRect();
    const doc = document.documentElement;
    const width = Math.max(doc.scrollWidth, doc.clientWidth, 1);
    this.push({
      type: 'click',
      element: elementKey(el),
      x: round(e.pageX / width),
      y: Math.round(e.pageY),
      rx: rect.width ? round((e.clientX - rect.left) / rect.width) : undefined,
      ry: rect.height ? round((e.clientY - rect.top) / rect.height) : undefined,
      pageHeight: Math.round(Math.max(doc.scrollHeight, doc.clientHeight)),
    });
  }

  /** Ensure's own launchers and panels (diagnostics, bug reporter, this overlay) are left out. */
  private isEnsureUi(el: Element): boolean {
    for (let n: Element | null = el; n; n = n.parentElement) {
      if (n.tagName.toLowerCase().startsWith('ensure-') || n.hasAttribute('data-ensure-ui')) return true;
    }
    const root = el.getRootNode();
    return root instanceof ShadowRoot && this.isEnsureUi(root.host);
  }

  private push(event: Omit<AnalyticsEvent, 'at' | 'route'>): void {
    if (!this.started || this.sampledOut) return;
    this.queue.push({ ...event, at: Date.now(), route: this.currentRoute() });
    if (this.queue.length > MAX_QUEUE) this.queue.splice(0, this.queue.length - MAX_QUEUE);
  }

  /** Sends what is queued now. Failures are dropped: analytics must never get in the way of the app. */
  async flush(): Promise<void> {
    if (this.sending || (!this.queue.length && !this.loads.length)) return;
    this.sending = true;
    const events = this.queue.splice(0, MAX_BATCH);
    const loads = this.loads.splice(0, 10);
    try {
      const variants = await this.variants();
      const headers = this.options.apiKey ? new HttpHeaders({ 'X-Ensure-Key': this.options.apiKey }) : undefined;
      await new Promise<void>((resolve) =>
        this.http
          .post(
            `${this.endpoint}/events`,
            {
              app: this.config?.appName,
              environment: this.config?.environment,
              release: this.config?.release,
              sessionId: this.trace.sessionId,
              viewportWidth: typeof window !== 'undefined' ? window.innerWidth : undefined,
              variants,
              events,
              loads,
            },
            { headers },
          )
          .subscribe({ complete: resolve, error: () => resolve() }),
      );
    } finally {
      this.sending = false;
    }
  }

  /** Flag values from @ensure/flags (when installed), so usage can be split by variant. */
  private async variants(): Promise<Record<string, unknown> | undefined> {
    if (!this.contributors?.length) return undefined;
    try {
      const ctx = await collectEnsureContext(this.contributors);
      return ctx['flags'];
    } catch {
      return undefined;
    }
  }

  /** For tests. */
  pending(): readonly AnalyticsEvent[] {
    return this.queue;
  }

  /** For tests. */
  pendingLoads(): readonly PageLoad[] {
    return this.loads;
  }
}

function round(n: number): number {
  return Math.round(Math.min(1, Math.max(0, n)) * 1000) / 1000;
}

function safeClosest(el: Element, selector: string): boolean {
  try {
    return !!el.closest(selector);
  } catch {
    return false;
  }
}
