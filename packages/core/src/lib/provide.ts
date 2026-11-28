import { EnvironmentProviders, ErrorHandler, inject, makeEnvironmentProviders, provideEnvironmentInitializer } from '@angular/core';
import { EnsureCapture, EnsureErrorHandler } from './capture';
import { ENSURE_CONFIG, ENSURE_REQUEST_DECORATORS, EnsureConfig, EnsureFeature, resolveConfig } from './config';

/**
 * Sets up the shared Ensure core and any tools passed as features:
 *
 * ```ts
 * provideHttpClient(withInterceptors([ensureInterceptor])),
 * provideEnsure({ appName: 'Orders', release: '1.4.2' }, withDiagnostics(), withFlags(), withBugReporter()),
 * ```
 */
export function provideEnsure(config: EnsureConfig, ...features: EnsureFeature[]): EnvironmentProviders {
  return makeEnvironmentProviders([
    { provide: ENSURE_CONFIG, useValue: resolveConfig(config) },
    { provide: ENSURE_REQUEST_DECORATORS, useValue: [], multi: true },
    { provide: ErrorHandler, useClass: EnsureErrorHandler },
    provideEnvironmentInitializer(() => inject(EnsureCapture).install()),
    ...features.flatMap((f) => f.providers),
  ]);
}
