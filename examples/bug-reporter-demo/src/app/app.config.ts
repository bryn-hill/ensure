import { ApplicationConfig, provideBrowserGlobalErrorListeners, provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { ensureInterceptor, provideEnsure } from '@ensure/core';
import { BUG_REPORT_CONTEXT, withBugReporter } from '@ensure/bug-reporter';
import { routes } from './app.routes';

/** The sample .NET host (dotnet/samples/Ensure.BugReports.Sample) listens here. */
export const API = 'http://localhost:5080';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideZonelessChangeDetection(),
    provideRouter(routes),
    provideHttpClient(withInterceptors([ensureInterceptor])),
    provideEnsure(
      {
        appName: 'Acme Billing (demo)',
        environment: 'local',
        release: '0.1.0-demo',
        endpoint: `${API}/_ensure`,
        traceOrigins: [API],
        redaction: { selectors: { redact: ['.account-number'], keep: ['.app-nav'] } },
      },
      withBugReporter({ reporterId: () => 'demo-user-hash' }),
    ),
    // Stand-in for what @ensure/flags will contribute.
    { provide: BUG_REPORT_CONTEXT, multi: true, useValue: () => ({ flags: { newLedger: true, checkoutV2: 'B' }, context: { tenant: 'acme', plan: 'pro' } }) },
  ],
};
