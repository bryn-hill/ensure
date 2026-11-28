import {
  computed,
  DestroyRef,
  inject,
  Injectable,
  InjectionToken,
  PLATFORM_ID,
  Signal,
  signal,
} from '@angular/core';
import { isPlatformBrowser } from '@angular/common';
import { ENSURE_FLAGS_CONFIG } from './config';
import { FlagContext, JsonValue } from './evaluation/models';

/** One flag as the app currently sees it. The diagnostics panel's Flags tab renders these. */
export interface FlagSnapshot {
  key: string;
  value: unknown;
  /** Variation index, or null when the value came from an override or a default. */
  variant: number | null;
  source: 'server' | 'override' | 'cache' | 'default';
  reason?: string;
  experimentKey?: string;
}

interface ServerFlag {
  value: JsonValue | undefined;
  variation: number | null;
  reason: string;
  experimentKey?: string | null;
}

interface EvaluateResponse {
  version: number;
  flags: Record<string, ServerFlag>;
}

type SdkEvent =
  | { kind: 'exposure'; experimentKey: string; flagKey: string; variation: number; contextKey: string; timestamp: number }
  | { kind: 'track'; metricKey: string; contextKey: string; value?: number; timestamp: number }
  | { kind: 'usage'; flagKey: string; count: number };

/** Base URL resolved from ENSURE_CONFIG when provided through withFlags(). */
export const ENSURE_FLAGS_ENDPOINT = new InjectionToken<string>('ENSURE_FLAGS_ENDPOINT', {
  factory: () => '/_ensure/flags',
});

const ANON_KEY = 'ensure.flags.anonymous-id';
const OVERRIDES_KEY = 'ensure.flags.overrides';

/**
 * Feature flags for an Angular app. Values come pre-evaluated from the server for the current context, so
 * targeting rules never reach the browser. Reads are synchronous signals; updates stream in live.
 *
 * ```ts
 * readonly newCheckout = inject(EnsureFlags).bool('checkout.new-flow');
 * ```
 */
@Injectable({ providedIn: 'root' })
export class EnsureFlags {
  private readonly config = inject(ENSURE_FLAGS_CONFIG);
  private readonly endpoint = this.config.endpoint ?? inject(ENSURE_FLAGS_ENDPOINT);
  private readonly browser = isPlatformBrowser(inject(PLATFORM_ID));
  private readonly storageKey = `ensure.flags.values.${this.config.clientKey.slice(0, 12)}`;

  private readonly server = signal<Record<string, ServerFlag>>({});
  private readonly cached = signal<Record<string, JsonValue>>({});
  private readonly overrides = signal<Record<string, unknown>>({});
  private readonly _context = signal<FlagContext>({});
  private readonly _ready = signal(false);
  private readonly _version = signal(0);
  private readonly _error = signal<string | null>(null);

  private readonly accessed = new Set<string>();
  private readonly exposed = new Set<string>();
  private readonly usage = new Map<string, number>();
  private queue: SdkEvent[] = [];
  private stream: EventSource | null = null;
  private flushTimer: ReturnType<typeof setInterval> | null = null;
  private inflight: AbortController | null = null;

  /** True once values for the current context have arrived from the server. */
  readonly ready: Signal<boolean> = this._ready.asReadonly();
  /** Ruleset version the current values were computed from. */
  readonly version: Signal<number> = this._version.asReadonly();
  /** Last network error, if any. Values keep working from cache/defaults meanwhile. */
  readonly error: Signal<string | null> = this._error.asReadonly();
  readonly context: Signal<FlagContext> = this._context.asReadonly();

  /** Every known flag with where its value came from (server, override, cache, default). */
  readonly flags: Signal<FlagSnapshot[]> = computed(() => {
    const server = this.server();
    const cached = this.cached();
    const overrides = this.overrides();
    const bootstrap = this.config.bootstrap ?? {};
    const keys = new Set([...Object.keys(server), ...Object.keys(cached), ...Object.keys(overrides), ...Object.keys(bootstrap)]);
    return [...keys].sort().map((key) => this.snapshotOf(key, server, cached, overrides, bootstrap));
  });

  constructor() {
    if (this.browser) {
      this.cached.set(this.read(localStorage, this.storageKey) ?? {});
      if (this.config.allowOverrides) this.overrides.set(this.read(sessionStorage, OVERRIDES_KEY) ?? {});
    }
    this._context.set(this.withAnonymousKey(this.config.context ?? {}));
    inject(DestroyRef).onDestroy(() => this.dispose());
  }

