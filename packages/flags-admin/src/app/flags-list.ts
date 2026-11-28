import { Component, computed, effect, ElementRef, inject, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { AdminApi } from './api';
import { FlagSummary, FlagType, VariationDto } from './models';
import { AppState } from './state';
import { ago, EnvTabs } from './util';

@Component({
  selector: 'ef-flags-list',
  imports: [FormsModule, RouterLink, EnvTabs],
  template: `
    <div class="page">
      <div class="page-head">
        <h1>Flags</h1>
        <ef-env-tabs />
        <span class="spacer"></span>
        <input type="search" placeholder="Search key, name or tag" aria-label="Search flags" [ngModel]="q()" (ngModelChange)="q.set($event)" style="width: 240px">
        <label class="check muted"><input type="checkbox" [ngModel]="archived()" (ngModelChange)="archived.set($event)"> Archived</label>
        <button class="primary" (click)="openCreate()" [disabled]="!state.canEdit()">+ New flag</button>
      </div>
      @if (tags().length) {
        <div class="row">
          <span class="muted">Tags</span>
          @for (t of tags(); track t) {
            <button class="pill" [class.pink]="tag() === t" (click)="tag.set(tag() === t ? null : t)">{{ t }}</button>
          }
        </div>
      }
      <div class="card" style="padding: 0">
        @if (loading()) {
          <div class="empty">Loading flags…</div>
        } @else if (visible().length === 0) {
          <div class="empty">{{ flags().length ? 'No flags match.' : 'No flags yet. Create one to get started.' }}</div>
        } @else {
          <table>
            <thead><tr><th style="width: 52px">{{ state.env()?.name }}</th><th>Flag</th><th>Serving</th><th>Tags</th><th>Last evaluated</th><th>Updated</th></tr></thead>
            <tbody>
              @for (f of visible(); track f.key) {
                @let e = f.environments[envKey()];
                <tr class="clickable" (click)="open(f)">
                  <td (click)="$event.stopPropagation()">
                    <button class="switch" role="switch" [attr.aria-checked]="!!e?.enabled" [attr.aria-label]="'Toggle ' + f.key"
                      [disabled]="!state.canEdit() || f.archived || busy() === f.key" (click)="toggle(f, !e?.enabled)"></button>
                  </td>
                  <td>
                    <div class="row" style="gap: 6px">
                      <a class="key" [routerLink]="['/flags', f.key]" (click)="$event.stopPropagation()">{{ f.key }}</a>
                      @if (f.runningExperiment) { <span class="pill cyan" title="Experiment running">A/B {{ f.runningExperiment }}</span> }
                      @if (f.temporary) { <span class="pill" title="Temporary flags should be removed once rolled out">temp</span> }
                    </div>
                    <div class="muted">{{ f.name }}</div>
                  </td>
                  <td>{{ e?.summary ?? '—' }}</td>
                  <td><div class="row" style="gap: 4px">@for (t of f.tags; track t) { <span class="pill">{{ t }}</span> }</div></td>
                  <td class="muted" [class.warn]="f.temporary && e?.enabled && isStale(e?.lastEvaluatedAt)">{{ ago(e?.lastEvaluatedAt) }}</td>
                  <td class="muted">{{ ago(e?.updatedAt ?? f.createdAt) }}</td>
                </tr>
              }
            </tbody>
          </table>
        }
      </div>
    </div>

    <dialog #create (close)="createError.set(null)">
      <form (submit)="submitCreate($event)">
        <h2>New flag</h2>
        <label class="field">Name <input name="name" [(ngModel)]="draft.name" (ngModelChange)="suggestKey()" required></label>
        <label class="field">Key <input name="key" class="mono" [(ngModel)]="draft.key" (input)="keyTouched = true" required placeholder="checkout.new-flow"></label>
        <label class="field">Description <input name="desc" [(ngModel)]="draft.description"></label>
        <label class="field">Type
          <select name="type" [(ngModel)]="draft.type">
            <option value="boolean">Boolean (on / off)</option><option value="string">String</option>
            <option value="number">Number</option><option value="json">JSON</option>
          </select>
        </label>
        @if (draft.type !== 'boolean') {
          <label class="field">Variations, one per line {{ draft.type === 'json' ? '(JSON)' : '' }}
            <textarea name="vars" rows="4" [(ngModel)]="draft.variations" [placeholder]="draft.type === 'number' ? '10\n50' : draft.type === 'json' ? '{&quot;limit&quot;: 10}' : 'control\ntreatment'"></textarea>
          </label>
        }
        <label class="field">Tags (comma separated) <input name="tags" [(ngModel)]="draft.tags"></label>
        <div class="row">
          <label class="check"><input type="checkbox" name="temp" [(ngModel)]="draft.temporary"> Temporary (release flag)</label>
          <label class="check"><input type="checkbox" name="client" [(ngModel)]="draft.client"> Available to browser SDKs</label>
        </div>
        @if (createError()) { <div class="error-text">{{ createError() }}</div> }
        <div class="row"><span class="spacer"></span>
          <button type="button" (click)="dialog().nativeElement.close()">Cancel</button>
          <button class="primary" type="submit">Create flag</button>
        </div>
      </form>
    </dialog>
  `,
})
export class FlagsList {
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  private readonly router = inject(Router);
  protected readonly ago = ago;

  protected readonly flags = signal<FlagSummary[]>([]);
  protected readonly loading = signal(true);
  protected readonly busy = signal<string | null>(null);
  protected readonly q = signal('');
  protected readonly tag = signal<string | null>(null);
  protected readonly archived = signal(false);
  protected readonly createError = signal<string | null>(null);
  protected readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('create');

  protected readonly envKey = computed(() => this.state.env()?.key ?? '');
  protected readonly tags = computed(() => [...new Set(this.flags().flatMap((f) => f.tags))].sort());
  protected readonly visible = computed(() => {
    const q = this.q().trim().toLowerCase();
    const tag = this.tag();
    return this.flags().filter(
      (f) => (!tag || f.tags.includes(tag)) &&
        (!q || f.key.toLowerCase().includes(q) || f.name.toLowerCase().includes(q) || f.tags.some((t) => t.toLowerCase().includes(q))),
    );
  });

  protected draft = this.emptyDraft();
  protected keyTouched = false;

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      const archived = this.archived();
      if (p) void this.load(p, archived);
    });
  }

  private async load(p: string, archived: boolean): Promise<void> {
    this.loading.set(true);
    try {
      this.flags.set(await this.api.flags(p, archived));
    } catch (e) {
      this.state.fail(e);
    } finally {
      this.loading.set(false);
    }
  }

  protected isStale(iso: string | null | undefined): boolean {
    return !iso || Date.now() - new Date(iso).getTime() > 14 * 86400_000;
  }

  protected open(f: FlagSummary): void {
    void this.router.navigate(['/flags', f.key]);
  }

  protected async toggle(f: FlagSummary, enabled: boolean): Promise<void> {
    const env = this.state.env()!;
    let comment: string | null = null;
    if (env.requiresComment) {
      comment = prompt(`Turning ${f.key} ${enabled ? 'on' : 'off'} in ${env.name}. Comment for the audit log:`);
      if (!comment?.trim()) return;
    }
    this.busy.set(f.key);
    try {
      const detail = await this.api.toggle(this.state.project()!.key, f.key, env.key, enabled, comment);
      this.flags.update((list) => list.map((x) => (x.key === f.key ? detail.flag : x)));
      this.state.notify(`${f.key} is ${enabled ? 'on' : 'off'} in ${env.name}.`);
    } catch (e) {
      this.state.fail(e);
    } finally {
      this.busy.set(null);
    }
  }

  protected openCreate(): void {
    this.draft = this.emptyDraft();
    this.keyTouched = false;
    this.dialog().nativeElement.showModal();
  }

  protected suggestKey(): void {
    if (!this.keyTouched) this.draft.key = this.draft.name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  }

  protected async submitCreate(e: Event): Promise<void> {
    e.preventDefault();
    const d = this.draft;
    let variations: VariationDto[] | null = null;
    try {
      if (d.type !== 'boolean') {
        variations = d.variations.split('\n').map((l) => l.trim()).filter(Boolean).map((l) => ({
          value: d.type === 'number' ? Number(l) : d.type === 'json' ? JSON.parse(l) : l,
        }));
      }
    } catch {
      this.createError.set('Each JSON variation must be valid JSON on one line.');
      return;
    }
    try {
      const created = await this.api.createFlag(this.state.project()!.key, {
        key: d.key.trim(), name: d.name.trim(), description: d.description || null, type: d.type, variations,
        tags: d.tags.split(',').map((t) => t.trim()).filter(Boolean), temporary: d.temporary, clientSideAvailable: d.client,
      });
      this.dialog().nativeElement.close();
      void this.router.navigate(['/flags', created.flag.key]);
    } catch (err) {
      this.createError.set(err instanceof Error ? err.message : String(err));
    }
  }

  private emptyDraft() {
    return { name: '', key: '', description: '', type: 'boolean' as FlagType, variations: '', tags: '', temporary: true, client: true };
  }
}
