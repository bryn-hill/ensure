import { ApplicationConfig, provideBrowserGlobalErrorListeners, provideZoneChangeDetection } from '@angular/core';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ensureInterceptor, provideEnsure } from '@ensure/core';
import { withDiagnostics } from '@ensure/diagnostics';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideZoneChangeDetection({ eventCoalescing: true }),
    provideHttpClient(withInterceptors([ensureInterceptor])),
    provideEnsure(
      { appName: 'Ensure sample shop', environment: 'Development', release: '0.1.0' },
      withDiagnostics({ checks: { policies: ['CanRefund', 'CanReadBilling'], roles: ['Admin', 'Billing.Read'] } }),
    ),
  ],
};
