import { ApplicationConfig, provideBrowserGlobalErrorListeners, provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ensureInterceptor, provideEnsure } from '@ensure/core';
import { withBugReporter } from '@ensure/bug-reporter';
import { ENSURE_DIAGNOSTICS_FLAGS, withDiagnostics } from '@ensure/diagnostics';
import { EnsureFlags, withFlags } from '@ensure/flags';
import { withAnalytics } from '@ensure/analytics';

/**
 * Every Ensure tool on one page. The .NET host (dotnet/samples/Ensure.Playground) serves this app and all the
 * /_ensure endpoints from the same origin, so no URLs or CORS are needed.
 */
export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideZonelessChangeDetection(),
    provideHttpClient(withInterceptors([ensureInterceptor])),
    provideEnsure(
      {
        appName: 'Ensure playground',
        environment: 'Development',
        release: '0.1.0',
        // Bug report screenshots: block out the account number, keep the nav readable.
        redaction: { selectors: { redact: ['.account-number'], keep: ['.top-nav'] } },
      },
      // enabled: true shows the launcher in this production build too; the server still checks access.
      withDiagnostics({ enabled: true, checks: { policies: ['CanRefund', 'CanReadBilling'], roles: ['Admin', 'Billing.ReadWrite', 'Beta'] } }),
      // Fixed local key seeded by the playground host (PlaygroundFlags.ClientKey). Client keys are public.
      // withFlags also feeds flag values and experiment assignments into bug reports and the panel's Env tab.
      withFlags({ clientKey: 'cli-playground-local-development', flushIntervalMs: 3000 }),
      // Bottom left, so it doesn't sit on the diagnostics launcher (bottom right).
      withBugReporter({ reporterId: () => 'playground-dev', position: 'bottom-left' }),
      // Page views, clicks for heatmaps (Alt+Shift+H) and every [ensureFeature] click. Flag values ride along,
      // so the dashboard can split usage by A/B variant. Nothing typed into the page is ever read.
      withAnalytics({ flushIntervalMs: 2000 }),
    ),
    // The diagnostics Flags tab: see every flag, where its value came from, and override it in this tab.
    { provide: ENSURE_DIAGNOSTICS_FLAGS, useExisting: EnsureFlags },
  ],
};
