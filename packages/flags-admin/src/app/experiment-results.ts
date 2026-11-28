import { Component, computed, effect, inject, input, OnDestroy, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { AdminApi } from './api';
import { ComparisonDto, ExperimentResultsDto, MetricResultDto, VariationMetricDto } from './models';
import { AppState } from './state';
import { ago, VARIATION_COLORS } from './util';

@Component({
  selector: 'ef-experiment-results',
  imports: [FormsModule, RouterLink],
  template: `
    <div class="page">
      <div><a routerLink="/experiments">← Experiments</a></div>
      @if (r(); as res) {
        @let x = res.experiment;
        <div class="page-head">
          <div>
            <h1>{{ x.name }}</h1>
            <div class="muted"><span class="key">{{ x.key }}</span> on <a class="key" [routerLink]="['/flags', x.flagKey]">{{ x.flagKey }}</a> ·
              {{ x.environment }} · {{ x.ruleId ? 'rule ' + x.ruleId : 'everyone else' }}</div>
          </div>
          <span class="spacer"></span>
          <span class="pill" [class.green]="x.status === 'Running'" [class.orange]="x.status === 'Draft'">{{ x.status }}</span>
          <span class="muted">updated {{ ago(res.computedAt) }}</span>
          @if (x.status === 'Draft') { <button class="primary" (click)="start()" [disabled]="!state.canEdit()">Start</button> }
          @if (x.status === 'Running') { <button (click)="stopping.set(!stopping())" [disabled]="!state.canEdit()">Stop…</button> }
        </div>
        @if (x.hypothesis) { <div class="card"><span class="label">Hypothesis</span><div>{{ x.hypothesis }}</div></div> }

        @if (stopping()) {
          <div class="card">
            <div class="label">Stop and ship</div>
            <div class="row">
              <span>Serve to everyone in this audience:</span>
              <select [(ngModel)]="winner" aria-label="Winner">
                @for (v of res.variations; track v.variation) { <option [ngValue]="v.variation">{{ v.name }}{{ v.variation === x.controlVariation ? ' (control)' : '' }}</option> }
              </select>
              <input [(ngModel)]="comment" placeholder="Comment for the audit log" style="flex: 1">
              <button class="primary" (click)="stop()">Stop experiment</button>
            </div>
          </div>
        }

        @if (res.sampleRatio.mismatch) {
          <div class="card alert">
            <strong class="bad">Sample ratio mismatch</strong>
            <div>Exposures don't match the configured split (p = {{ res.sampleRatio.pValue.toExponential(2) }}). Results may be biased: check for
              redirects, caching or exposure logging that differs by variation before trusting them.</div>
          </div>
        }

        <section class="card">
          <div class="label">Exposures</div>
          <div class="bar" style="height: 12px">
            @for (v of res.variations; track v.variation) { <span [style.width.%]="share(v.exposed)" [style.background]="color(v.variation)" [title]="v.name"></span> }
          </div>
          <div class="row">
            @for (v of res.variations; track v.variation) {
              <span><span [style.color]="color(v.variation)">●</span> {{ v.name }} <strong>{{ v.exposed.toLocaleString() }}</strong>&nbsp;
                <span class="muted">({{ share(v.exposed).toFixed(1) }}% vs {{ (v.expectedShare * 100).toFixed(1) }}% planned)</span></span>
            }
          </div>
        </section>

        @for (m of res.metrics; track m.key) {
          <section class="card" [class.guardrail-alert]="!!m.alert">
            <div class="row">
              <span class="key">{{ m.key }}</span>
              <span class="pill">{{ m.kind }}</span>
              @if (m.guardrail) { <span class="pill orange">guardrail</span> }
              <span class="muted">{{ m.higherIsBetter ? 'higher is better' : 'lower is better' }}</span>
            </div>
            @if (m.alert) { <div class="bad">{{ m.alert }}</div> }
            <table>
              <thead><tr><th>Variation</th><th>Users</th><th>{{ m.kind === 'conversion' ? 'Conversion' : m.kind === 'count' ? 'Per user' : 'Mean' }}</th><th>vs control</th><th style="width: 34%">95% interval of the difference</th><th>p</th></tr></thead>
              <tbody>
                @for (v of m.variations; track v.variation) {
                  <tr>
                    <td><span [style.color]="color(v.variation)">●</span> {{ name(res, v.variation) }}</td>
                    <td>{{ v.users.toLocaleString() }}</td>
                    <td>{{ fmt(m, v) }}</td>
                    @if (v.vsControl; as c) {
                      <td [class]="verdictClass(m, c)">{{ lift(c) }}</td>
                      <td>
                        <div class="ci" [attr.aria-label]="'Interval ' + c.ciLow.toFixed(4) + ' to ' + c.ciHigh.toFixed(4)">
                          <span class="zero" [style.left.%]="pos(m, 0)"></span>
                          <span class="range" [style.left.%]="pos(m, c.ciLow)" [style.width.%]="pos(m, c.ciHigh) - pos(m, c.ciLow)" [class]="'range ' + verdictClass(m, c)"></span>
                          <span class="dot" [style.left.%]="pos(m, c.absoluteDiff)"></span>
                        </div>
                      </td>
                      <td [class.ok]="c.significant">{{ c.pValue < 0.001 ? '< 0.001' : c.pValue.toFixed(3) }}</td>
                    } @else {
                      <td class="muted" colspan="3">control</td>
                    }
                  </tr>
                }
              </tbody>
            </table>
          </section>
        } @empty {
          <div class="card muted">No metrics.</div>
        }
        <p class="muted" style="font-size: 12px">Fixed-horizon frequentist tests: two-proportion z-test for conversions, Welch's t-test for counts and means.
          Decide your sample size up front and avoid stopping the moment a result turns significant.</p>
      } @else {
        <div class="empty">{{ error() ?? 'Loading…' }}</div>
      }
    </div>
  `,
  styles: `
    .alert, .guardrail-alert { border-left: 3px solid var(--red); }
    .ci { position: relative; height: 16px; background: var(--bg); border-radius: 2px; }
    .ci .zero { position: absolute; top: 0; bottom: 0; width: 1px; background: var(--comment); }
    .ci .range { position: absolute; top: 5px; height: 6px; border-radius: 3px; background: var(--comment); }
    .ci .range.ok { background: var(--green); }
    .ci .range.bad { background: var(--red); }
    .ci .dot { position: absolute; top: 3px; width: 10px; height: 10px; margin-left: -5px; border-radius: 5px; background: var(--fg); }
  `,
})
export class ExperimentResultsPage implements OnDestroy {
  readonly key = input.required<string>();
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  protected readonly ago = ago;
  protected readonly r = signal<ExperimentResultsDto | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly stopping = signal(false);
  protected winner: number | null = null;
  protected comment = '';
  private timer: ReturnType<typeof setInterval> | undefined;

  private readonly totalExposed = computed(() => (this.r()?.variations ?? []).reduce((a, v) => a + v.exposed, 0));
  /** Symmetric scale per metric so 0 sits in the middle of every interval bar. */
  private readonly scales = computed(() => {
    const out: Record<string, number> = {};
    for (const m of this.r()?.metrics ?? []) {
      const ext = Math.max(1e-9, ...m.variations.flatMap((v) => (v.vsControl ? [Math.abs(v.vsControl.ciLow), Math.abs(v.vsControl.ciHigh)] : [])));
      out[m.key] = ext * 1.15;
    }
    return out;
  });

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      const key = this.key();
      if (p) untracked(() => void this.load(p, key));
    });
    this.timer = setInterval(() => {
      const p = this.state.project()?.key;
      if (p && this.r()?.experiment.status === 'Running') void this.load(p, this.key());
    }, 30_000);
  }

  ngOnDestroy(): void {
    clearInterval(this.timer);
  }

  private async load(p: string, key: string): Promise<void> {
    try {
      const r = await this.api.results(p, key);
      this.r.set(r);
      this.winner ??= r.experiment.controlVariation;
    } catch (e) {
      this.error.set((e as Error).message);
    }
  }

  protected color(i: number): string {
    return VARIATION_COLORS[i % VARIATION_COLORS.length];
  }

  protected share(n: number): number {
    return this.totalExposed() ? (n / this.totalExposed()) * 100 : 0;
  }

  protected name(r: ExperimentResultsDto, i: number): string {
    return r.variations.find((v) => v.variation === i)?.name ?? `#${i}`;
  }

  protected fmt(m: MetricResultDto, v: VariationMetricDto): string {
    if (m.kind === 'conversion') return `${(v.value * 100).toFixed(2)}%${v.conversions != null ? ` (${v.conversions.toLocaleString()})` : ''}`;
    return v.value.toFixed(3);
  }

  protected lift(c: ComparisonDto): string {
    if (c.relativeLift == null) return `${c.absoluteDiff >= 0 ? '+' : ''}${c.absoluteDiff.toFixed(4)}`;
    return `${c.relativeLift >= 0 ? '+' : ''}${(c.relativeLift * 100).toFixed(1)}%`;
  }

  protected verdictClass(m: MetricResultDto, c: ComparisonDto): string {
    if (!c.significant) return 'muted';
    const better = m.higherIsBetter ? c.absoluteDiff > 0 : c.absoluteDiff < 0;
    return better ? 'ok' : 'bad';
  }

  protected pos(m: MetricResultDto, x: number): number {
    const s = this.scales()[m.key] ?? 1;
    return Math.max(0, Math.min(100, 50 + (x / s) * 50));
  }

  protected async start(): Promise<void> {
    try {
      await this.api.startExperiment(this.state.project()!.key, this.key());
      await this.load(this.state.project()!.key, this.key());
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected async stop(): Promise<void> {
    try {
      await this.api.stopExperiment(this.state.project()!.key, this.key(), this.winner, this.comment || null);
      this.stopping.set(false);
      await this.load(this.state.project()!.key, this.key());
      this.state.notify('Experiment stopped. The audience now gets the chosen variation.');
    } catch (e) {
      this.state.fail(e);
    }
  }
}
