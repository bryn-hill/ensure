import { InjectionToken } from '@angular/core';

export interface AnalyticsOptions {
  /** Default true. False turns everything off (no listeners, no requests). */
  enabled?: boolean;
  /** Record a page view on every router navigation. Default true. */
  pageViews?: boolean;
  /** Record click positions for heatmaps. Default true. Feature clicks are always recorded. */
  clicks?: boolean;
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
