import { EnvironmentProviders, InjectionToken, Provider } from '@angular/core';
import { HttpRequest } from '@angular/common/http';

export interface RedactionPattern {
  name: string;
  regex: RegExp;
  replacement?: string;
}

export interface RedactionConfig {
  /** Header names whose values are always masked (case-insensitive). Added to the defaults. */
  headers?: string[];
  /** Fragments that mark a JSON key as sensitive (password, token, ...). Added to the defaults. */
  keys?: string[];
  /** Extra regex scrubbers applied to every captured string. */
  patterns?: RedactionPattern[];
  /** DOM selectors for screenshot tools: redact (block out), scramble (replace letters), keep (never touch). */
  selectors?: { redact?: string[]; scramble?: string[]; keep?: string[] };
}

export interface EnsureConfig {
  appName: string;
  environment?: string;
  release?: string;
  /** Base URL of the .NET side. Default '/_ensure'. */
  endpoint?: string;
  redaction?: RedactionConfig;
  /**
   * Origins that receive the W3C traceparent header. Relative URLs and the app's own origin always do.
   * Third-party APIs are left alone so they never see a header that triggers a CORS preflight.
   */
  traceOrigins?: (string | RegExp)[];
  /** Ring buffer sizes. */
  capacity?: { console?: number; network?: number; errors?: number; navigation?: number; actions?: number };
  /** Max characters of a request or response body kept per network entry. Default 4000. 0 keeps none. */
  maxBodyLength?: number;
}

export type ResolvedEnsureConfig = EnsureConfig & {
  endpoint: string;
  capacity: Required<NonNullable<EnsureConfig['capacity']>>;
  maxBodyLength: number;
};

export const ENSURE_CONFIG = new InjectionToken<ResolvedEnsureConfig>('ENSURE_CONFIG');

/** Functions every outgoing request passes through (diagnostics adds the persona header, flags may add context). */
export const ENSURE_REQUEST_DECORATORS = new InjectionToken<
  ((req: HttpRequest<unknown>) => HttpRequest<unknown>)[]
>('ENSURE_REQUEST_DECORATORS');

/** A tool plugged into provideEnsure(), e.g. withDiagnostics(), withFlags(), withBugReporter(). */
export interface EnsureFeature {
  kind: string;
  providers: (Provider | EnvironmentProviders)[];
}

export function resolveConfig(config: EnsureConfig): ResolvedEnsureConfig {
  return {
    ...config,
    endpoint: (config.endpoint ?? '/_ensure').replace(/\/+$/, ''),
    capacity: {
      console: 500,
      network: 300,
      errors: 100,
      navigation: 100,
      actions: 100,
      ...config.capacity,
    },
    maxBodyLength: config.maxBodyLength ?? 4000,
  };
}
