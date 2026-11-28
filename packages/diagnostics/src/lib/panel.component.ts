import { NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  VERSION,
  ViewEncapsulation,
  computed,
  effect,
  inject,
  signal,
  untracked,
} from '@angular/core';
import { ENSURE_CONFIG, ENSURE_CONTEXT_CONTRIBUTORS, EnsureCapture, EnsureContextSections, NetworkEntry, UserAction, collectEnsureContext } from '@ensure/core';
import {
  CheckResult,
  DiagnosticsApi,
  HealthReport,
  IdentityReport,
  PersonaView,
  ServerInfo,
  ServerLog,
  TraceDetail,
} from './api';
import { EnsureIdentity } from './identity';
import { DiagnosticsTab, ENSURE_DIAGNOSTICS_FLAGS, ENSURE_DIAGNOSTICS_OPTIONS } from './options';
import { buildWaterfall, formatMs, shortUrl } from './waterfall';
import { PANEL_STYLES } from './panel.styles';

interface LogRow {
  key: string;
  time: number;
  side: 'browser' | 'server';
  level: 'debug' | 'info' | 'warn' | 'error';
  category: string;
  message: string;
  traceId?: string | null;
  detail?: string | null;
}

interface ErrorRow {
  key: string;
  time: number;
  side: 'browser' | 'server';
  source: string;
  message: string;
  stack?: string | null;
  traceId?: string | null;
}

const LEVEL_MAP: Record<string, LogRow['level']> = {
  Trace: 'debug',
  Debug: 'debug',
  Information: 'info',
  Warning: 'warn',
  Error: 'error',
  Critical: 'error',
  debug: 'debug',
  info: 'info',
  log: 'info',
  warn: 'warn',
  error: 'error',
};

const HEIGHT_KEY = 'ensure-diagnostics-height';
const MAX_SERVER_LOGS = 2000;

