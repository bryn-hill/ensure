import { inject, provideEnvironmentInitializer } from '@angular/core';
import { EnsureFeature } from '@ensure/core';
import { BugReporter } from './bug-reporter.service';
import { BUG_REPORTER_OPTIONS, BugReporterOptions } from './options';

/**
 * Adds the bug reporter to Ensure:
 * `provideEnsure({ appName: 'Billing' }, withBugReporter({ apiKey: '...' }))`
 */
export function withBugReporter(options: BugReporterOptions = {}): EnsureFeature {
  return {
    kind: 'bug-reporter',
    providers: [
      { provide: BUG_REPORTER_OPTIONS, useValue: options },
      provideEnvironmentInitializer(() => {
        const reporter = inject(BugReporter);
        // Mount after first render so the launcher never delays app start; the dialog code loads lazily.
        if (typeof window !== 'undefined') setTimeout(() => void reporter.mount(), 0);
      }),
    ],
  };
}
