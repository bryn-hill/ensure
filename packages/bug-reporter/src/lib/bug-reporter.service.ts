import { HttpBackend, HttpClient, HttpHeaders } from '@angular/common/http';
import { ApplicationRef, ComponentRef, EnvironmentInjector, Injectable, createComponent, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ENSURE_CONFIG, ENSURE_CONTEXT_CONTRIBUTORS, EnsureCapture, EnsureRedactor, EnsureTrace, collectEnsureContext } from '@ensure/core';
import { firstValueFrom } from 'rxjs';
import { Shape, renderAll } from './annotate/shapes';
import { ATTR, BUG_REPORTER_OPTIONS, BUG_REPORT_CONTEXT, BugReporterOptions, TextMode } from './options';
import { BugReportPayload, SubmitResult } from './payload';
import { Screenshot, canvasToBlob, captureScreenshot } from './screenshot';
import { Selectors } from './scramble';

export interface Draft {
  title: string;
  description: string;
  kind: string;
  shapes: Shape[];
  screenshot: Screenshot | null;
  attachments: File[];
}

@Injectable({ providedIn: 'root' })
export class BugReporter {
  private readonly config = inject(ENSURE_CONFIG);
  private readonly options: BugReporterOptions = inject(BUG_REPORTER_OPTIONS, { optional: true }) ?? {};
  private readonly capture = inject(EnsureCapture);
  private readonly redactor = inject(EnsureRedactor);
  private readonly trace = inject(EnsureTrace, { optional: true });
  private readonly router = inject(Router, { optional: true });
  private readonly contributors = inject(BUG_REPORT_CONTEXT, { optional: true }) ?? [];
  private readonly sharedContributors = inject(ENSURE_CONTEXT_CONTRIBUTORS, { optional: true }) ?? [];
  // Bypass interceptors so our own upload is not recorded in the network log.
  private readonly http = new HttpClient(inject(HttpBackend));
  private readonly appRef = inject(ApplicationRef);
  private readonly injector = inject(EnvironmentInjector);
  private shell?: ComponentRef<unknown>;
  private seed = Math.floor(Math.random() * 2 ** 31);

  /** True while the dialog is open. */
  readonly isOpen = signal(false);
  /** True while a screenshot is being rendered. */
  readonly busy = signal(false);

  get opts(): Required<Pick<BugReporterOptions, 'textMode' | 'area' | 'maxScale'>> & BugReporterOptions {
    return { textMode: 'scramble-all', area: 'viewport', maxScale: 2, ...this.options };
  }

  /** Opens the reporter: takes a screenshot first, then shows the dialog. */
  async open(): Promise<void> {
    if (this.isOpen() || this.busy()) return;
    await this.mount();
    this.seed = Math.floor(Math.random() * 2 ** 31);
    this.isOpen.set(true);
  }

  close() { this.isOpen.set(false); }

  /** Mounts the launcher/dialog host into document.body once. */
  async mount(): Promise<void> {
    if (this.shell || typeof document === 'undefined') return;
    const { BugReporterShell } = await import('./shell.component');
    this.shell = createComponent(BugReporterShell, { environmentInjector: this.injector });
    this.shell.location.nativeElement.setAttribute(ATTR.ignore, '');
    document.body.appendChild(this.shell.location.nativeElement);
    this.appRef.attachView(this.shell.hostView);
  }

  selectors(): Selectors {
    const a = this.config.redaction?.selectors ?? {};
    const b = this.options.selectors ?? {};
    return {
      redact: [...(a.redact ?? []), ...(b.redact ?? [])],
      scramble: [...(a.scramble ?? []), ...(b.scramble ?? [])],
      keep: [...(a.keep ?? []), ...(b.keep ?? [])],
    };
  }

  async screenshot(mode: TextMode): Promise<Screenshot> {
    this.busy.set(true);
    try {
      return await captureScreenshot({
        mode,
        images: this.options.images ?? (mode === 'scramble-all' ? 'blur' : 'keep'),
        area: this.opts.area,
        selectors: this.selectors(),
        seed: this.seed,
        maxScale: this.opts.maxScale,
      });
    } finally {
      this.busy.set(false);
    }
  }

  /** Counts shown as "attached automatically" in the dialog. */
  summary() {
    const s = this.capture.snapshot();
    return {
      console: s.console.length,
      network: s.network.length,
      errors: s.errors.length,
      failed: s.network.filter(n => !n.status || n.status >= 400 || n.error).length,
    };
  }

