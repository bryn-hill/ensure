import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { ENSURE_CONFIG } from '@ensure/core';
import { Observable } from 'rxjs';

export interface ServerSpan {
  traceId: string;
  spanId: string;
  parentSpanId?: string | null;
  name: string;
  kind: 'http-server' | 'http-client' | 'db' | 'internal' | string;
  source?: string;
  start: string;
  durationMs: number;
  status: 'ok' | 'error' | 'unset';
  statusDescription?: string | null;
  tags: Record<string, string | null>;
}

export interface ServerLog {
  id: number;
  timestamp: string;
  level: 'Trace' | 'Debug' | 'Information' | 'Warning' | 'Error' | 'Critical' | string;
  category: string;
  eventId: number;
  message: string;
  traceId?: string | null;
  spanId?: string | null;
  exception?: string | null;
}

export interface ServerHint {
  severity: 'info' | 'warning' | 'error';
  code: string;
  message: string;
  spanId?: string | null;
}

export interface TraceSummary {
  traceId: string;
  name: string;
  start: string;
  durationMs: number;
  spanCount: number;
  dbCount: number;
  errorCount: number;
  statusCode?: number | null;
  persona?: string | null;
}

export interface TraceDetail {
  summary: TraceSummary;
  spans: ServerSpan[];
  logs: ServerLog[];
  hints: ServerHint[];
}

export interface ServerInfo {
  app: string;
  release?: string | null;
  environment: string;
  framework: string;
  os: string;
  processStarted: string;
  uptimeSeconds: number;
  runtime: Record<string, number>;
  configuration?: Record<string, string | null> | null;
}

export interface HealthReport {
  status: string;
  totalMs?: number;
  hint?: string;
  entries: { name: string; status: string; durationMs: number; description?: string | null; error?: string | null }[];
}

export interface IdentityView {
  authenticated: boolean;
  name?: string | null;
  tenant?: string | null;
  objectId?: string | null;
  roles: string[];
  groups: string[];
  scopes: string[];
  expires?: string | null;
  claims: { type: string; value: string }[];
}

export interface PersonaView {
  name: string;
  description?: string | null;
  roles: string[];
  groups: string[];
  scopes: string[];
  anonymous: boolean;
  testUser?: string | null;
}

export interface IdentityReport {
  real: IdentityView;
  effective: IdentityView;
  activePersona?: string | null;
  canImpersonate: boolean;
  switchingAllowedHere: boolean;
  impersonationRole: string;
  personas: PersonaView[];
  policies: string[];
}

export interface CheckResult {
  kind: 'policy' | 'role';
  name: string;
  allowed: boolean;
  reason?: string | null;
}

/** Talks to Ensure.Diagnostics under {endpoint}/diagnostics. */
@Injectable({ providedIn: 'root' })
export class DiagnosticsApi {
  private readonly http = inject(HttpClient);
  private readonly base = (inject(ENSURE_CONFIG, { optional: true })?.endpoint ?? '/_ensure') + '/diagnostics';

  info(): Observable<ServerInfo> {
    return this.http.get<ServerInfo>(`${this.base}/info`);
  }

  traces(take = 50): Observable<TraceSummary[]> {
    return this.http.get<TraceSummary[]>(`${this.base}/traces`, { params: { take } });
  }

  trace(traceId: string): Observable<TraceDetail> {
    return this.http.get<TraceDetail>(`${this.base}/traces/${traceId}`);
  }

  clearTraces(): Observable<void> {
    return this.http.delete<void>(`${this.base}/traces`);
  }

  logs(afterId?: number, take = 500): Observable<ServerLog[]> {
    const params: Record<string, string | number> = { take };
    if (afterId !== undefined) params['afterId'] = afterId;
    return this.http.get<ServerLog[]>(`${this.base}/logs`, { params });
  }

  health(): Observable<HealthReport> {
    return this.http.get<HealthReport>(`${this.base}/health`);
  }

  identity(): Observable<IdentityReport> {
    return this.http.get<IdentityReport>(`${this.base}/identity`);
  }

  check(policies: string[], roles: string[]): Observable<CheckResult[]> {
    return this.http.post<CheckResult[]>(`${this.base}/identity/check`, { policies, roles });
  }

  switchPersona(persona: string | null): Observable<{ persona: string | null }> {
    return this.http.post<{ persona: string | null }>(`${this.base}/identity/switch`, { persona });
  }
}
