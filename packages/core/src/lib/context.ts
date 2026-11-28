import { InjectionToken } from '@angular/core';

/** Named sections of app context, e.g. { flags: {...}, experiments: {...} }. */
export type EnsureContextSections = Record<string, Record<string, unknown>>;

/** Returns context sections now or later. Must not throw for missing data; return {} instead. */
export type EnsureContextContributor = () => EnsureContextSections | Promise<EnsureContextSections>;

/**
 * Lets one tool feed context to another without a package dependency.
 * Flags contributes { flags, experiments }; the bug reporter and diagnostics panel read it.
 * Provide with `{ provide: ENSURE_CONTEXT_CONTRIBUTORS, multi: true, useFactory: () => ... }`.
 */
export const ENSURE_CONTEXT_CONTRIBUTORS = new InjectionToken<EnsureContextContributor[]>('ENSURE_CONTEXT_CONTRIBUTORS');

/**
 * Runs every contributor and merges the sections. A section name that appears twice is merged key by key,
 * later contributors winning. A contributor that throws or rejects is skipped and reported under `_errors`.
 */
export async function collectEnsureContext(contributors: readonly EnsureContextContributor[] | null | undefined): Promise<EnsureContextSections> {
  const result: EnsureContextSections = {};
  const errors: Record<string, unknown> = {};
  const settled = await Promise.allSettled((contributors ?? []).map(async (c) => c()));
  settled.forEach((s, i) => {
    if (s.status === 'rejected') {
      errors[`contributor ${i}`] = s.reason instanceof Error ? s.reason.message : String(s.reason);
      return;
    }
    for (const [name, section] of Object.entries(s.value ?? {})) {
      if (section && typeof section === 'object') result[name] = { ...result[name], ...section };
    }
  });
  if (Object.keys(errors).length) result['_errors'] = errors;
  return result;
}