  /** Starts fetching and streaming. Called by provideEnsureFlags(); safe to call twice. */
  start(): void {
    if (!this.browser || this.flushTimer) return;
    void this.refresh();
    if (this.config.streaming && typeof EventSource !== 'undefined') this.openStream();
    if (this.config.sendEvents) {
      this.flushTimer = setInterval(() => void this.flush(), this.config.flushIntervalMs);
      addEventListener('pagehide', this.flushOnHide);
    }
  }

  /** Switches the evaluation context (e.g. after login) and fetches fresh values. */
  async identify(context: FlagContext): Promise<void> {
    this._context.set(this.withAnonymousKey(context));
    this._ready.set(false);
    this.exposed.clear();
    await this.refresh();
  }

  /** A boolean flag as a signal. */
  bool(key: string, defaultValue = false): Signal<boolean> {
    return this.value<boolean>(key, defaultValue);
  }

  /** Any flag value as a signal, typed by its default. */
  value<T>(key: string, defaultValue: T): Signal<T> {
    this.accessed.add(key);
    return computed(() => {
      const snap = this.snapshotOf(key, this.server(), this.cached(), this.overrides(), this.config.bootstrap ?? {});
      this.noteRead(key, snap);
      return (snap.source === 'default' && snap.value === undefined ? defaultValue : (snap.value as T)) ?? defaultValue;
    });
  }

  /** Current value without creating a signal (counts as a read for experiments). */
  get<T>(key: string, defaultValue: T): T {
    this.accessed.add(key);
    const snap = this.snapshotOf(key, this.server(), this.cached(), this.overrides(), this.config.bootstrap ?? {});
    this.noteRead(key, snap);
    return snap.value === undefined ? defaultValue : (snap.value as T);
  }

  isEnabled(key: string): boolean {
    return this.get<boolean>(key, false) === true;
  }

  /** Records a metric for A/B results, e.g. track('checkout.completed', 49.99). */
  track(metricKey: string, value?: number): void {
    const contextKey = this.contextKey();
    if (!this.config.sendEvents || !contextKey) return;
    this.enqueue({ kind: 'track', metricKey, contextKey, value, timestamp: Date.now() });
  }

  /** Forces a value locally (this browser tab only). Used by the diagnostics panel. */
  override(key: string, value: unknown): void {
    if (!this.config.allowOverrides) return;
    this.overrides.update((o) => ({ ...o, [key]: value }));
    this.persistOverrides();
  }

  clearOverride(key: string): void {
    this.overrides.update(({ [key]: _, ...rest }) => rest);
    this.persistOverrides();
  }

  clearOverrides(): void {
    this.overrides.set({});
    this.persistOverrides();
  }

  /** Flag values and experiment assignments, for bug reports and support tools. */
  reportContext(): { flags: Record<string, unknown>; experiments: Record<string, number | null> } {
    const flags: Record<string, unknown> = {};
    const experiments: Record<string, number | null> = {};
    for (const f of this.flags()) {
      flags[f.key] = f.source === 'override' ? { value: f.value, overridden: true } : f.value;
      if (f.experimentKey) experiments[f.experimentKey] = f.variant;
    }
    return { flags, experiments };
  }

