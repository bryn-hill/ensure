import {
  HttpErrorResponse,
  HttpEvent,
  HttpEventType,
  HttpHeaders,
  HttpInterceptorFn,
  HttpRequest,
  HttpResponse,
} from '@angular/common/http';
import { inject } from '@angular/core';
import { finalize, tap } from 'rxjs';
import { EnsureCapture, NetworkEntry, stringify } from './capture';
import { ENSURE_CONFIG, ENSURE_REQUEST_DECORATORS, resolveConfig, ResolvedEnsureConfig } from './config';
import { EnsureRedactor } from './redactor';
import { EnsureTrace } from './trace';

export const ENSURE_HEADERS = {
  traceId: 'x-ensure-trace-id',
  persona: 'x-ensure-persona',
  session: 'x-ensure-session',
  personaApplied: 'x-ensure-persona-applied',
} as const;

let requestCounter = 0;

/** True for relative URLs, the page's own origin, and any configured traceOrigins. */
export function shouldTrace(url: string, config: ResolvedEnsureConfig): boolean {
  if (typeof location === 'undefined') return false;
  let parsed: URL;
  try {
    parsed = new URL(url, location.href);
  } catch {
    return false;
  }
  if (parsed.origin === location.origin) return true;
  return (config.traceOrigins ?? []).some((o) => (typeof o === 'string' ? parsed.href.startsWith(o) : o.test(parsed.href)));
}

function headersToRecord(headers: HttpHeaders): Record<string, string> {
  const result: Record<string, string> = {};
  for (const key of headers.keys()) result[key] = headers.getAll(key)?.join(', ') ?? '';
  return result;
}

function bodyText(body: unknown, redactor: EnsureRedactor, max: number): string | undefined {
  if (max <= 0 || body === null || body === undefined) return undefined;
  if (typeof Blob !== 'undefined' && body instanceof Blob) return `[blob ${body.size} bytes]`;
  if (body instanceof ArrayBuffer) return `[binary ${body.byteLength} bytes]`;
  if (typeof FormData !== 'undefined' && body instanceof FormData) return '[form data]';
  let text: string;
  if (typeof body === 'string') {
    try {
      text = JSON.stringify(redactor.redactJson(JSON.parse(body)));
    } catch {
      text = redactor.redactText(body);
    }
  } else {
    text = stringify(redactor.redactJson(body));
  }
  return text.length > max ? text.slice(0, max) + '…' : text;
}

export function parseServerTiming(value: string | null): number | undefined {
  if (!value) return undefined;
  const match = /(?:^|,)\s*app;[^,]*dur=([\d.]+)/.exec(value);
  return match ? Number(match[1]) : undefined;
}

/**
 * Stamps a W3C traceparent on same-origin requests, joins them to the current user action, applies every
 * ENSURE_REQUEST_DECORATORS entry, and records a redacted NetworkEntry in EnsureCapture.
 */
export const ensureInterceptor: HttpInterceptorFn = (req, next) => {
  const config = inject(ENSURE_CONFIG, { optional: true }) ?? resolveConfig({ appName: 'app' });
  const decorators = (inject(ENSURE_REQUEST_DECORATORS, { optional: true }) ?? []).flat();
  const capture = inject(EnsureCapture);
  const trace = inject(EnsureTrace);
  const redactor = inject(EnsureRedactor);

  let request: HttpRequest<unknown> = req;
  for (const decorate of decorators) request = decorate(request);

  const traced = shouldTrace(request.url, config);
  const isOwn = request.url.startsWith(config.endpoint) || request.url.includes(config.endpoint + '/');
  if (!traced || isOwn) return next(request);

  const action = trace.activeAction();
  trace.touch();
  const traceId = action?.traceId ?? trace.newTraceId();
  const spanId = trace.newSpanId();
  request = request.clone({
    setHeaders: {
      traceparent: trace.traceparent(traceId, spanId),
      [ENSURE_HEADERS.session]: trace.sessionId,
    },
  });

  const started = performance.now();
  const entry: NetworkEntry = {
    id: `r-${Date.now().toString(36)}-${(requestCounter++).toString(36)}`,
    timestamp: Date.now(),
    method: request.method,
    url: redactor.redactText(request.urlWithParams),
    traceId,
    spanId,
    actionId: action?.id,
    requestHeaders: redactor.redactHeaders(headersToRecord(request.headers)),
    requestBody: bodyText(request.body, redactor, config.maxBodyLength),
    pending: true,
  };
  capture.recordNetwork(entry);

  let finished = false;
  const complete = (patch: Partial<NetworkEntry>) => {
    finished = true;
    trace.touch();
    capture.recordNetwork({ ...entry, ...patch, pending: false, durationMs: Math.round((performance.now() - started) * 10) / 10 });
  };

  return next(request).pipe(
    tap({
      next: (event: HttpEvent<unknown>) => {
        if (event.type !== HttpEventType.Response) return;
        const response = event as HttpResponse<unknown>;
        complete({
          status: response.status,
          statusText: response.statusText,
          serverTraceId: response.headers.get(ENSURE_HEADERS.traceId) ?? undefined,
          serverMs: parseServerTiming(response.headers.get('server-timing')),
          persona: response.headers.get(ENSURE_HEADERS.personaApplied) ?? undefined,
          responseHeaders: redactor.redactHeaders(headersToRecord(response.headers)),
          responseBody: bodyText(response.body, redactor, config.maxBodyLength),
        });
      },
      error: (error: unknown) => {
        const http = error instanceof HttpErrorResponse ? error : null;
        complete({
          status: http?.status,
          statusText: http?.statusText,
          serverTraceId: http?.headers?.get(ENSURE_HEADERS.traceId) ?? undefined,
          serverMs: parseServerTiming(http?.headers?.get('server-timing') ?? null),
          responseHeaders: http?.headers ? redactor.redactHeaders(headersToRecord(http.headers)) : undefined,
          responseBody: bodyText(http?.error, redactor, config.maxBodyLength),
          error: http?.message ?? stringify(error),
        });
        if (!http || http.status === 0 || http.status >= 500) capture.recordError('http', http ?? error, traceId);
      },
    }),
    finalize(() => {
      if (!finished) complete({ error: 'Cancelled' });
    }),
  );
};
