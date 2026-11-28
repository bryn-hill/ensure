import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Clause } from '@ensure/flags';
import { Directory, EntraChip, EntraPicker, isObjectId } from './directory';
import { AdminApi, ApiError } from './api';
import { DirectoryEntry, SegmentDto, SegmentRuleDto } from './models';
import { ClauseEditor } from './rule-editor';
import { AppState } from './state';

type SegmentDraft = Omit<SegmentDto, 'usedByFlags' | 'version'> & { version: number | null; isNew: boolean };

@Component({
  selector: 'ef-segments',
  imports: [FormsModule, RouterLink, ClauseEditor, EntraPicker, EntraChip],
  template: `
    <datalist id="ef-attributes">
      @for (a of ['key', 'email', 'name', 'country', 'roles', 'groups', 'tenantId', 'plan', 'anonymous', 'appVersion']; track a) { <option [value]="a"></option> }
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
              <span class="muted" style="font-size: 12px">{{ summary(s) }} · used by {{ s.usedByFlags.length }}</span>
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
            <div class="card entra-card">
              <div class="row"><span class="label">Entra ID</span><span class="spacer"></span>
                <span class="muted" style="font-size: 12px">{{ dir.status()?.enabled ? 'Searching your directory' : 'Directory search is off: paste object ids' }}</span></div>
              <div class="grid2">
                <div class="stack">
                  <div class="muted">Groups: everyone in any of these</div>
                  <div class="chips">
                    @for (g of groupIds(d); track g) { <ef-entra-chip [id]="g" kind="group" [disabled]="!state.canEdit()" (remove)="removeGroup(d, g)" /> }
                    @empty { <span class="muted" style="font-size: 12px">No groups yet.</span> }
                  </div>
                  <ef-entra-picker kind="group" [disabled]="!state.canEdit()" (picked)="addGroup(d, $event)" />
                </div>
                <div class="stack">
                  <div class="muted">People</div>
                  <div class="chips">
                    @for (u of entraUsers(d); track u) { <ef-entra-chip [id]="u" kind="user" [disabled]="!state.canEdit()" (remove)="removeKey(d, u)" /> }
                    @empty { <span class="muted" style="font-size: 12px">No people yet.</span> }
                  </div>
                  <ef-entra-picker kind="user" [disabled]="!state.canEdit()" (picked)="addUser(d, $event)" />
                </div>
              </div>
              <div class="muted" style="font-size: 12px">Matched on the object ids in the user's token (<code>oid</code> and <code>groups</code>), so names can change safely.</div>
            </div>
            <div class="grid2">
              <label class="field">Always include (other keys)
                <textarea rows="4" [ngModel]="otherKeys(d).join('\\n')" (ngModelChange)="setOtherKeys(d, $event)" placeholder="one key per line"></textarea>
              </label>
              <label class="field">Always exclude (keys)
                <textarea rows="4" [ngModel]="d.excluded.join('\\n')" (ngModelChange)="d.excluded = split($event)"></textarea>
              </label>
            </div>
            <div class="label">Or match any of these rules</div>
            @for (r of d.rules; track r; let ri = $index) {
              @if (r !== groupsRule(d)) {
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
            }
            <div><button class="dashed" (click)="d.rules.push({ clauses: [newClause()] })">+ Add rule</button></div>
            @if (usedBy().length) {
              <div class="muted">Used by
                @for (k of usedBy(); track k; let last = $last) { <a [routerLink]="['/flags', k]" class="key">{{ k }}</a>{{ last ? '' : ', ' }} }
              </div>
            }
            @if (error()) { <div class="error-text">{{ error() }}</div> }
            @if (!d.isNew && otherProjects().length) {
              <div class="row">
                <span class="muted">Copy to</span>
                <select [(ngModel)]="copyTarget" aria-label="Copy to project">
                  <option value="" disabled>Choose a project</option>
                  @for (p of otherProjects(); track p.key) { <option [value]="p.key">{{ p.name }}</option> }
                </select>
                <button (click)="copy(d)" [disabled]="!state.canEdit() || !copyTarget">Copy segment</button>
                <span class="muted" style="font-size: 12px">Segments it uses come too. Existing keys there are left alone.</span>
              </div>
            }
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
    .entra-card { background: var(--bg); border-left: 2px solid var(--cyan); }
    .chips { display: flex; flex-wrap: wrap; gap: 6px; min-height: 24px; align-items: center; }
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
  protected readonly otherProjects = computed(() => this.state.projects().filter((p) => p.key !== this.state.project()?.key));
  protected readonly dir = inject(Directory);
  protected copyTarget = '';

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      if (p) untracked(() => void this.load(p));
    });
  }

  private async load(p: string): Promise<void> {
    try {
      const segments = await this.api.segments(p);
      this.segments.set(segments);
      void this.dir.resolve(segments.flatMap((s) => [...s.included, ...s.rules.flatMap((r) => r.clauses.filter((c) => c.attribute === 'groups').flatMap((c) => c.values.map(String)))]));
    } catch (e) {
      this.state.fail(e);
    }
  }

  // ---- Entra ID

  /** The rule that holds the segment's Entra groups: a single "groups is one of" condition. */
  protected groupsRule(d: SegmentDraft): SegmentRuleDto | undefined {
    return d.rules.find((r) => r.clauses.length === 1 && r.clauses[0].attribute === 'groups' && r.clauses[0].op === 'in' && !r.clauses[0].negate);
  }

  protected groupIds(d: SegmentDraft): string[] {
    return (this.groupsRule(d)?.clauses[0].values ?? []).map(String);
  }

  protected addGroup(d: SegmentDraft, g: DirectoryEntry): void {
    let rule = this.groupsRule(d);
    if (!rule) d.rules.unshift((rule = { clauses: [{ attribute: 'groups', op: 'in', values: [] }] }));
    if (!rule.clauses[0].values.includes(g.id)) rule.clauses[0].values.push(g.id);
    this.draft.set({ ...d });
  }

  protected removeGroup(d: SegmentDraft, id: string): void {
    const rule = this.groupsRule(d);
    if (!rule) return;
    rule.clauses[0].values = rule.clauses[0].values.filter((v) => v !== id);
    if (!rule.clauses[0].values.length) d.rules.splice(d.rules.indexOf(rule), 1);
    this.draft.set({ ...d });
  }

  protected entraUsers(d: SegmentDraft): string[] {
    return d.included.filter(isObjectId);
  }

  protected otherKeys(d: SegmentDraft): string[] {
    return d.included.filter((k) => !isObjectId(k));
  }

  protected setOtherKeys(d: SegmentDraft, text: string): void {
    d.included = [...this.entraUsers(d), ...this.split(text)];
  }

  protected addUser(d: SegmentDraft, u: DirectoryEntry): void {
    if (!d.included.includes(u.id)) d.included = [...d.included, u.id];
    d.excluded = d.excluded.filter((k) => k !== u.id);
    this.draft.set({ ...d });
  }

  protected removeKey(d: SegmentDraft, key: string): void {
    d.included = d.included.filter((k) => k !== key);
    this.draft.set({ ...d });
  }

  protected summary(s: SegmentDto): string {
    const groups = s.rules.filter((r) => r.clauses.length === 1 && r.clauses[0].attribute === 'groups' && r.clauses[0].op === 'in')
      .reduce((n, r) => n + r.clauses[0].values.length, 0);
    const parts = [];
    if (groups) parts.push(`${groups} group${groups === 1 ? '' : 's'}`);
    parts.push(`${s.included.length} included`);
    const rules = s.rules.length - (groups ? 1 : 0);
    if (rules) parts.push(`${rules} rule${rules === 1 ? '' : 's'}`);
    return parts.join(' · ');
  }

  protected async copy(d: SegmentDraft): Promise<void> {
    const target = this.state.projects().find((p) => p.key === this.copyTarget);
    if (!target) return;
    try {
      const r = await this.api.copySegment(this.state.project()!.key, d.key, target.key);
      const copied = r.segments.length ? `Copied ${r.segments.join(', ')} to ${target.name}.` : `Nothing copied.`;
      this.state.notify(r.skipped.length ? `${copied} Already there: ${r.skipped.map((x) => x.split(':')[1]).join(', ')}.` : copied);
      void this.state.reloadProjects();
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
