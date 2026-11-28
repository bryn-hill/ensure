import { Component, computed, effect, ElementRef, inject, signal, untracked, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Rule } from '@ensure/flags';
import { AdminApi } from './api';
import { ExperimentDto, FlagDetail, FlagSummary, MetricDefinition } from './models';
import { AppState } from './state';
import { ago, show, VARIATION_COLORS } from './util';

@Component({
  selector: 'ef-experiments',
  imports: [FormsModule, RouterLink],
  template: `
    <div class="page">
      <div class="page-head">
        <h1>Experiments</h1>
        <span class="muted">A/B tests run on a flag's rollout. Assignment is sticky; results come from SDK exposures and tracked metrics.</span>
        <span class="spacer"></span>
        <button class="primary" (click)="openCreate()" [disabled]="!state.canEdit()">+ New experiment</button>
      </div>
      <div class="card" style="padding: 0">
        <table>
          <thead><tr><th>Experiment</th><th>Flag</th><th>Environment</th><th>Split</th><th>Status</th><th></th></tr></thead>
          <tbody>
            @for (x of experiments(); track x.key) {
              <tr class="clickable" (click)="router.navigate(['/experiments', x.key])">
                <td><div>{{ x.name }}</div><div class="key" style="font-size: 12px">{{ x.key }}</div></td>
                <td><a class="key" [routerLink]="['/flags', x.flagKey]" (click)="$event.stopPropagation()">{{ x.flagKey }}</a>
                  <div class="muted" style="font-size: 12px">{{ x.ruleId ? 'rule ' + x.ruleId : 'everyone else' }}</div></td>
                <td>{{ envName(x.environment) }}</td>
                <td style="width: 160px">
                  <div class="bar">@for (w of x.weights; track w.variation) { <span [style.width.%]="w.weight / 1000" [style.background]="colors[w.variation % colors.length]"></span> }</div>
                </td>
                <td>
                  <span class="pill" [class.green]="x.status === 'Running'" [class.orange]="x.status === 'Draft'">{{ x.status }}</span>
                  <div class="muted" style="font-size: 12px">{{ x.status === 'Running' ? 'since ' + ago(x.startedAt) : x.status === 'Stopped' ? 'stopped ' + ago(x.stoppedAt) : 'created ' + ago(x.createdAt) }}</div>
                </td>
                <td (click)="$event.stopPropagation()" style="text-align: right">
                  @if (x.status === 'Draft') { <button class="primary" (click)="start(x)" [disabled]="!state.canEdit()">Start</button> }
                  <a [routerLink]="['/experiments', x.key]">Results →</a>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="empty">No experiments yet. Pick a flag with two or more variations to test.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </div>

    <dialog #dlg>
      <form (submit)="create($event)">
        <h2>New experiment</h2>
        <label class="field">Name <input name="name" [(ngModel)]="d.name" (ngModelChange)="suggestKey()" required></label>
        <label class="field">Key <input name="key" class="mono" [(ngModel)]="d.key" (input)="keyTouched = true" required></label>
        <label class="field">Hypothesis <textarea name="hyp" rows="2" [(ngModel)]="d.hypothesis" placeholder="The one-page checkout lifts completion by 3%"></textarea></label>
        <div class="grid2">
          <label class="field">Flag
            <select name="flag" [ngModel]="d.flagKey" (ngModelChange)="pickFlag($event)" required>
              <option value="" disabled>Choose…</option>
              @for (f of candidates(); track f.key) { <option [value]="f.key">{{ f.key }}</option> }
            </select>
          </label>
          <label class="field">Environment
            <select name="env" [ngModel]="d.environment" (ngModelChange)="d.environment = $event; loadRules()">
              @for (e of state.environments(); track e.key) { <option [value]="e.key">{{ e.name }}</option> }
            </select>
          </label>
        </div>
        @if (flag(); as f) {
          <label class="field">Who is in it
            <select name="rule" [(ngModel)]="d.ruleId">
              <option [ngValue]="null">Everyone else (fallthrough)</option>
              @for (r of rules(); track r.id; let i = $index) { <option [ngValue]="r.id">Rule {{ i + 1 }}{{ r.description ? ' · ' + r.description : '' }}</option> }
            </select>
          </label>
          <div class="label">Split</div>
          @for (v of f.variations; track $index) {
            <div class="row">
              <span [style.color]="colors[$index % colors.length]">●</span>
              <span style="min-width: 120px">{{ v.name || show(v.value) }}</span>
              <input type="number" [name]="'w' + $index" min="0" max="100" step="0.1" [(ngModel)]="d.percents[$index]" style="width: 80px">%
              <label class="check"><input type="radio" name="control" [value]="$index" [(ngModel)]="d.control"> control</label>
            </div>
          }
          @if (percentTotal() !== 100) { <div class="error-text">The split adds up to {{ percentTotal() }}%.</div> }
        }
        <div class="label">Metrics</div>
        @for (m of d.metrics; track $index) {
          <div class="row">
            <input [name]="'mk' + $index" class="mono" [(ngModel)]="m.key" placeholder="checkout.completed" style="flex: 1">
            <select [name]="'mt' + $index" [(ngModel)]="m.kind"><option value="conversion">conversion</option><option value="count">count per user</option><option value="mean">mean value</option></select>
            <label class="check"><input type="checkbox" [name]="'mg' + $index" [(ngModel)]="m.guardrail"> guardrail</label>
            <label class="check"><input type="checkbox" [name]="'mh' + $index" [(ngModel)]="m.higherIsBetter"> higher is better</label>
            <button type="button" class="ghost" (click)="d.metrics.splice($index, 1)" aria-label="Remove metric">✕</button>
          </div>
        }
        <div><button type="button" class="dashed" (click)="d.metrics.push({ key: '', kind: 'conversion', guardrail: false, higherIsBetter: true })">+ Metric</button></div>
        <p class="muted" style="margin: 0">Track metrics from the app with <code>flags.track('checkout.completed', value)</code>.</p>
        @if (error()) { <div class="error-text">{{ error() }}</div> }
        <div class="row"><span class="spacer"></span>
          <button type="button" (click)="dlg.close()">Cancel</button>
          <button class="primary" type="submit">Create draft</button>
        </div>
      </form>
    </dialog>
  `,
})
export class ExperimentsPage {
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  protected readonly router = inject(Router);
  protected readonly colors = VARIATION_COLORS;
  protected readonly show = show;
  protected readonly ago = ago;