@Component({
  selector: 'ensure-diagnostics-panel',
  encapsulation: ViewEncapsulation.ShadowDom,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NgTemplateOutlet],
  host: { 'data-ensure-ignore': '' },
  styles: [PANEL_STYLES],
  template: `
    @if (!open()) {
      @if (options.launcher) {
        <button type="button" class="launcher" (click)="open.set(true)" [attr.aria-label]="'Open Ensure diagnostics (' + options.hotkey + ')'">
          <span class="dot" [class.bad]="errorCount() > 0"></span>
          Ensure
          @if (errorCount() > 0) { <span class="pill error">{{ errorCount() }}</span> }
          @if (identity.persona(); as p) { <span class="pill persona">{{ p.name }}</span> }
        </button>
      }
    } @else {
      <section class="drawer" [style.height.px]="height()" aria-label="Ensure diagnostics">
        <div class="resize" (pointerdown)="startResize($event)" aria-hidden="true"></div>

        <header class="bar">
          <strong>Ensure diagnostics</strong>
          <span class="meta">{{ envLine() }}</span>
          <span class="grow"></span>
          @if (identity.persona(); as p) {
            <button type="button" class="chip" (click)="tab.set('identity')">Viewing as <strong>{{ p.name }}</strong></button>
          }
          <span class="meta">{{ hotkeyLabel }}</span>
          <button type="button" class="icon" (click)="toggleSize()" [attr.aria-label]="height() > 400 ? 'Make smaller' : 'Make larger'">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path [attr.d]="height() > 400 ? 'M6 9l6 6 6-6' : 'M6 15l6-6 6 6'" /></svg>
          </button>
          <button type="button" class="icon" (click)="open.set(false)" aria-label="Close diagnostics">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M18 6 6 18M6 6l12 12" /></svg>
          </button>
        </header>

        <nav class="tabs" role="tablist" aria-label="Diagnostic tools">
          @for (t of tabs(); track t.id) {
            <button type="button" role="tab" [attr.aria-selected]="tab() === t.id" [class.active]="tab() === t.id" [class.alert]="t.alert" (click)="tab.set(t.id)">
              {{ t.label }}
            </button>
          }
        </nav>

        <div class="body">
          @switch (tab()) {
            @case ('trace') { <ng-container *ngTemplateOutlet="traceTab" /> }
            @case ('network') { <ng-container *ngTemplateOutlet="networkTab" /> }
            @case ('logs') { <ng-container *ngTemplateOutlet="logsTab" /> }
            @case ('errors') { <ng-container *ngTemplateOutlet="errorsTab" /> }
            @case ('identity') { <ng-container *ngTemplateOutlet="identityTab" /> }
            @case ('flags') { <ng-container *ngTemplateOutlet="flagsTab" /> }
            @case ('env') { <ng-container *ngTemplateOutlet="envTab" /> }
          }
        </div>
      </section>
    }

    <!-- TRACE -->
    <ng-template #traceTab>
      <div class="split">
        <aside class="list" aria-label="User actions">
          <div class="section-title">USER ACTIONS</div>
          @for (a of actionRows(); track a.action.id) {
            <button type="button" class="row" [class.selected]="a.action.id === selectedAction()?.id" [class.quiet]="a.requests === 0" (click)="selectAction(a.action.id)">
              <span class="row-main">
                <span class="label">{{ a.action.label }}</span>
                <span class="mono" [class]="speedClass(a.durationMs)">{{ a.requests ? fmt(a.durationMs) : '' }}</span>
              </span>
              <span class="sub" [class.error-ink]="a.errors > 0">
                {{ a.requests }} request{{ a.requests === 1 ? '' : 's' }}@if (a.errors) { · {{ a.errors }} failed } · {{ time(a.action.timestamp) }}
              </span>
            </button>
          } @empty {
            <p class="empty">Click around the app. Each click, form submit and navigation shows here with the requests it caused.</p>
          }
        </aside>

        <div class="detail">
          @if (selectedAction(); as action) {
            <div class="detail-head">
              <h2>{{ action.label }}</h2>
              <span class="sub">Browser → API → database, trace <code>{{ action.traceId.slice(0, 8) }}…</code></span>
              <span class="grow"></span>
              <button type="button" class="btn" (click)="copy(action.traceId)">Copy trace ID</button>
            </div>

            @if (waterfall(); as wf) {
              @if (wf.rows.length === 0) {
                <p class="empty">No requests for this action yet.</p>
              } @else {
                <div class="waterfall" role="table" aria-label="Timeline">
                  <div class="wf-row head" role="row">
                    <span role="columnheader">Span</span>
                    <span role="columnheader" class="scale"><span>0</span><span>{{ fmt(wf.totalMs / 2) }}</span><span>{{ fmt(wf.totalMs) }}</span></span>
                    <span role="columnheader" class="num">Time</span>
                  </div>
                  @for (r of wf.rows; track r.id) {
                    <div class="wf-row" role="row" [class.err]="r.status === 'error'" [class.hinted]="hintedSpans().has(r.spanId ?? '')">
                      <span role="cell" class="wf-label" [style.padding-left.px]="8 + r.depth * 16" [title]="r.label">
                        <span class="kind" [class]="'k-' + r.kind">{{ kindLabel(r.kind) }}</span>{{ r.label }}
                      </span>
                      <span role="cell" class="track">
                        <span class="bar-fill" [class]="'k-' + r.kind" [class.pending]="r.status === 'pending'"
                          [style.left.%]="(r.startMs / wf.totalMs) * 100"
                          [style.width.%]="max(0.6, (r.durationMs / wf.totalMs) * 100)"></span>
                      </span>
                      <span role="cell" class="num mono">{{ fmt(r.durationMs) }}</span>
                    </div>
                  }
                </div>
                @if (wf.unjoined > 0) {
                  <p class="note">{{ wf.unjoined }} request{{ wf.unjoined === 1 ? '' : 's' }} came back without a server trace. Add Ensure.Diagnostics to that API, or list its origin in traceOrigins.</p>
                }
              }
            }

            @for (h of currentDetail()?.hints ?? []; track $index) {
              <div class="hint" [class]="'hint-' + h.severity" role="status">
                <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0zM12 9v4M12 17h.01" /></svg>
                <span>{{ h.message }}</span>
              </div>
            }

            @if ((currentDetail()?.logs?.length ?? 0) > 0) {
              <div class="section-title">SERVER LOGS FOR THIS ACTION</div>
              <div class="code">
                @for (l of currentDetail()!.logs; track l.id) {
                  <div><span class="muted">{{ time(l.timestamp) }}</span> <span [class]="'lv-' + level(l.level)">{{ levelShort(l.level) }}</span> {{ l.message }}</div>
                }
              </div>
            }
          } @else {
            <p class="empty">Pick an action on the left.</p>
          }
        </div>
      </div>
    </ng-template>

    <!-- NETWORK -->
    <ng-template #networkTab>
      <div class="split">
        <div class="list wide" role="table" aria-label="Requests">
          <div class="net-row head" role="row">
            <span>Method</span><span>URL</span><span>Status</span><span class="num">Total</span><span class="num">Server</span>
          </div>
          @for (r of networkRows(); track r.id) {
            <button type="button" class="net-row" role="row" [class.selected]="r.id === selectedRequestId()" [class.err]="isFailed(r)" (click)="selectedRequestId.set(r.id)">
              <span class="mono">{{ r.method }}</span>
              <span class="ellipsis" [title]="r.url">{{ short(r.url) }}</span>
              <span class="mono">{{ r.pending ? '…' : (r.status ?? 'ERR') }}</span>
              <span class="num mono">{{ fmt(r.durationMs) }}</span>
              <span class="num mono" [title]="r.serverTraceId ? 'Joined to server trace' : 'No server trace'">{{ r.serverMs !== undefined ? fmt(r.serverMs) : '–' }}</span>
            </button>
          } @empty {
            <p class="empty">No requests yet. Requests go through HttpClient with ensureInterceptor.</p>
          }
        </div>
        <div class="detail">
          @if (selectedRequest(); as r) {
            <div class="detail-head">
              <h2 class="ellipsis">{{ r.method }} {{ short(r.url) }}</h2>
              <span class="grow"></span>
              @if (r.traceId) { <button type="button" class="btn" (click)="openTrace(r.traceId)">Open trace</button> }
              <button type="button" class="btn" (click)="copy(asFetch(r))">Copy as fetch</button>
              @if (r.method === 'GET') { <button type="button" class="btn" (click)="replay(r)">Replay</button> }
            </div>
            <dl class="kv">
              <dt>Status</dt><dd>{{ r.status ?? '–' }} {{ r.statusText ?? '' }} {{ r.error ?? '' }}</dd>
              <dt>Timing</dt><dd>{{ fmt(r.durationMs) }} total · {{ r.serverMs !== undefined ? fmt(r.serverMs) + ' on the server' : 'no Server-Timing' }}</dd>
              <dt>Trace</dt><dd class="mono">{{ r.traceId }} {{ r.serverTraceId ? '(joined)' : '' }}</dd>
              @if (r.persona) { <dt>Persona</dt><dd>{{ r.persona }}</dd> }
            </dl>
            <div class="section-title">REQUEST HEADERS</div>
            <div class="code">@for (h of entries(r.requestHeaders); track h[0]) { <div><span class="muted">{{ h[0] }}:</span> {{ h[1] }}</div> }</div>
            @if (r.requestBody) { <div class="section-title">REQUEST BODY</div><pre class="code">{{ pretty(r.requestBody) }}</pre> }
            @if (r.responseHeaders) {
              <div class="section-title">RESPONSE HEADERS</div>
              <div class="code">@for (h of entries(r.responseHeaders); track h[0]) { <div><span class="muted">{{ h[0] }}:</span> {{ h[1] }}</div> }</div>
            }
            @if (r.responseBody) { <div class="section-title">RESPONSE BODY</div><pre class="code">{{ pretty(r.responseBody) }}</pre> }
          } @else {
            <p class="empty">Pick a request to see its headers and bodies. Secrets are already redacted.</p>
          }
        </div>
      </div>
    </ng-template>

    <!-- LOGS -->
    <ng-template #logsTab>
      <div class="pad">
        <div class="filters">
          <label>Level
            <select [value]="logLevel()" (change)="logLevel.set($any($event.target).value)">
              <option value="debug">Debug and up</option>
              <option value="info">Info and up</option>
              <option value="warn">Warnings and errors</option>
              <option value="error">Errors only</option>
            </select>
          </label>
          <label>Side
            <select [value]="logSide()" (change)="logSide.set($any($event.target).value)">
              <option value="all">Browser and server</option>
              <option value="browser">Browser</option>
              <option value="server">Server</option>
            </select>
          </label>
          <label class="grow">Search
            <input type="search" [value]="logText()" (input)="logText.set($any($event.target).value)" placeholder="Message, category or trace ID" />
          </label>
          <span class="sub">{{ filteredLogs().length }} shown</span>
        </div>
        <div class="code logs" role="log" aria-live="off">
          @for (l of filteredLogs(); track l.key) {
            <div class="log-line">
              <span class="muted">{{ time(l.time) }}</span>
              <span class="side">{{ l.side === 'browser' ? 'FE' : 'BE' }}</span>
              <span [class]="'lv-' + l.level">{{ l.level.toUpperCase() }}</span>
              <span class="cat" [title]="l.category">{{ l.category }}</span>
              <span class="msg">{{ l.message }}</span>
              @if (l.traceId) { <button type="button" class="link" (click)="openTrace(l.traceId)">trace</button> }
            </div>
          } @empty {
            <p class="empty">Nothing matches.</p>
          }
        </div>
      </div>
    </ng-template>

    <!-- ERRORS -->
    <ng-template #errorsTab>
      <div class="pad stack">
        @for (e of errorRows(); track e.key) {
          <details class="card error-card">
            <summary>
              <span class="pill" [class.error]="true">{{ e.side === 'browser' ? 'Browser' : 'Server' }} · {{ e.source }}</span>
              <span class="msg">{{ e.message }}</span>
              <span class="grow"></span>
              <span class="muted">{{ time(e.time) }}</span>
            </summary>
            @if (e.stack) { <pre class="code">{{ e.stack }}</pre> }
            @if (e.traceId) { <button type="button" class="btn" (click)="openTrace(e.traceId)">Open trace</button> }
          </details>
        } @empty {
          <p class="empty">No errors. Angular errors, unhandled promise rejections, failed requests and server exceptions land here.</p>
        }
      </div>
    </ng-template>

    <!-- IDENTITY -->
    <ng-template #identityTab>
      <div class="pad identity">
        @if (identityReport(); as id) {
          <div class="cols">
            <div class="stack">
              <div class="card">
                <div class="section-title">SIGNED IN AS</div>
                <div>{{ id.real.authenticated ? (id.real.name ?? 'Unknown user') : 'Not signed in' }}</div>
                <div class="sub">
                  Real roles: {{ id.real.roles.join(', ') || 'none' }}
                  @if (id.real.tenant) { · tenant {{ id.real.tenant }} }
                  @if (id.real.expires) { · token expires {{ time(id.real.expires) }} }
                </div>
              </div>

              <div class="row-head">
                <span class="section-title">PERSONAS</span>
                <span class="grow"></span>
                <span class="sub">Simulated: your sign-in stays, roles, groups and scopes are swapped on the server.</span>
              </div>

              @if (!id.switchingAllowedHere) {
                <p class="note">Persona switching is turned off in this environment.</p>
              } @else if (!id.canImpersonate) {
                <p class="note">You need the {{ id.impersonationRole }} app role to switch persona here.</p>
              }

              <button type="button" class="persona" [class.active]="!identity.persona()" (click)="switchTo(null)" [disabled]="busy()">
                <strong>Yourself</strong> <span class="sub">{{ id.real.roles.join(', ') || 'no roles' }}</span>
              </button>
              @for (p of id.personas; track p.name) {
                <button type="button" class="persona" [class.active]="identity.persona()?.name === p.name" (click)="switchTo(p)" [disabled]="busy() || !id.canImpersonate">
                  <strong>{{ p.name }}</strong>
                  @if (identity.persona()?.name === p.name) { <span class="ok-ink"> · active</span> }
                  <span class="sub">{{ describePersona(p) }}</span>
                  @if (p.testUser) { <span class="sub">Real test user: {{ p.testUser }}</span> }
                </button>
              } @empty {
                <p class="note">No personas configured. Add them in AddDiagnostics(o =&gt; o.Identity.Personas.Add(...)).</p>
              }

              @if (personaChanged()) {
                <div class="hint hint-info">
                  <span>Data already on screen was loaded as the previous identity.</span>
                  <span class="grow"></span>
                  <button type="button" class="btn primary" (click)="reload()">Reload page</button>
                </div>
              }
            </div>

            <div class="stack">
              <div class="section-title">WHAT THIS IDENTITY CAN DO</div>
              <label>Policies <input type="text" [value]="checkPolicies()" (input)="checkPolicies.set($any($event.target).value)" placeholder="CanRefund, Admin" /></label>
              <label>Roles <input type="text" [value]="checkRoles()" (input)="checkRoles.set($any($event.target).value)" placeholder="Orders.Read" /></label>
              <button type="button" class="btn" (click)="runChecks()">Check</button>
              <div class="checks">
                @for (c of checkResults(); track c.kind + c.name) {
                  <div class="check" [class.ok-ink]="c.allowed" [class.error-ink]="!c.allowed">
                    <span>{{ c.allowed ? '✓' : '✕' }} {{ c.kind }} {{ c.name }}</span>
                    @if (c.reason) { <span class="sub">{{ c.reason }}</span> }
                  </div>
                }
              </div>
              <div class="section-title">EFFECTIVE CLAIMS</div>
              <div class="code small">
                @for (c of id.effective.claims; track $index) { <div><span class="muted">{{ c.type }}:</span> {{ c.value }}</div> }
              </div>
            </div>
          </div>
        } @else if (identityError()) {
          <p class="empty">Could not load identity from the server: {{ identityError() }}</p>
        } @else {
          <p class="empty">Loading identity…</p>
        }
      </div>
    </ng-template>

    <!-- FLAGS -->
    <ng-template #flagsTab>
      <div class="pad">
        @if (flags; as adapter) {
          <div class="code-table">
            @for (f of adapter.flags(); track f.key) {
              <div class="flag-row">
                <span class="mono">{{ f.key }}</span>
                <span class="mono">{{ show(f.value) }}</span>
                <span class="sub">{{ f.variant ?? '' }} {{ f.source ?? '' }}</span>
                @if (typeof f.value === 'boolean') {
                  <button type="button" class="btn" (click)="adapter.override(f.key, !f.value)">Flip</button>
                }
                @if (f.source === 'override') { <button type="button" class="btn" (click)="adapter.clearOverride(f.key)">Reset</button> }
              </div>
            } @empty {
              <p class="empty">No flags evaluated yet.</p>
            }
          </div>
        } @else {
          <p class="empty">Add &#64;ensure/flags and provide ENSURE_DIAGNOSTICS_FLAGS (useExisting: EnsureFlags) to see and override flags here.</p>
        }
      </div>
    </ng-template>

    <!-- ENV -->
    <ng-template #envTab>
      <div class="pad cols">
        <div class="stack">
          <div class="section-title">BROWSER</div>
          <dl class="kv">
            @for (kv of clientEnv(); track kv[0]) { <dt>{{ kv[0] }}</dt><dd>{{ kv[1] }}</dd> }
          </dl>
          <div class="section-title">HEALTH</div>
          @if (health(); as h) {
            <div class="sub">Overall: <strong [class]="healthClass(h.status)">{{ h.status }}</strong> @if (h.totalMs !== undefined) { in {{ fmt(h.totalMs) }} }</div>
            @if (h.hint) { <p class="note">{{ h.hint }}</p> }
            @for (e of h.entries; track e.name) {
              <div class="check"><span [class]="healthClass(e.status)">● {{ e.name }}</span> <span class="sub">{{ e.status }} · {{ fmt(e.durationMs) }} {{ e.error ?? e.description ?? '' }}</span></div>
            }
          } @else { <p class="empty">Loading…</p> }
          @for (section of appContext(); track section[0]) {
            <div class="section-title">{{ section[0].toUpperCase() }}</div>
            <dl class="kv">
              @for (kv of section[1]; track kv[0]) { <dt>{{ kv[0] }}</dt><dd class="mono">{{ kv[1] }}</dd> }
            </dl>
          }
        </div>
        <div class="stack">
          <div class="section-title">SERVER</div>
          @if (serverInfo(); as s) {
            <dl class="kv">
              <dt>App</dt><dd>{{ s.app }} {{ s.release ?? '' }}</dd>
              <dt>Environment</dt><dd>{{ s.environment }}</dd>
              <dt>Runtime</dt><dd>{{ s.framework }} on {{ s.os }}</dd>
              <dt>Uptime</dt><dd>{{ uptime(s.uptimeSeconds) }}</dd>
              @for (kv of entries(s.runtime); track kv[0]) { <dt>{{ kv[0] }}</dt><dd class="mono">{{ kv[1] }}</dd> }
            </dl>
            @if (s.configuration) {
              <div class="row-head"><span class="section-title">CONFIGURATION</span><span class="grow"></span>
                <input type="search" placeholder="Filter keys" [value]="configFilter()" (input)="configFilter.set($any($event.target).value)" /></div>
              <div class="code small">
                @for (kv of configRows(); track kv[0]) { <div><span class="muted">{{ kv[0] }} =</span> {{ kv[1] }}</div> }
              </div>
            }
          } @else { <p class="empty">Loading…</p> }
        </div>
      </div>
    </ng-template>
  `,
})
export class EnsureDiagnosticsPanel {
  protected readonly options = inject(ENSURE_DIAGNOSTICS_OPTIONS);
  protected readonly capture = inject(EnsureCapture);
  protected readonly identity = inject(EnsureIdentity);
  protected readonly flags = inject(ENSURE_DIAGNOSTICS_FLAGS, { optional: true });
  private readonly config = inject(ENSURE_CONFIG, { optional: true });
  private readonly api = inject(DiagnosticsApi);
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);

  readonly open = signal(false);
  readonly tab = signal<DiagnosticsTab>(this.options.defaultTab);
  readonly height = signal(readHeight());

  protected readonly hotkeyLabel = this.options.hotkey.replace(/\b\w/g, (c) => c.toUpperCase()).replace(/\+/g, ' ');
  protected readonly selectedActionId = signal<string | null>(null);
  protected readonly selectedRequestId = signal<string | null>(null);
  protected readonly details = signal<Record<string, TraceDetail>>({});
  protected readonly serverLogs = signal<ServerLog[]>([]);
  protected readonly serverInfo = signal<ServerInfo | null>(null);
  private readonly contributors = inject(ENSURE_CONTEXT_CONTRIBUTORS, { optional: true });
  /** Sections from ENSURE_CONTEXT_CONTRIBUTORS (flags, experiments, ...), shown on the Env tab. */
  protected readonly appContext = signal<[string, [string, string][]][]>([]);
  protected readonly health = signal<HealthReport | null>(null);
  protected readonly identityReport = signal<IdentityReport | null>(null);
  protected readonly identityError = signal<string | null>(null);
  protected readonly checkResults = signal<CheckResult[]>([]);
  protected readonly checkPolicies = signal((this.options.checks?.policies ?? []).join(', '));
  protected readonly checkRoles = signal((this.options.checks?.roles ?? []).join(', '));
  protected readonly personaChanged = signal(false);
  protected readonly busy = signal(false);
  protected readonly logLevel = signal<'debug' | 'info' | 'warn' | 'error'>('info');
  protected readonly logSide = signal<'all' | 'browser' | 'server'>('all');
  protected readonly logText = signal('');
  protected readonly configFilter = signal('');

  private lastLogId: number | undefined;
  private polling = false;

  protected readonly fmt = formatMs;
  protected readonly short = shortUrl;
  protected readonly max = Math.max;

  // ---- derived state ----

  protected readonly actionRows = computed(() => {
    const byId = new Map(this.capture.network().map((n) => [n.id, n] as const));
    return this.capture
      .actions()
      .slice()
      .reverse()
      .map((action) => {
        const reqs = action.requestIds.map((id) => byId.get(id)).filter((r): r is NetworkEntry => !!r);
        const end = Math.max(action.timestamp, ...reqs.map((r) => r.timestamp + (r.durationMs ?? 0)));
        return {
          action,
          requests: reqs.length,
          errors: reqs.filter((r) => this.isFailed(r)).length,
          durationMs: end - action.timestamp,
        };
      });
  });

  protected readonly selectedAction = computed<UserAction | null>(() => {
    const id = this.selectedActionId();
    const rows = this.actionRows();
    return (id ? rows.find((r) => r.action.id === id)?.action : rows.find((r) => r.requests > 0)?.action) ?? null;
  });

  protected readonly currentDetail = computed(() => {
    const a = this.selectedAction();
    return a ? (this.details()[a.traceId] ?? null) : null;
  });

  protected readonly waterfall = computed(() => {
    const action = this.selectedAction();
    if (!action) return null;
    const ids = new Set(action.requestIds);
    const reqs = this.capture.network().filter((n) => ids.has(n.id));
    return buildWaterfall(action, reqs, this.currentDetail());
  });

  protected readonly hintedSpans = computed(() => new Set((this.currentDetail()?.hints ?? []).map((h) => h.spanId ?? '')));

  protected readonly networkRows = computed(() => this.capture.network().slice().reverse());

  protected readonly selectedRequest = computed(() => this.capture.network().find((n) => n.id === this.selectedRequestId()) ?? null);

  protected readonly allLogs = computed<LogRow[]>(() => {
    const browser: LogRow[] = this.capture.console().map((c) => ({
      key: c.id,
      time: c.timestamp,
      side: 'browser',
      level: LEVEL_MAP[c.level] ?? 'info',
      category: 'console',
      message: c.message,
      traceId: c.traceId,
    }));
    const server: LogRow[] = this.serverLogs().map((l) => ({
      key: 's' + l.id,
      time: Date.parse(l.timestamp),
      side: 'server',
      level: LEVEL_MAP[l.level] ?? 'info',
      category: l.category,
      message: l.message,
      traceId: l.traceId,
      detail: l.exception,
    }));
    return [...browser, ...server].sort((a, b) => b.time - a.time);
  });

  protected readonly filteredLogs = computed(() => {
    const order = ['debug', 'info', 'warn', 'error'];
    const min = order.indexOf(this.logLevel());
    const side = this.logSide();
    const text = this.logText().trim().toLowerCase();
    return this.allLogs()
      .filter((l) => order.indexOf(l.level) >= min)
      .filter((l) => side === 'all' || l.side === side)
      .filter((l) => !text || `${l.message} ${l.category} ${l.traceId ?? ''}`.toLowerCase().includes(text))
      .slice(0, 1000);
  });

  protected readonly errorRows = computed<ErrorRow[]>(() => {
    const browser: ErrorRow[] = this.capture.errors().map((e) => ({
      key: e.id,
      time: e.timestamp,
      side: 'browser',
      source: e.source,
      message: e.message,
      stack: e.stack,
      traceId: e.traceId,
    }));
    const server: ErrorRow[] = this.serverLogs()
      .filter((l) => l.level === 'Error' || l.level === 'Critical' || !!l.exception)
      .map((l) => ({
        key: 's' + l.id,
        time: Date.parse(l.timestamp),
        side: 'server',
        source: l.category.split('.').at(-1) ?? l.category,
        message: l.exception ? l.exception.split('\n', 1)[0].trim() : l.message,
        stack: l.exception,
        traceId: l.traceId,
      }));
    return [...browser, ...server].sort((a, b) => b.time - a.time);
  });

  protected readonly errorCount = computed(() => this.errorRows().length);

  protected readonly tabs = computed(() => {
    const errors = this.errorCount();
    return [
      { id: 'trace' as const, label: 'Trace', alert: false },
      { id: 'network' as const, label: `Network (${this.capture.network().length})`, alert: false },
      { id: 'logs' as const, label: `Logs (${this.allLogs().length})`, alert: false },
      { id: 'errors' as const, label: `Errors (${errors})`, alert: errors > 0 },
      { id: 'identity' as const, label: 'Identity', alert: false },
      ...(this.flags ? [{ id: 'flags' as const, label: 'Flags', alert: false }] : []),
      { id: 'env' as const, label: 'Env', alert: false },
    ];
  });

  protected readonly envLine = computed(() => {
    const parts = [
      this.config?.environment ?? this.serverInfo()?.environment,
      this.config?.release ? 'build ' + this.config.release : null,
      'Angular ' + VERSION.full,
      this.serverInfo()?.framework,
    ];
    return parts.filter(Boolean).join(' · ');
  });

  protected readonly clientEnv = computed(() => {
    this.capture.navigation();
    const e = this.capture.environment();
    return [
      ['App', `${e.appName} ${e.release ?? ''}`],
      ['Environment', e.environment ?? '–'],
      ['Angular', VERSION.full],
      ['URL', e.url],
      ['Viewport', `${e.viewport.width} × ${e.viewport.height} @${e.viewport.devicePixelRatio}x`],
      ['Language', e.language],
      ['Time zone', e.timeZone],
      ['Session', e.sessionId],
      ['User agent', e.userAgent],
    ] as [string, string][];
  });

  protected readonly configRows = computed(() => {
    const filter = this.configFilter().toLowerCase();
    return Object.entries(this.serverInfo()?.configuration ?? {}).filter(([k]) => !filter || k.toLowerCase().includes(filter));
  });

  constructor() {
    // Poll while open; stop when closed or destroyed.
    effect((onCleanup) => {
      if (!this.open()) return;
      untracked(() => this.poll());
      const handle = setInterval(() => this.poll(), this.options.pollMs);
      onCleanup(() => clearInterval(handle));
    });

    effect(() => {
      const tab = this.tab();
      if (!this.open()) return;
      untracked(() => {
        if (tab === 'identity') this.loadIdentity();
        if (tab === 'env') this.loadEnv();
      });
    });

    effect(() => {
      const action = this.selectedAction();
      if (action && this.open()) untracked(() => this.loadTrace(action.traceId));
    });

    this.destroyRef.onDestroy(() => this.open.set(false));
  }

  toggle(): void {
    this.open.update((o) => !o);
  }

  // ---- actions ----

  protected selectAction(id: string): void {
    this.selectedActionId.set(id);
  }

  protected openTrace(traceId: string): void {
    const action = this.capture.actions().find((a) => a.traceId === traceId);
    if (action) {
      this.selectedActionId.set(action.id);
      this.tab.set('trace');
      return;
    }
    const request = this.capture.network().find((n) => n.traceId === traceId);
    if (request) {
      this.selectedRequestId.set(request.id);
      this.tab.set('network');
    }
  }

  protected switchTo(persona: PersonaView | null): void {
    this.busy.set(true);
    this.api.switchPersona(persona?.name ?? null).subscribe({
      next: () => {
        this.identity.set(
          persona
            ? { name: persona.name, roles: persona.roles, groups: persona.groups, scopes: persona.scopes, anonymous: persona.anonymous }
            : null,
        );
        this.personaChanged.set(true);
        this.busy.set(false);
        this.loadIdentity();
        this.runChecks();
      },
      error: (e: { error?: { error?: string }; message?: string }) => {
        this.busy.set(false);
        this.identityError.set(e.error?.error ?? e.message ?? 'Switch failed');
      },
    });
  }

  protected runChecks(): void {
    const split = (s: string) => s.split(',').map((x) => x.trim()).filter(Boolean);
    this.api.check(split(this.checkPolicies()), split(this.checkRoles())).subscribe({
      next: (r) => this.checkResults.set(r),
      error: () => this.checkResults.set([]),
    });
  }

  protected reload(): void {
    location.reload();
  }

  protected replay(r: NetworkEntry): void {
    this.http.get(r.url, { responseType: 'text' }).subscribe({ error: () => undefined });
  }

  protected copy(text: string): void {
    void navigator.clipboard?.writeText(text);
  }

  protected asFetch(r: NetworkEntry): string {
    const headers = Object.fromEntries(Object.entries(r.requestHeaders).filter(([k]) => k !== 'traceparent'));
    const init: Record<string, unknown> = { method: r.method, headers };
    if (r.requestBody) init['body'] = r.requestBody;
    return `// Secrets were redacted when captured; put real values back before running.\nawait fetch(${JSON.stringify(r.url)}, ${JSON.stringify(init, null, 2)});`;
  }

  protected startResize(event: PointerEvent): void {
    const startY = event.clientY;
    const startH = this.height();
    const move = (e: PointerEvent) => this.height.set(clampHeight(startH + (startY - e.clientY)));
    const up = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', up);
      saveHeight(this.height());
    };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
  }

  protected toggleSize(): void {
    this.height.set(this.height() > 400 ? 320 : clampHeight(window.innerHeight * 0.7));
    saveHeight(this.height());
  }

  // ---- loading ----

  private poll(): void {
    if (this.polling) return;
    this.polling = true;
    this.api.logs(this.lastLogId).subscribe({
      next: (logs) => {
        this.polling = false;
        if (!logs.length) return;
        this.lastLogId = logs.at(-1)!.id;
        this.serverLogs.update((all) => [...all, ...logs].slice(-MAX_SERVER_LOGS));
      },
      error: () => (this.polling = false),
    });
    const action = this.selectedAction();
    // Recent actions may still be receiving spans.
    if (action && Date.now() - action.timestamp < 30_000) this.loadTrace(action.traceId);
  }

  private loadTrace(traceId: string): void {
    this.api.trace(traceId).subscribe({
      next: (detail) => this.details.update((d) => ({ ...trim(d), [traceId]: detail })),
      error: () => undefined,
    });
  }

  private loadIdentity(): void {
    this.api.identity().subscribe({
      next: (r) => {
        this.identityReport.set(r);
        this.identityError.set(null);
        if (!this.checkPolicies() && r.policies?.length) this.checkPolicies.set(r.policies.join(', '));
      },
      error: (e: { message?: string }) => this.identityError.set(e.message ?? 'unavailable'),
    });
  }

  private loadEnv(): void {
    if (this.contributors?.length) {
      collectEnsureContext(this.contributors).then((ctx) => this.appContext.set(toContextRows(ctx)));
    }
    this.api.info().subscribe({ next: (i) => this.serverInfo.set(i), error: () => undefined });
    this.api.health().subscribe({ next: (h) => this.health.set(h), error: () => undefined });
  }

  // ---- formatting helpers for the template ----

  protected isFailed(r: NetworkEntry): boolean {
    return !r.pending && (r.error !== undefined || (r.status ?? 0) >= 400);
  }

  protected speedClass(ms: number): string {
    return ms >= 1000 ? 'mono error-ink' : ms >= 300 ? 'mono warn-ink' : 'mono ok-ink';
  }

  protected kindLabel(kind: string): string {
    return { 'browser-http': 'FE', 'http-server': 'API', 'http-client': 'OUT', db: 'SQL', internal: 'FN' }[kind] ?? kind;
  }

  protected time(value: number | string): string {
    const d = new Date(typeof value === 'string' ? Date.parse(value) : value);
    return d.toLocaleTimeString(undefined, { hour12: false }) + '.' + String(d.getMilliseconds()).padStart(3, '0');
  }

  protected level(l: string): string {
    return LEVEL_MAP[l] ?? 'info';
  }

  protected levelShort(l: string): string {
    return ({ Trace: 'TRC', Debug: 'DBG', Information: 'INF', Warning: 'WRN', Error: 'ERR', Critical: 'CRT' } as Record<string, string>)[l] ?? l;
  }

  protected entries(o: Record<string, unknown> | undefined): [string, unknown][] {
    return Object.entries(o ?? {});
  }

  protected pretty(body: string): string {
    try {
      return JSON.stringify(JSON.parse(body), null, 2);
    } catch {
      return body;
    }
  }

  protected show(v: unknown): string {
    return typeof v === 'string' ? v : JSON.stringify(v);
  }

  protected describePersona(p: PersonaView): string {
    if (p.anonymous) return 'Not signed in: tests public routes and 401 handling';
    const parts = [p.roles.join(', '), p.groups.length ? 'groups: ' + p.groups.join(', ') : '', p.scopes.length ? 'scopes: ' + p.scopes.join(' ') : ''];
    return parts.filter(Boolean).join(' · ') || p.description || 'no roles';
  }

  protected healthClass(status: string): string {
    return status === 'Healthy' ? 'ok-ink' : status === 'Degraded' ? 'warn-ink' : status === 'NotConfigured' ? 'muted' : 'error-ink';
  }

  protected uptime(seconds: number): string {
    const h = Math.floor(seconds / 3600);
    const m = Math.floor((seconds % 3600) / 60);
    return h ? `${h} h ${m} min` : `${m} min ${Math.round(seconds % 60)} s`;
  }
}

function trim(d: Record<string, TraceDetail>): Record<string, TraceDetail> {
  const keys = Object.keys(d);
  if (keys.length < 50) return d;
  const keep: Record<string, TraceDetail> = {};
  for (const k of keys.slice(-40)) keep[k] = d[k];
  return keep;
}

function clampHeight(h: number): number {
  const max = typeof window === 'undefined' ? 800 : window.innerHeight - 40;
  return Math.round(Math.min(Math.max(h, 200), max));
}

function readHeight(): number {
  try {
    const v = Number(localStorage.getItem(HEIGHT_KEY));
    return v ? clampHeight(v) : 360;
  } catch {
    return 360;
  }
}

function saveHeight(h: number): void {
  try {
    localStorage.setItem(HEIGHT_KEY, String(h));
  } catch {
    // Storage blocked; the height resets next time.
  }
}

function toContextRows(ctx: EnsureContextSections): [string, [string, string][]][] {
  const text = (v: unknown) => (typeof v === 'string' ? v : JSON.stringify(v) ?? String(v));
  return Object.entries(ctx).map(([name, section]) => [name, Object.entries(section).map(([k, v]) => [k, text(v)] as [string, string])]);
}
