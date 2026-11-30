import { InjectionToken, inject } from '@angular/core';
import { Router } from '@angular/router';

export interface AnalyticsOptions {
  /** Default true. False turns everything off (no listeners, no requests). */
  enabled?: boolean;
  /** Record a page view on every router navigation. Default true. */
  pageViews?: boolean;
  /** Record click positions for heatmaps. Default true. Feature clicks are always recorded. */
  clicks?: boolean;
  /**
   * Record every page load (first load and in-app navigation) with its network calls: timings, status, size and
   * trace ids, so the dashboard can rebuild the network tab per user. No headers, bodies or query strings. Default true.
   */
  pageLoads?: boolean;
  /** Fraction of sessions that send anything, 0–1. Default 1. */
  sampleRate?: number;
  /** How often queued events are sent. Default 5000 ms. They are also sent when the tab is hidden. */
  flushIntervalMs?: number;
  /** Optional ingest key (X-Ensure-Key), if the .NET side requires one. */
  apiKey?: string;
  /** Clicks inside these selectors are never recorded. `[data-ensure-ignore]` always applies. */
  ignore?: string[];
  /**
   * Turns a URL into the route stored with each event. The default uses the matched Angular route
   * (`/orders/:id`) and falls back to replacing anything id-like with `:id`.
   */
  routeOf?: (url: string) => string;
  /** The in-app heatmap overlay for people with Ensure access. Default true. */
  overlay?: boolean;
  /** Toggles the overlay. Default 'alt+shift+h'. Adding `?ensure-heatmap=1` to a URL opens it too. */
  overlayHotkey?: string;
}

export type ResolvedAnalyticsOptions = Required<Omit<AnalyticsOptions, 'apiKey' | 'routeOf'>> & Pick<AnalyticsOptions, 'apiKey' | 'routeOf'>;

export function resolveAnalyticsOptions(o: AnalyticsOptions = {}): ResolvedAnalyticsOptions {
  return {
    enabled: o.enabled ?? true,
    pageViews: o.pageViews ?? true,
    clicks: o.clicks ?? true,
    pageLoads: o.pageLoads ?? true,
    sampleRate: o.sampleRate ?? 1,
    flushIntervalMs: o.flushIntervalMs ?? 5000,
    ignore: o.ignore ?? [],
    overlay: o.overlay ?? true,
    overlayHotkey: o.overlayHotkey ?? 'alt+shift+h',
    apiKey: o.apiKey,
    routeOf: o.routeOf,
  };
}

export const ENSURE_ANALYTICS_OPTIONS = new InjectionToken<ResolvedAnalyticsOptions>('ENSURE_ANALYTICS_OPTIONS', {
  providedIn: 'root',
  factory: () => resolveAnalyticsOptions(),
});

/**
 * The app's Router, or null when the app has no routes. Router is provided in root, so it can be injected even
 * without provideRouter(); it then never navigates, and waiting for its events would wait forever.
 */
export function activeRouter(): Router | null {
  const router = inject(Router, { optional: true });
  return router && router.config.length > 0 ? router : null;
}
