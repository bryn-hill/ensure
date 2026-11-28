import { Shape } from './annotate/shapes';

/** JSON sent as the "report" part. Mirrors Ensure.BugReports IngestPayload on the server. */
export interface BugReportPayload {
  title: string;
  description?: string;
  kind?: string;
  app?: { name?: string; environment?: string; release?: string };
  page?: { url?: string; route?: string; title?: string; userAgent?: string };
  client?: Record<string, unknown>;
  reporterId?: string;
  sessionId?: string;
  traceId?: string;
  flags?: Record<string, unknown>;
  context?: Record<string, unknown>;
  console?: { level: string; ts: number; message: string; traceId?: string }[];
  network?: {
    ts: number; method: string; url: string; status?: number; durationMs?: number; serverMs?: number; error?: string;
    traceId?: string; serverTraceId?: string; requestBody?: string; responseBody?: string;
  }[];
  errors?: { ts: number; message: string; stack?: string; source?: string; traceId?: string }[];
  breadcrumbs?: { ts: number; type: string; message: string; traceId?: string }[];
  annotations?: Shape[];
}

export interface SubmitResult { id: string }
