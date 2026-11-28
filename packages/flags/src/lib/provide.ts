import { EnvironmentProviders, inject, makeEnvironmentProviders, provideEnvironmentInitializer, Provider } from '@angular/core';
import { ENSURE_CONFIG, ENSURE_CONTEXT_CONTRIBUTORS, EnsureFeature } from '@ensure/core';
import { ENSURE_FLAGS_CONFIG, EnsureFlagsConfig, resolveFlagsConfig } from './config';
import { ENSURE_FLAGS_ENDPOINT, EnsureFlags } from './flags.service';

function flagsProviders(config: EnsureFlagsConfig): (Provider | EnvironmentProviders)[] {
  return [
    { provide: ENSURE_FLAGS_CONFIG, useValue: resolveFlagsConfig(config) },
    {
      provide: ENSURE_FLAGS_ENDPOINT,
      useFactory: () => {
        const core = inject(ENSURE_CONFIG, { optional: true });
        return core ? `${core.endpoint.replace(/\/+$/, '')}/flags` : '/_ensure/flags';
      },
    },
    provideEnvironmentInitializer(() => inject(EnsureFlags).start()),
  ];
}

/**
 * Standalone setup, without the rest of Ensure:
 *
 * ```ts
 * bootstrapApplication(App, { providers: [provideEnsureFlags({ clientKey: 'cli-…' })] });
 * ```
 */
export function provideEnsureFlags(config: EnsureFlagsConfig): EnvironmentProviders {
  return makeEnvironmentProviders(flagsProviders(config));
}

/**
 * As a feature of provideEnsure(). Also feeds { flags, experiments } to the bug reporter and the diagnostics panel:
 *
 * ```ts
 * provideEnsure({ appName: 'Orders' }, withFlags({ clientKey: 'cli-…' }), withBugReporter())
 * ```
 */
export function withFlags(config: EnsureFlagsConfig): EnsureFeature {
  return {
    kind: 'flags',
    providers: [
      ...flagsProviders(config),
      {
        provide: ENSURE_CONTEXT_CONTRIBUTORS,
        multi: true,
        useFactory: () => {
          const flags = inject(EnsureFlags);
          return () => flags.reportContext();
        },
      },
    ],
  };
}
