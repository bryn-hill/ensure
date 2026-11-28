import type { NetworkEntry, UserAction } from '@ensure/core';
import type { ServerSpan, TraceDetail } from './api';

export type WaterfallKind = 'browser-http' | 'http-server' | 'http-client' | 'db' | 'internal';

export interface WaterfallRow {
  id: string;
  label: string;
  kind: WaterfallKind;
  depth: number;
  /** Milliseconds from the action's start. */
  startMs: number;
  durationMs: number;
  status: 'ok' | 'error' | 'pending' | 'unset';
  requestId?: string;
  spanId?: string;
}

export interface Waterfall {
  rows: WaterfallRow[];
  totalMs: number;
  /** Requests the server never answered with a matching trace (no Ensure.Diagnostics, or a different backend). */
  unjoined: number;
}

function spanKind(kind: string): WaterfallKind {
  return kind === 'http-server' || kind === 'http-client' || kind === 'db' ? kind : 'internal';
}

/**
 * Lays one user action out on a single timeline: each browser request, and under it the .NET spans that served it.
 * Server clocks drift from the browser's, so each server tree is centred inside the browser request that caused it.
 */
export function buildWaterfall(action: UserAction, requests: NetworkEntry[], detail?: TraceDetail | null, now = Date.now()): Waterfall {
  const t0 = action.timestamp;
  const rows: WaterfallRow[] = [];
  const spans = detail?.spans ?? [];
  const children = new Map<string, ServerSpan[]>();
  for (const s of spans) {
    if (!s.parentSpanId) continue;
    const list = children.get(s.parentSpanId) ?? [];
    list.push(s);
    children.set(s.parentSpanId, list);
  }
  const placed = new Set<string>();
  let unjoined = 0;

  const addTree = (span: ServerSpan, depth: number, offset: number) => {
    placed.add(span.spanId);
    rows.push({
      id: 's-' + span.spanId,
      label: span.name,
      kind: spanKind(span.kind),
      depth,
      startMs: Date.parse(span.start) + offset - t0,
      durationMs: span.durationMs,
      status: span.status === 'error' ? 'error' : span.status === 'ok' ? 'ok' : 'unset',
      spanId: span.spanId,
    });
    const kids = (children.get(span.spanId) ?? []).slice().sort((a, b) => Date.parse(a.start) - Date.parse(b.start));
    for (const kid of kids) if (!placed.has(kid.spanId)) addTree(kid, depth + 1, offset);
  };

  for (const req of requests.slice().sort((a, b) => a.timestamp - b.timestamp)) {
    const duration = req.durationMs ?? Math.max(0, now - req.timestamp);
    const failed = req.error !== undefined || (req.status ?? 0) >= 400;
    rows.push({
      id: 'r-' + req.id,
      label: `${req.method} ${shortUrl(req.url)}`,
      kind: 'browser-http',
      depth: 0,
      startMs: req.timestamp - t0,
      durationMs: duration,
      status: req.pending ? 'pending' : failed ? 'error' : 'ok',
      requestId: req.id,
    });

    const root = spans.find((s) => s.kind === 'http-server' && s.parentSpanId === req.spanId);
    if (!root) {
      if (!req.pending && !req.serverTraceId) unjoined++;
      continue;
    }
    const centredStart = req.timestamp + Math.max(0, (duration - root.durationMs) / 2);
    addTree(root, 1, centredStart - Date.parse(root.start));
  }

  // Server work in this trace that no browser request explains (background jobs, a request from another tab).
  for (const span of spans) {
    if (placed.has(span.spanId)) continue;
    if (span.parentSpanId && spans.some((p) => p.spanId === span.parentSpanId)) continue;
    addTree(span, 0, 0);
  }

  const totalMs = Math.max(1, ...rows.map((r) => r.startMs + r.durationMs));
  return { rows, totalMs, unjoined };
}

export function shortUrl(url: string): string {
  try {
    const u = new URL(url, 'http://local');
    return u.origin === 'http://local' || (typeof location !== 'undefined' && u.origin === location.origin)
      ? u.pathname + u.search
      : u.host + u.pathname;
  } catch {
    return url;
  }
}

export function formatMs(ms: number | undefined | null): string {
  if (ms === undefined || ms === null || Number.isNaN(ms)) return '…';
  if (ms >= 1000) return (ms / 1000).toFixed(ms >= 10000 ? 0 : 1) + ' s';
  return Math.round(ms) + ' ms';
}