  async buildPayload(draft: Draft): Promise<BugReportPayload> {
    const snap = this.capture.snapshot();
    let flags: Record<string, unknown> | undefined;
    let context: Record<string, unknown> | undefined;
    // Shared core contributors (e.g. withFlags()) first, then bug-reporter-specific ones.
    const shared = await collectEnsureContext(this.sharedContributors).catch(() => ({} as Record<string, Record<string, unknown>>));
    const all = [() => shared, ...this.contributors];
    for (const fn of all) {
      try {
        const c = await fn();
        if (!c) continue;
        for (const [key, value] of Object.entries(c)) {
          if (!value || typeof value !== 'object') continue;
          if (key === 'flags') flags = { ...flags, ...value };
          else if (key === 'context') context = { ...context, ...value };
          else context = { ...context, [key]: { ...((context?.[key] as object) ?? {}), ...value } };
        }
      } catch (e) {
        // A broken contributor must never stop a report.
      }
    }
    const pins = draft.shapes.filter(s => s.type === 'pin' && s.note.trim()) as Extract<Shape, { type: 'pin' }>[];
    const description = [draft.description.trim(), pins.length ? 'Pins:\n' + pins.map(p => `${p.n}. ${p.note.trim()}`).join('\n') : '']
      .filter(Boolean).join('\n\n');

    const payload: BugReportPayload = {
      title: draft.title.trim() || 'Untitled report',
      description,
      kind: draft.kind,
      app: { name: this.config.appName, environment: this.config.environment, release: this.config.release },
      page: {
        url: location.origin + location.pathname,
        route: this.routePattern(),
        title: document.title,
        userAgent: navigator.userAgent,
      },
      client: {
        language: navigator.language,
        timezone: snap.environment?.timeZone ?? Intl.DateTimeFormat().resolvedOptions().timeZone,
        viewport: { w: window.innerWidth, h: window.innerHeight },
        screen: { w: screen.width, h: screen.height },
        dpr: window.devicePixelRatio,
        platform: (navigator as Navigator & { userAgentData?: { platform?: string } }).userAgentData?.platform ?? navigator.platform,
        online: navigator.onLine,
        memoryMb: (performance as Performance & { memory?: { usedJSHeapSize: number } }).memory
          ? Math.round((performance as Performance & { memory: { usedJSHeapSize: number } }).memory.usedJSHeapSize / 1048576) : undefined,
      },
      reporterId: this.options.reporterId?.() ?? undefined,
      sessionId: snap.environment?.sessionId ?? this.sessionId(),
      traceId: this.trace?.currentTraceId(),
      flags,
      context,
      console: snap.console.map(c => ({ level: c.level, ts: c.timestamp, message: c.message, traceId: c.traceId })),
      network: snap.network.map(n => {
        const failed = !n.status || n.status >= 400 || !!n.error;
        return {
          ts: n.timestamp, method: n.method, url: n.url, status: n.status, durationMs: n.durationMs, serverMs: n.serverMs,
          error: n.error, traceId: n.traceId, serverTraceId: n.serverTraceId,
          // Bodies (already redacted by core) only for failed calls, to keep reports small.
          requestBody: failed ? n.requestBody : undefined, responseBody: failed ? n.responseBody : undefined,
        };
      }),
      errors: snap.errors.map(e => ({ ts: e.timestamp, message: e.message, stack: e.stack, source: e.source, traceId: e.traceId })),
      breadcrumbs: [
        ...snap.navigation.map(n => ({ ts: n.timestamp, type: 'navigation', message: `${n.from || '(start)'} → ${n.to}` })),
        ...snap.actions.filter(a => a.kind !== 'navigation').map(a => ({ ts: a.timestamp, type: a.kind, message: a.label, traceId: a.traceId })),
      ].sort((a, b) => a.ts - b.ts),
      annotations: draft.shapes,
    };
    // Titles and descriptions are typed by the reporter; logs may hold anything. Redact all of it.
    return this.redactor.redactJson(payload);
  }

  async submit(draft: Draft): Promise<SubmitResult> {
    const payload = await this.buildPayload(draft);
    const form = new FormData();
    form.append('report', new Blob([JSON.stringify(payload)], { type: 'application/json' }), 'report.json');
    if (draft.screenshot) {
      const shot = draft.screenshot;
      const k = shot.scale;
      const out = document.createElement('canvas');
      out.width = shot.width; out.height = shot.height;
      const ctx = out.getContext('2d')!;
      renderAll(ctx, shot.canvas, draft.shapes, { annotations: false, k });
      form.append('screenshot', await canvasToBlob(out), 'screenshot.png');
      if (draft.shapes.some(s => s.type !== 'blur')) {
        renderAll(ctx, shot.canvas, draft.shapes, { annotations: true, k });
        form.append('annotated', await canvasToBlob(out), 'annotated.png');
      }
    }
    draft.attachments.slice(0, 5).forEach(f => form.append('attachments', f, f.name));

    let headers = new HttpHeaders();
    if (this.options.apiKey) headers = headers.set('X-Ensure-Key', this.options.apiKey);
    const url = this.options.endpoint ?? `${this.config.endpoint.replace(/\/$/, '')}/bug-reports/reports`;
    return firstValueFrom(this.http.post<SubmitResult>(url, form, { headers }));
  }

  private routePattern(): string | undefined {
    if (!this.router) return undefined;
    let r = this.router.routerState.snapshot.root;
    const parts: string[] = [];
    while (r.firstChild) { r = r.firstChild; if (r.routeConfig?.path) parts.push(r.routeConfig.path); }
    return '/' + parts.join('/');
  }

  private sessionId(): string {
    try {
      const key = 'ensure.session';
      let id = sessionStorage.getItem(key);
      if (!id) { id = crypto.randomUUID(); sessionStorage.setItem(key, id); }
      return id;
    } catch { return 'unavailable'; }
  }
}
