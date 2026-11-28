import { ErrorHandler, Injectable, Signal, inject, signal } from '@angular/core';
import { ENSURE_CONFIG, resolveConfig } from './config';
import { EnsureRedactor } from './redactor';
import { RingBuffer } from './ring-buffer';
import { EnsureTrace } from './trace';

export interface EntryBase {
  id: string;
  /** Epoch milliseconds. */
  timestamp: number;
  traceId?: string;
}

export type ConsoleLevel = 'debug' | 'info' | 'log' | 'warn' | 'error';

export interface ConsoleEntry extends EntryBase {
  level: ConsoleLevel;
  message: string;
}

export interface NetworkEntry extends EntryBase {
  method: string;
  url: string;
  spanId?: string;
  actionId?: string;
  status?: number;
  statusText?: string;
  durationMs?: number;
  /** From the server's Server-Timing app;dur. */
  serverMs?: number;
  /** x-ensure-trace-id echoed by the .NET side, proving the request was joined. */
  serverTraceId?: string;
  requestHeaders: Record<string, string>;
  responseHeaders?: Record<string, string>;
  requestBody?: string;
  responseBody?: string;
  error?: string;
  /** Persona the server says it applied, if any. */
  persona?: string;
  pending: boolean;
}

export type ErrorSource = 'angular' | 'window' | 'promise' | 'http';

export interface ErrorEntry extends EntryBase {
  source: ErrorSource;
  message: string;
  stack?: string;
  url?: string;
}

export interface NavigationEntry extends EntryBase {
  from: string;
  to: string;
  kind: 'push' | 'replace' | 'pop' | 'load';
}

export interface UserAction extends EntryBase {
  traceId: string;
  kind: 'load' | 'click' | 'submit' | 'navigation';
  label: string;
  url: string;
  requestIds: string[];
}

export interface CaptureEnvironment {
  appName: string;
  environment?: string;
  release?: string;
  sessionId: string;
  url: string;
  userAgent: string;
  language: string;
  viewport: { width: number; height: number; devicePixelRatio: number };
  timeZone: string;
  capturedAt: number;
}

export interface CaptureSnapshot {
  environment: CaptureEnvironment;
  console: ConsoleEntry[];
  network: NetworkEntry[];
  errors: ErrorEntry[];
  navigation: NavigationEntry[];
  actions: UserAction[];
}

let counter = 0;
const nextId = (prefix: string) => `${prefix}-${Date.now().toString(36)}-${(counter++).toString(36)}`;

const MAX_MESSAGE = 2000;

/**
 * Records what happened in the browser: console output, errors, network calls, navigation and user actions.
 * Everything is redacted on the way in and kept in fixed-size buffers.
 */
@Injectable({ providedIn: 'root' })
export class EnsureCapture {
  private readonly config = inject(ENSURE_CONFIG, { optional: true }) ?? resolveConfig({ appName: 'app' });
  private readonly redactor = inject(EnsureRedactor);
  private readonly trace = inject(EnsureTrace);

  private readonly consoleBuffer = new RingBuffer<ConsoleEntry>(this.config.capacity.console);
  private readonly networkBuffer = new RingBuffer<NetworkEntry>(this.config.capacity.network);
  private readonly errorBuffer = new RingBuffer<ErrorEntry>(this.config.capacity.errors);
  private readonly navigationBuffer = new RingBuffer<NavigationEntry>(this.config.capacity.navigation);
  private readonly actionBuffer = new RingBuffer<UserAction>(this.config.capacity.actions);

  private readonly consoleSignal = signal<ConsoleEntry[]>([]);
  private readonly networkSignal = signal<NetworkEntry[]>([]);
  private readonly errorSignal = signal<ErrorEntry[]>([]);
  private readonly navigationSignal = signal<NavigationEntry[]>([]);
  private readonly actionSignal = signal<UserAction[]>([]);

  readonly console: Signal<ConsoleEntry[]> = this.consoleSignal.asReadonly();
  readonly network: Signal<NetworkEntry[]> = this.networkSignal.asReadonly();
  readonly errors: Signal<ErrorEntry[]> = this.errorSignal.asReadonly();
  readonly navigation: Signal<NavigationEntry[]> = this.navigationSignal.asReadonly();
  readonly actions: Signal<UserAction[]> = this.actionSignal.asReadonly();

  private installed = false;
  private recording = false;
  private teardown: (() => void)[] = [];

  /** Starts listening. Called by provideEnsure(); safe to call more than once and a no-op outside a browser. */
  install(): void {
    if (this.installed || typeof window === 'undefined' || typeof document === 'undefined') return;
    this.installed = true;
    this.patchConsole();
    this.listenForErrors();
    this.listenForNavigation();
    this.listenForActions();
    this.startAction('load', 'Page load');
  }