  protected readonly experiments = signal<ExperimentDto[]>([]);
  protected readonly flags = signal<FlagSummary[]>([]);
  protected readonly detail = signal<FlagDetail | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly dlg = viewChild.required<ElementRef<HTMLDialogElement>>('dlg');
  protected readonly candidates = computed(() => this.flags().filter((f) => !f.archived && f.variations.length >= 2));
  protected readonly flag = computed(() => this.detail()?.flag ?? null);
  protected readonly rules = signal<Rule[]>([]);
  protected d = this.empty();
  protected keyTouched = false;

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      if (p) untracked(() => void this.load(p));
    });
  }

  private async load(p: string): Promise<void> {
    try {
      const [experiments, flags] = await Promise.all([this.api.experiments(p), this.api.flags(p)]);
      this.experiments.set(experiments);
      this.flags.set(flags);
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected envName(key: string): string {
    return this.state.environments().find((e) => e.key === key)?.name ?? key;
  }

  protected percentTotal(): number {
    return Math.round(this.d.percents.reduce((a, b) => a + (Number(b) || 0), 0) * 1000) / 1000;
  }

  protected openCreate(): void {
    this.d = this.empty();
    this.detail.set(null);
    this.keyTouched = false;
    this.error.set(null);
    this.dlg().nativeElement.showModal();
  }

  protected suggestKey(): void {
    if (!this.keyTouched) this.d.key = this.d.name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  }

  protected async pickFlag(key: string): Promise<void> {
    this.d.flagKey = key;
    this.detail.set(await this.api.flag(this.state.project()!.key, key));
    const n = this.flag()!.variations.length;
    const each = Math.floor(1000 / n) / 10;
    this.d.percents = Array.from({ length: n }, (_, i) => (i === 0 ? Math.round((100 - each * (n - 1)) * 10) / 10 : each));
    this.d.control = 0;
    this.loadRules();
  }

  protected loadRules(): void {
    this.rules.set(this.detail()?.configs[this.d.environment]?.rules ?? []);
    if (this.d.ruleId && !this.rules().some((r) => r.id === this.d.ruleId)) this.d.ruleId = null;
  }

  protected async create(e: Event): Promise<void> {
    e.preventDefault();
    this.error.set(null);
    if (this.percentTotal() !== 100) {
      this.error.set('The split must add up to 100%.');
      return;
    }
    try {
      const x = await this.api.createExperiment(this.state.project()!.key, {
        key: this.d.key, name: this.d.name, hypothesis: this.d.hypothesis || null, environment: this.d.environment,
        flagKey: this.d.flagKey, ruleId: this.d.ruleId, controlVariation: Number(this.d.control), bucketBy: 'key',
        weights: this.d.percents.map((p, i) => ({ variation: i, weight: Math.round(Number(p) * 1000) })),
        metrics: this.d.metrics.filter((m) => m.key.trim()),
      });
      this.dlg().nativeElement.close();
      await this.load(this.state.project()!.key);
      this.state.notify(`Draft ${x.name} created. Start it when you're ready; the flag's rollout is set when it starts.`);
    } catch (err) {
      this.error.set((err as Error).message);
    }
  }

  protected async start(x: ExperimentDto): Promise<void> {
    if (!confirm(`Start ${x.name}? The ${x.ruleId ? 'rule' : 'fallthrough'} of ${x.flagKey} in ${this.envName(x.environment)} switches to the experiment split and is locked until it stops.`)) return;
    try {
      await this.api.startExperiment(this.state.project()!.key, x.key);
      await this.load(this.state.project()!.key);
      this.state.notify(`${x.name} is running.`);
    } catch (e) {
      this.state.fail(e);
    }
  }

  private empty() {
    const env = this.state.environments().find((e) => e.requiresComment) ?? this.state.env();
    return {
      name: '', key: '', hypothesis: '', flagKey: '', environment: env?.key ?? '', ruleId: null as string | null,
      percents: [] as number[], control: 0,
      metrics: [{ key: '', kind: 'conversion', guardrail: false, higherIsBetter: true }] as MetricDefinition[],
    };
  }
}
