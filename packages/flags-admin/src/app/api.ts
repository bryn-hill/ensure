import { Injectable, signal } from '@angular/core';
import { JsonValue } from '@ensure/flags';
import {
  AccessTokenDto, AuditEventDto, CopyResultDto, CreateProjectRequest, DirectoryEntry, DirectoryStatus, RingAction, CreateExperimentRequest, CreateFlagRequest, ExperimentDto, ExperimentResultsDto, FlagDetail,
  FlagSummary, Me, ProjectDto, SdkKeyDto, SdkKeyKind, SegmentDto, UpdateFlagConfigRequest, AccessRole,
} from './models';
import { EvaluationResult } from '@ensure/flags';

const TOKEN_KEY = 'ensure.flags-admin.token';

/** Error from the admin API, with field errors from a validation problem. */
export class ApiError extends Error {
  constructor(readonly status: number, message: string, readonly fields: Record<string, string[]> = {}) {
    super(message);
  }
}

/** Thin fetch wrapper over /_ensure/flags/admin. The base path can be changed with <meta name="ensure-flags-api">. */
@Injectable({ providedIn: 'root' })
export class AdminApi {
  readonly base = (document.querySelector('meta[name="ensure-flags-api"]')?.getAttribute('content') ?? '/_ensure/flags/admin').replace(/\/+$/, '');
  readonly token = signal<string | null>(safeGet(TOKEN_KEY));
  /** Set when a call comes back 401/404 for the whole admin surface (signed out or no access). */
  readonly unauthorized = signal(false);

  setToken(token: string | null): void {
    this.token.set(token);
    try {
      if (token) localStorage.setItem(TOKEN_KEY, token);
      else localStorage.removeItem(TOKEN_KEY);
    } catch {
      /* private mode */
    }
    this.unauthorized.set(false);
  }

