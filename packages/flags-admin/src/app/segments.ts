import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Clause } from '@ensure/flags';
import { AdminApi, ApiError } from './api';
import { SegmentDto } from './models';
import { ClauseEditor } from './rule-editor';
import { AppState } from './state';

type SegmentDraft = Omit<SegmentDto, 'usedByFlags' | 'version'> & { version: number | null; isNew: boolean };

@Component({
  selector: 'ef-segments',
  imports: [FormsModule, RouterLink, ClauseEditor],
  template: `
    <datalist id="ef-attributes">
      @for (a of ['key', 'email', 'name', 'country', 'roles', 'plan', 'anonymous', 'appVersion']; track a) { <option [value]="a"></option> }
    </datalist>
    <div class="page">
      <div class="page-head">
        <h1>Segments</h1>
        <span class="muted">Reusable groups of users, shared by every environment.</span>
        <span class="spacer"></span>
        <button class="primary" (click)="startNew()" [disabled]="!state.canEdit()">+ New segment</button>
      </div>
      <div class="layout">
        <div class="card list" style="padding: 0">
          @for (s of segments(); track s.key) {
            <button class="item" [class.active]="draft()?.key === s.key && !draft()?.isNew" (click)="edit(s)">
              <span>{{ s.name }}</span>
              <span class="key" style="font-size: 12px">{{ s.key }}</span>
              <span class="muted" style="font-size: 12px">{{ s.included.length }} included · {{ s.rules.length }} rule{{ s.rules.length === 1 ? '' : 's' }} · used by {{ s.usedByFlags.length }}</span>
            </button>
          } @empty {
            <div class="empty">No segments yet.</div>
          }
        </div>
        @if (draft(); as d) {
          <div class="card editor">
            <div class="grid2">
              <label class="field">Name <input [(ngModel)]="d.name" (ngModelChange)="suggestKey(d)"></label>
              <label class="field">Key <input class="mono" [(ngModel)]="d.key" [disabled]="!d.isNew"></label>
            </div>
            <label class="field">Description <input [(ngModel)]="d.description"></label>
            <label class="field" style="max-width: 200px">Context kind <input [(ngModel)]="d.contextKind" placeholder="user"></label>
            <div class="grid2">
              <label class="field">Always include (keys)
                <textarea rows="4" [ngModel]="d.included.join('\\n')" (ngModelChange)="d.included = split($event)" placeholder="one key per line"></textarea>
              </label>
              <label class="field">Always exclude (keys)
                <textarea rows="4" [ngModel]="d.excluded.join('\\n')" (ngModelChange)="d.excluded = split($event)"></textarea>
              </label>
            </div>
            <div class="label">Or match any of these rules</div>
            @for (r of d.rules; track r; let ri = $index) {
              <div class="card rule">
                @for (c of r.clauses; track c; let ci = $index) {
                  <ef-clause [clause]="c" [first]="ci === 0" [segments]="otherSegments()" (changed)="0" (remove)="r.clauses.splice(ci, 1)" />
                }
                <div class="row">
                  <button class="ghost" (click)="r.clauses.push(newClause())">+ and…</button><span class="spacer"></span>
                  <button class="ghost" (click)="d.rules.splice(ri, 1)">Remove rule</button>
                </div>
              </div>
            }
            <div><button class="dashed" (click)="d.rules.push({ clauses: [newClause()] })">+ Add rule</button></div>
            @if (usedBy().length) {
              <div class="muted">Used by
                @for (k of usedBy(); track k; let last = $last) { <a [routerLink]="['/flags', k]" class="key">{{ k }}</a>{{ last ? '' : ', ' }} }
              </div>
            }
            @if (error()) { <div class="error-text">{{ error() }}</div> }
            <div class="row">
              @if (!d.isNew) { <button class="danger" (click)="remove(d)" [disabled]="!state.canEdit() || usedBy().length > 0" [title]="usedBy().length ? 'Remove it from flags first' : ''">Delete</button> }
              <span class="spacer"></span>
              <input [(ngModel)]="comment" placeholder="Comment for the audit log" style="width: 260px">
              <button class="primary" (click)="save(d)" [disabled]="!state.canEdit()">Save segment</button>
            </div>
          </div>
        } @else {
          <div class="card empty">Pick a segment to edit it.</div>
        }
      </div>
    </div>
  `,
  styles: `
    .layout { display: grid; grid-template-columns: minmax(220px, 320px) 1fr; gap: 16px; align-items: start; }
    .list { overflow: hidden; gap: 0; }
    .item { display: flex; flex-direction: column; align-items: flex-start; height: auto; padding: 10px 14px; background: none; border-radius: 0; border-left: 2px solid transparent; gap: 2px; width: 100%; text-align: left; }
    .item.active { background: var(--selection); border-left-color: var(--pink); }
    .rule { background: var(--bg); }
    @media (max-width: 800px) { .layout { grid-template-columns: 1fr; } }
  `,
})
export class SegmentsPage {
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  protected readonly segments = signal<SegmentDto[]>([]);
  protected readonly draft = signal<SegmentDraft | null>(null);
  protected readonly error = signal<string | null>(null);
  protected comment = '';
  private keyTouched = false;

  protected readonly usedBy = computed(() => this.segments().find((s) => s.key === this.draft()?.key)?.usedByFlags ?? []);
  protected readonly otherSegments = computed(() => this.segments().filter((s) => s.key !== this.draft()?.key));

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      if (p) untracked(() => void this.load(p));
    });
  }

  private async load(p: string): Promise<void> {
    try {
      this.segments.set(await this.api.segments(p));
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected newClause(): Clause {
    return { attribute: 'email', op: 'endsWith', values: [] };
  }

  protected split(text: string): string[] {
    return [...new Set(text.split(/[\n,]+/).map((s) => s.trim()).filter(Boolean))];
  }

  protected startNew(): void {
    this.keyTouched = false;
    this.error.set(null);
    this.draft.set({ key: '', name: '', description: '', contextKind: 'user', included: [], excluded: [], rules: [], version: null, isNew: true });
  }

  protected edit(s: SegmentDto): void {
    this.error.set(null);
    this.draft.set({ ...structuredClone(s), isNew: false });
  }

  protected suggestKey(d: SegmentDraft): void {
    if (d.isNew && !this.keyTouched) d.key = d.name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  }

  protected async save(d: SegmentDraft): Promise<void> {
    this.error.set(null);
    try {
      const saved = await this.api.saveSegment(this.state.project()!.key, {
        key: d.key, name: d.name, description: d.description || null, contextKind: d.contextKind || 'user', included: d.included,
        excluded: d.excluded, rules: d.rules, expectedVersion: d.isNew ? null : d.version, comment: this.comment || null,
      });
      await this.load(this.state.project()!.key);
      this.edit(this.segments().find((s) => s.key === saved.key) ?? saved);
      this.comment = '';
      this.state.notify(`Saved segment ${saved.name}.`);
    } catch (e) {
      this.error.set(e instanceof ApiError && e.status === 409 ? 'Someone else changed this segment. Reload it and try again.' : (e as Error).message);
    }
  }

  protected async remove(d: SegmentDraft): Promise<void> {
    if (!confirm(`Delete segment ${d.name}?`)) return;
    try {
      await this.api.deleteSegment(this.state.project()!.key, d.key);
      this.draft.set(null);
      await this.load(this.state.project()!.key);
    } catch (e) {
      this.state.fail(e);
    }
  }
}
