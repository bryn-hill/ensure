import { Injectable } from '@angular/core';

function randomHex(bytes: number): string {
  const buffer = new Uint8Array(bytes);
  crypto.getRandomValues(buffer);
  let hex = '';
  for (const b of buffer) hex += b.toString(16).padStart(2, '0');
  // W3C forbids all-zero ids.
  return /^0+$/.test(hex) ? randomHex(bytes) : hex;
}

export interface ActiveAction {
  id: string;
  traceId: string;
  startedAt: number;
  lastActivity: number;
}

/**
 * W3C trace context for the browser. A user action (click, submit, navigation) opens a trace; every request made
 * while it is active shares its trace ID, so the .NET side's spans and logs line up under the same action.
 */
@Injectable({ providedIn: 'root' })
export class EnsureTrace {
  /** How long after the last request an action stays open. */
  static readonly ACTION_IDLE_MS = 1500;
  /** Hard cap on how long one action can collect requests. */
  static readonly ACTION_MAX_MS = 10000;

  readonly sessionId = randomHex(8);
  private active: ActiveAction | null = null;

  newTraceId(): string {
    return randomHex(16);
  }

  newSpanId(): string {
    return randomHex(8);
  }

  beginAction(id: string, traceId = this.newTraceId(), now = Date.now()): ActiveAction {
    this.active = { id, traceId, startedAt: now, lastActivity: now };
    return this.active;
  }

  /** The open action, if any, refreshed as activity. */
  activeAction(now = Date.now()): ActiveAction | null {
    const a = this.active;
    if (!a) return null;
    if (now - a.lastActivity > EnsureTrace.ACTION_IDLE_MS || now - a.startedAt > EnsureTrace.ACTION_MAX_MS) {
      this.active = null;
      return null;
    }
    return a;
  }

  touch(now = Date.now()): void {
    if (this.active) this.active.lastActivity = now;
  }

  /** Trace ID of the open action, or a fresh one for background work. */
  currentTraceId(now = Date.now()): string {
    return this.activeAction(now)?.traceId ?? this.newTraceId();
  }

  traceparent(traceId = this.currentTraceId(), spanId = this.newSpanId()): string {
    return `00-${traceId}-${spanId}-01`;
  }
}