  async request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const headers: Record<string, string> = { Accept: 'application/json' };
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    const token = this.token();
    if (token) headers['Authorization'] = `Bearer ${token}`;
    const res = await fetch(this.base + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: 'same-origin' });
    if (res.status === 401 || (res.status === 404 && path === '/me')) {
      this.unauthorized.set(true);
      throw new ApiError(res.status, 'Sign in to continue.');
    }
    const text = await res.text();
    const data = text ? JSON.parse(text) : undefined;
    if (!res.ok) {
      const fields = (data?.errors ?? {}) as Record<string, string[]>;
      const first = Object.values(fields)[0]?.[0];
      throw new ApiError(res.status, first ?? data?.detail ?? data?.title ?? `Request failed (HTTP ${res.status})`, fields);
    }
    return data as T;
  }

  me = () => this.request<Me>('GET', '/me');
  projects = () => this.request<ProjectDto[]>('GET', '/projects');
  createProject = (req: CreateProjectRequest) => this.request<ProjectDto>('POST', '/projects', req);
  renameProject = (p: string, name: string) => this.request<ProjectDto>('PUT', `/projects/${p}`, { name });
  updateEnvironment = (p: string, env: string, name: string, requiresComment: boolean) =>
    this.request<ProjectDto>('PUT', `/projects/${p}/environments/${env}`, { name, requiresComment });
  copySegment = (p: string, key: string, toProject: string) =>
    this.request<CopyResultDto>('POST', `/projects/${p}/segments/${enc(key)}/copy`, { project: toProject });
  copyFlag = (p: string, key: string, toProject: string) =>
    this.request<CopyResultDto>('POST', `/projects/${p}/flags/${enc(key)}/copy`, { project: toProject });

  directory = () => this.request<DirectoryStatus>('GET', '/directory');
  searchDirectory = (kind: 'users' | 'groups', q: string) => this.request<DirectoryEntry[]>('GET', `/directory/${kind}${query({ q })}`);
  resolveDirectory = (ids: string[]) => this.request<DirectoryEntry[]>('POST', '/directory/resolve', { ids });
  ringStep = (p: string, f: string, env: string, ruleId: string, action: RingAction, expectedVersion: number, comment: string | null) =>
    this.request<FlagDetail>('POST', `/projects/${p}/flags/${enc(f)}/environments/${env}/rules/${enc(ruleId)}/rings`, { action, expectedVersion, comment });
  createEnvironment = (p: string, key: string, name: string, requiresComment: boolean) =>
    this.request<ProjectDto>('POST', `/projects/${p}/environments`, { key, name, requiresComment });

  flags = (p: string, archived = false) => this.request<FlagSummary[]>('GET', `/projects/${p}/flags${archived ? '?archived=true' : ''}`);
  flag = (p: string, f: string) => this.request<FlagDetail>('GET', `/projects/${p}/flags/${enc(f)}`);
  createFlag = (p: string, req: CreateFlagRequest) => this.request<FlagDetail>('POST', `/projects/${p}/flags`, req);
  updateFlag = (p: string, f: string, req: unknown) => this.request<FlagDetail>('PUT', `/projects/${p}/flags/${enc(f)}`, req);
  archiveFlag = (p: string, f: string) => this.request<void>('POST', `/projects/${p}/flags/${enc(f)}/archive`);
  restoreFlag = (p: string, f: string) => this.request<void>('POST', `/projects/${p}/flags/${enc(f)}/restore`);
  killFlag = (p: string, f: string, comment: string | null) => this.request<FlagDetail>('POST', `/projects/${p}/flags/${enc(f)}/kill`, { enabled: false, comment });
  saveConfig = (p: string, f: string, env: string, req: UpdateFlagConfigRequest) =>
    this.request<FlagDetail>('PUT', `/projects/${p}/flags/${enc(f)}/environments/${env}`, req);
  toggle = (p: string, f: string, env: string, enabled: boolean, comment: string | null) =>
    this.request<FlagDetail>('POST', `/projects/${p}/flags/${enc(f)}/environments/${env}/toggle`, { enabled, comment });

  segments = (p: string) => this.request<SegmentDto[]>('GET', `/projects/${p}/segments`);
  saveSegment = (p: string, s: Partial<SegmentDto> & { expectedVersion?: number | null; comment?: string | null }) =>
    this.request<SegmentDto>('PUT', `/projects/${p}/segments`, s);
  deleteSegment = (p: string, key: string) => this.request<void>('DELETE', `/projects/${p}/segments/${enc(key)}`);

  sdkKeys = (p: string) => this.request<SdkKeyDto[]>('GET', `/projects/${p}/sdk-keys`);
  createSdkKey = (p: string, env: string, kind: SdkKeyKind, name: string) =>
    this.request<SdkKeyDto>('POST', `/projects/${p}/environments/${env}/sdk-keys`, { kind, name });
  revokeSdkKey = (p: string, id: string) => this.request<void>('DELETE', `/projects/${p}/sdk-keys/${id}`);

  tokens = () => this.request<AccessTokenDto[]>('GET', '/tokens');
  createToken = (name: string, role: AccessRole, expiresInDays: number | null) => this.request<AccessTokenDto>('POST', '/tokens', { name, role, expiresInDays });
  revokeToken = (id: string) => this.request<void>('DELETE', `/tokens/${id}`);

  audit = (p: string, q: { resource?: string; env?: string; before?: number; take?: number } = {}) =>
    this.request<AuditEventDto[]>('GET', `/projects/${p}/audit${query(q)}`);

  evaluate = (p: string, env: string, context: JsonValue, flagKey?: string) =>
    this.request<{ version: number; results: EvaluationResult[] }>('POST', `/projects/${p}/environments/${env}/evaluate`, { context, flagKey });

  experiments = (p: string) => this.request<ExperimentDto[]>('GET', `/projects/${p}/experiments`);
  createExperiment = (p: string, req: CreateExperimentRequest) => this.request<ExperimentDto>('POST', `/projects/${p}/experiments`, req);
  startExperiment = (p: string, key: string) => this.request<ExperimentDto>('POST', `/projects/${p}/experiments/${enc(key)}/start`);
  stopExperiment = (p: string, key: string, winnerVariation: number | null, comment: string | null) =>
    this.request<ExperimentDto>('POST', `/projects/${p}/experiments/${enc(key)}/stop`, { winnerVariation, comment });
  results = (p: string, key: string) => this.request<ExperimentResultsDto>('GET', `/projects/${p}/experiments/${enc(key)}/results`);
}

const enc = encodeURIComponent;

function query(q: Record<string, string | number | undefined>): string {
  const parts = Object.entries(q).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length ? `?${parts.join('&')}` : '';
}

function safeGet(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}
