import { InjectionToken } from '@angular/core';
import { FlagContext, JsonValue } from './evaluation/models';

export interface EnsureFlagsConfig {
  /** Client-side SDK key for this environment (cli-…). Public by design: it can only read this user's values. */
  clientKey: string;
  /**
   * URL of the flags endpoints. Defaults to `${ENSURE_CONFIG.endpoint}/flags` when used with provideEnsure(),
   * else '/_ensure/flags'. Use an absolute URL when the flags service runs on another host.
   */
  endpoint?: string;
  /** The starting context (who is evaluating). Call EnsureFlags.identify() after login to change it. */
  context?: FlagContext;
  /** Values to use before the first response arrives (and if the service is unreachable on first load). */
  bootstrap?: Record<string, JsonValue>;
  /** Live updates over Server-Sent Events. Default true. */
  streaming?: boolean;
  /** Keep the last values in localStorage so a reload starts with them. Default true. */
  persist?: boolean;
  /** Send A/B exposures, metrics and usage counts. Default true. */
  sendEvents?: boolean;
  /** How often queued events are sent, in ms. Default 10000. */
  flushIntervalMs?: number;
  /** Allow local overrides (from the diagnostics panel or EnsureFlags.override). Default true. */
  allowOverrides?: boolean;
}

export type ResolvedFlagsConfig = Required<Omit<EnsureFlagsConfig, 'context' | 'bootstrap' | 'endpoint'>> &
  Pick<EnsureFlagsConfig, 'context' | 'bootstrap'> & { endpoint: string | null };

export const ENSURE_FLAGS_CONFIG = new InjectionToken<ResolvedFlagsConfig>('ENSURE_FLAGS_CONFIG');

export function resolveFlagsConfig(c: EnsureFlagsConfig): ResolvedFlagsConfig {
  return {
    clientKey: c.clientKey,
    endpoint: c.endpoint ? c.endpoint.replace(/\/+$/, '') : null,
    context: c.context,
    bootstrap: c.bootstrap,
    streaming: c.streaming ?? true,
    persist: c.persist ?? true,
    sendEvents: c.sendEvents ?? true,
    flushIntervalMs: c.flushIntervalMs ?? 10_000,
    allowOverrides: c.allowOverrides ?? true,
  };
}
