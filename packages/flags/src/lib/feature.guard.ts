import { inject } from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { CanMatchFn, Router, UrlTree } from '@angular/router';
import { filter, map, Observable, take, timeout, catchError, of } from 'rxjs';
import { EnsureFlags } from './flags.service';

/**
 * Route only matches when the flag is on. Waits (up to `waitMs`) for the first server response so a reload
 * on a flagged route doesn't bounce before values arrive.
 *
 * ```ts
 * { path: 'checkout', canMatch: [featureGuard('checkout.new-flow')], loadComponent: ... },
 * { path: 'beta', canMatch: [featureGuard('beta', { redirectTo: '/' })], ... }
 * ```
 */
export function featureGuard(flagKey: string, options: { redirectTo?: string; value?: unknown; waitMs?: number } = {}): CanMatchFn {
  return (): Observable<boolean | UrlTree> => {
    const flags = inject(EnsureFlags);
    const router = inject(Router);
    const expected = options.value ?? true;
    const decide = () => flags.get<unknown>(flagKey, undefined) === expected || (options.redirectTo ? router.parseUrl(options.redirectTo) : false);
    return toObservable(flags.ready).pipe(
      filter(Boolean),
      take(1),
      timeout(options.waitMs ?? 3000),
      catchError(() => of(true)),
      map(decide),
    );
  };
}