  uninstall(): void {
    for (const fn of this.teardown.splice(0)) fn();
    this.installed = false;
  }

  // ---- recording API, also used by the interceptor and the ErrorHandler ----

  recordConsole(level: ConsoleLevel, args: unknown[]): void {
    const message = this.redactor.redactText(args.map((a) => stringify(a)).join(' ')).slice(0, MAX_MESSAGE);
    this.consoleBuffer.push({ id: nextId('c'), timestamp: Date.now(), level, message, traceId: this.trace.activeAction()?.traceId });
    this.consoleSignal.set(this.consoleBuffer.toArray());
  }

  recordError(source: ErrorSource, error: unknown, traceId?: string): void {
    const err = unwrapError(error);
    this.errorBuffer.push({
      id: nextId('e'),
      timestamp: Date.now(),
      source,
      message: this.redactor.redactText(err.message).slice(0, MAX_MESSAGE),
      stack: err.stack ? this.redactor.redactText(err.stack).slice(0, 8000) : undefined,
      url: location.href,
      traceId: traceId ?? this.trace.activeAction()?.traceId,
    });
    this.errorSignal.set(this.errorBuffer.toArray());
  }

  /** Adds or replaces a network entry (the interceptor calls this at start and again at completion). */
  recordNetwork(entry: NetworkEntry): void {
    const all = this.networkBuffer.toArray();
    const index = all.findIndex((e) => e.id === entry.id);
    if (index >= 0) {
      all[index] = entry;
      this.networkBuffer.clear();
      for (const e of all) this.networkBuffer.push(e);
    } else {
      this.networkBuffer.push(entry);
      if (entry.actionId) this.attachRequest(entry.actionId, entry.id);
    }
    this.networkSignal.set(this.networkBuffer.toArray());
  }

  recordNavigation(kind: NavigationEntry['kind'], from: string, to: string): void {
    if (from === to && kind !== 'load') return;
    const action = this.startAction('navigation', 'Navigate to ' + pathOf(to), to);
    this.navigationBuffer.push({ id: nextId('n'), timestamp: Date.now(), kind, from, to, traceId: action.traceId });
    this.navigationSignal.set(this.navigationBuffer.toArray());
  }

  startAction(kind: UserAction['kind'], label: string, url = typeof location === 'undefined' ? '' : location.href): UserAction {
    const id = nextId('a');
    const active = this.trace.beginAction(id);
    const action: UserAction = { id, timestamp: active.startedAt, traceId: active.traceId, kind, label, url, requestIds: [] };
    this.actionBuffer.push(action);
    this.actionSignal.set(this.actionBuffer.toArray());
    return action;
  }

  snapshot(): CaptureSnapshot {
    const clone = <T>(items: T[]): T[] => items.map((i) => ({ ...i }));
    return {
      environment: this.environment(),
      console: clone(this.consoleBuffer.toArray()),
      network: clone(this.networkBuffer.toArray()),
      errors: clone(this.errorBuffer.toArray()),
      navigation: clone(this.navigationBuffer.toArray()),
      actions: this.actionBuffer.toArray().map((a) => ({ ...a, requestIds: [...a.requestIds] })),
    };
  }

  environment(): CaptureEnvironment {
    const hasWindow = typeof window !== 'undefined';
    return {
      appName: this.config.appName,
      environment: this.config.environment,
      release: this.config.release,
      sessionId: this.trace.sessionId,
      url: hasWindow ? location.href : '',
      userAgent: hasWindow ? navigator.userAgent : '',
      language: hasWindow ? navigator.language : '',
      viewport: hasWindow
        ? { width: innerWidth, height: innerHeight, devicePixelRatio: devicePixelRatio }
        : { width: 0, height: 0, devicePixelRatio: 1 },
      timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
      capturedAt: Date.now(),
    };
  }

  clear(): void {
    for (const b of [this.consoleBuffer, this.networkBuffer, this.errorBuffer, this.navigationBuffer, this.actionBuffer]) b.clear();
    this.consoleSignal.set([]);
    this.networkSignal.set([]);
    this.errorSignal.set([]);
    this.navigationSignal.set([]);
    this.actionSignal.set([]);
  }

  // ---- listeners ----

  private attachRequest(actionId: string, requestId: string): void {
    const actions = this.actionBuffer.toArray();
    const action = actions.find((a) => a.id === actionId);
    if (!action) return;
    action.requestIds = [...action.requestIds, requestId];
    this.actionSignal.set([...actions]);
  }

