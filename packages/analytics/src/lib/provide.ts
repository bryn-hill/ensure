import { inject, provideEnvironmentInitializer } from '@angular/core';
import { EnsureFeature } from '@ensure/core';
import { EnsureAnalytics } from './analytics.service';
import { EnsureHeatmapOverlay } from './heatmap-overlay';
import { AnalyticsOptions, ENSURE_ANALYTICS_OPTIONS, resolveAnalyticsOptions } from './options';

/**
 * Adds internal analytics to Ensure:
 *
 * ```ts
 * provideEnsure({ appName: 'Orders' }, withAnalytics(), withFlags({ clientKey: '…' }))
 * ```
 *
 * Page views and clicks are recorded automatically. Mark features with `data-ensure-feature="orders.export"`
 * (or the `ensureFeature` directive) and they are counted on every click.
 */
export function withAnalytics(options: AnalyticsOptions = {}): EnsureFeature {
  return {
    kind: 'analytics',
    providers: [
      { provide: ENSURE_ANALYTICS_OPTIONS, useValue: resolveAnalyticsOptions(options) },
      provideEnvironmentInitializer(() => {
        const analytics = inject(EnsureAnalytics);
        const overlay = inject(EnsureHeatmapOverlay);
        if (typeof window === 'undefined') return;
        analytics.start();
        overlay.start();
      }),
    ],
  };
}