  /** Sends queued events now. */
  async flush(): Promise<void> {
    for (const [flagKey, count] of this.usage) this.queue.push({ kind: 'usage', flagKey, count });
    this.usage.clear();
    if (this.queue.length === 0) return;
    const events = this.queue.splice(0, 500);
    try {
      const res = await fetch(`${this.endpoint}/sdk/events`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Ensure-Key': this.config.clientKey },
        body: JSON.stringify({ events }),
        keepalive: true,
      });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
    } catch {
      this.queue.unshift(...events);
      this.queue = this.queue.slice(0, 5000);
    }
  }

  // ------------------------------------------------------------ internals

  private async refresh(): Promise<void> {
    if (!this.browser) return;
    this.inflight?.abort();
    const abort = (this.inflight = new AbortController());
    try {
      const res = await fetch(`${this.endpoint}/sdk/evaluate`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Ensure-Key': this.config.clientKey },
        body: JSON.stringify({ context: this._context() }),
        signal: abort.signal,
      });
      if (!res.ok) throw new Error(`Flags request failed: HTTP ${res.status}`);
      const body = (await res.json()) as EvaluateResponse;
      if (abort.signal.aborted) return;
      this.server.set(body.flags);
      this._version.set(body.version);
      this._ready.set(true);
      this._error.set(null);
      if (this.config.persist) {
        const values: Record<string, JsonValue> = {};
        for (const [k, f] of Object.entries(body.flags)) if (f.value !== undefined) values[k] = f.value;
        this.cached.set(values);
        this.write(localStorage, this.storageKey, values);
      }
      for (const key of this.accessed) this.noteRead(key, this.snapshotOf(key, body.flags, {}, this.overrides(), {}));
    } catch (e) {
      if ((e as { name?: string }).name === 'AbortError') return;
      this._error.set(e instanceof Error ? e.message : String(e));
    } finally {
      if (this.inflight === abort) this.inflight = null;
    }
  }

  private openStream(): void {
    const url = `${this.endpoint}/sdk/stream?key=${encodeURIComponent(this.config.clientKey)}`;
    this.stream = new EventSource(url);
    this.stream.addEventListener('ruleset', (e) => {
      const version = Number(JSON.parse((e as MessageEvent<string>).data).version);
      if (version !== this._version()) void this.refresh();
    });
    // EventSource reconnects by itself (the server sends retry: 3000).
  }

  private snapshotOf(
    key: string,
    server: Record<string, ServerFlag>,
    cached: Record<string, JsonValue>,
    overrides: Record<string, unknown>,
    bootstrap: Record<string, JsonValue>,
  ): FlagSnapshot {
    if (key in overrides) return { key, value: overrides[key], variant: null, source: 'override' };
    const s = server[key];
    if (s && s.value !== undefined)
      return { key, value: s.value, variant: s.variation, source: 'server', reason: s.reason, experimentKey: s.experimentKey ?? undefined };
    if (key in cached) return { key, value: cached[key], variant: null, source: 'cache' };
    return { key, value: bootstrap[key], variant: null, source: 'default' };
  }

  /** Counts usage and logs one exposure per experiment per context when a user actually sees an experiment flag. */
  private noteRead(key: string, snap: FlagSnapshot): void {
    if (!this.config.sendEvents || !this.browser) return;
    this.usage.set(key, (this.usage.get(key) ?? 0) + 1);
    if (snap.source !== 'server' || !snap.experimentKey || snap.variant === null) return;
    const contextKey = this.contextKey();
    if (!contextKey) return;
    const dedupe = `${snap.experimentKey}|${contextKey}|${snap.variant}`;
    if (this.exposed.has(dedupe)) return;
    this.exposed.add(dedupe);
    this.enqueue({ kind: 'exposure', experimentKey: snap.experimentKey, flagKey: key, variation: snap.variant, contextKey, timestamp: Date.now() });
  }

  private enqueue(e: SdkEvent): void {
    this.queue.push(e);
    if (this.queue.length > 5000) this.queue.shift();
  }

  private contextKey(): string | null {
    const ctx = this._context();
    const key = ctx['user']?.key ?? Object.values(ctx).find((k) => typeof k?.key === 'string')?.key;
    return typeof key === 'string' ? key : null;
  }

  /** Anonymous visitors get a stable random key so rollouts and experiments stay sticky across visits. */
  private withAnonymousKey(ctx: FlagContext): FlagContext {
    if (Object.values(ctx).some((k) => typeof k?.key === 'string')) return ctx;
    let id = this.browser ? localStorage.getItem(ANON_KEY) : null;
    if (!id) {
      id = typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID() : `${Date.now()}-${Math.random()}`;
      if (this.browser) localStorage.setItem(ANON_KEY, id);
    }
    return { ...ctx, user: { ...(ctx['user'] ?? {}), key: id, anonymous: true } };
  }

  private persistOverrides(): void {
    if (this.browser) this.write(sessionStorage, OVERRIDES_KEY, this.overrides());
  }

  private read<T>(storage: Storage, key: string): T | null {
    try {
      const raw = storage.getItem(key);
      return raw ? (JSON.parse(raw) as T) : null;
    } catch {
      return null;
    }
  }

  private write(storage: Storage, key: string, value: unknown): void {
    try {
      storage.setItem(key, JSON.stringify(value));
    } catch {
      /* storage full or blocked: values still work in memory */
    }
  }

  private readonly flushOnHide = () => void this.flush();

  private dispose(): void {
    this.stream?.close();
    this.inflight?.abort();
    if (this.flushTimer) clearInterval(this.flushTimer);
    if (this.browser) removeEventListener('pagehide', this.flushOnHide);
  }
}