  private patchConsole(): void {
    const levels: ConsoleLevel[] = ['debug', 'info', 'log', 'warn', 'error'];
    const target = console as unknown as Record<ConsoleLevel, (...args: unknown[]) => void>;
    for (const level of levels) {
      const original = target[level];
      if (typeof original !== 'function') continue;
      const patched = (...args: unknown[]) => {
        if (!this.recording) {
          this.recording = true;
          try {
            this.recordConsole(level, args);
          } finally {
            this.recording = false;
          }
        }
        original.apply(console, args);
      };
      target[level] = patched;
      this.teardown.push(() => {
        if (target[level] === patched) target[level] = original;
      });
    }
  }

  private listenForErrors(): void {
    const onError = (e: ErrorEvent) => this.recordError('window', e.error ?? e.message);
    const onRejection = (e: PromiseRejectionEvent) => this.recordError('promise', e.reason);
    window.addEventListener('error', onError);
    window.addEventListener('unhandledrejection', onRejection);
    this.teardown.push(() => {
      window.removeEventListener('error', onError);
      window.removeEventListener('unhandledrejection', onRejection);
    });
  }

  private listenForNavigation(): void {
    let last = location.href;
    const wrap = (method: 'pushState' | 'replaceState', kind: 'push' | 'replace') => {
      const original = history[method];
      const patched = function (this: History, ...args: Parameters<History['pushState']>) {
        const result = original.apply(this, args);
        notify(kind);
        return result;
      };
      history[method] = patched;
      this.teardown.push(() => {
        if (history[method] === patched) history[method] = original;
      });
    };
    const notify = (kind: NavigationEntry['kind']) => {
      const now = location.href;
      if (now === last) return;
      const from = last;
      last = now;
      this.recordNavigation(kind, from, now);
    };
    wrap('pushState', 'push');
    wrap('replaceState', 'replace');
    const onPop = () => notify('pop');
    window.addEventListener('popstate', onPop);
    this.teardown.push(() => window.removeEventListener('popstate', onPop));
  }

  private listenForActions(): void {
    const onClick = (e: Event) => {
      const target = e.target instanceof Element ? e.target : null;
      if (!target || target.closest('[data-ensure-ignore]')) return;
      const el = target.closest('button, a, [role="button"], [role="menuitem"], [role="tab"], input[type="submit"], input[type="button"], label, summary') ?? target;
      this.startAction('click', 'Click ' + this.describe(el));
    };
    const onSubmit = (e: Event) => {
      const form = e.target instanceof HTMLFormElement ? e.target : null;
      if (!form || form.closest('[data-ensure-ignore]')) return;
      const name = form.getAttribute('aria-label') ?? form.getAttribute('name') ?? form.id ?? 'form';
      this.startAction('submit', 'Submit ' + this.redactor.redactText(name || 'form'));
    };
    document.addEventListener('click', onClick, true);
    document.addEventListener('submit', onSubmit, true);
    this.teardown.push(() => {
      document.removeEventListener('click', onClick, true);
      document.removeEventListener('submit', onSubmit, true);
    });
  }

  private describe(el: Element): string {
    const label =
      el.getAttribute('aria-label') ??
      el.getAttribute('title') ??
      (el instanceof HTMLInputElement ? el.value || el.name : el.textContent) ??
      '';
    const text = this.redactor.redactText(label.replace(/[“”"]/g, '').replace(/\s+/g, ' ').trim()).slice(0, 60);
    return text ? `“${text}”` : `<${el.tagName.toLowerCase()}>`;
  }
}

/** Sends Angular's own errors to the capture, then to the console as usual. */
@Injectable()
export class EnsureErrorHandler implements ErrorHandler {
  private readonly capture = inject(EnsureCapture);

  handleError(error: unknown): void {
    this.capture.recordError('angular', error);
    // The console patch also records this; the duplicate is filtered by the panel using the message.
    console.error(error);
  }
}

export function unwrapError(error: unknown): { message: string; stack?: string } {
  if (error instanceof Error) return { message: `${error.name}: ${error.message}`, stack: error.stack };
  if (typeof error === 'string') return { message: error };
  if (error && typeof error === 'object') {
    const e = error as { message?: unknown; rejection?: unknown };
    if (e.rejection) return unwrapError(e.rejection);
    if (typeof e.message === 'string') return { message: e.message };
  }
  return { message: stringify(error) };
}

export function stringify(value: unknown): string {
  if (typeof value === 'string') return value;
  if (value instanceof Error) return `${value.name}: ${value.message}`;
  if (value === undefined) return 'undefined';
  try {
    const seen = new WeakSet<object>();
    return JSON.stringify(value, (_k, v) => {
      if (v && typeof v === 'object') {
        if (seen.has(v)) return '[circular]';
        seen.add(v);
      }
      return v;
    }) ?? String(value);
  } catch {
    return String(value);
  }
}

function pathOf(url: string): string {
  try {
    const u = new URL(url, 'http://x');
    return u.pathname + u.search;
  } catch {
    return url;
  }
}
