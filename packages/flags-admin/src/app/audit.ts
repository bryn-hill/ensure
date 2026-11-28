import { Component, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { AdminApi } from './api';
import { diffLines, pretty } from './diff';
import { AuditEventDto } from './models';
import { AppState } from './state';

@Component({
  selector: 'ef-audit',
  imports: [FormsModule, RouterLink],
  template: `
    <div class="page">
      <div class="page-head">
        <h1>Audit log</h1>
        <span class="spacer"></span>
        <input type="search" placeholder="Flag or segment key" aria-label="Filter by resource" [ngModel]="filter()" (change)="filter.set($any($event.target).value)" style="width: 220px">
        <select aria-label="Environment" [ngModel]="envFilter()" (ngModelChange)="envFilter.set($event)">
          <option value="">All environments</option>
          @for (e of state.environments(); track e.key) { <option [value]="e.key">{{ e.name }}</option> }
        </select>
      </div>
      <div class="card" style="padding: 0">
        @for (a of events(); track a.id) {
          <div class="event">
            <button class="head" (click)="open.set(open() === a.id ? null : a.id)" [attr.aria-expanded]="open() === a.id">
              <span class="muted when">{{ when(a.at) }}</span>
              <span>{{ a.actor }}</span>
              <span class="pill">{{ a.action }}</span>
              @if (a.resourceType === 'flag') { <a class="key" [routerLink]="['/flags', a.resourceKey]" (click)="$event.stopPropagation()">{{ a.resourceKey }}</a> }
              @else { <span class="key">{{ a.resourceKey }}</span> }
              @if (a.environment) { <span class="pill cyan">{{ a.environment }}</span> }
              @if (a.comment) { <span class="muted comment">“{{ a.comment }}”</span> }
            </button>
            @if (open() === a.id) {
              <div class="diff body">
                @for (l of diffOf(a); track $index) {
                  <div [class.add]="l.kind === 'add'" [class.del]="l.kind === 'del'" [class.muted]="l.kind === 'gap' || l.kind === 'same'">{{ l.kind === 'add' ? '+ ' : l.kind === 'del' ? '- ' : '  ' }}{{ l.text }}</div>
                } @empty { <div class="muted">No details recorded.</div> }
              </div>
            }
          </div>
        } @empty {
          <div class="empty">{{ loading() ? 'Loading…' : 'Nothing recorded yet.' }}</div>
        }
      </div>
      @if (more()) { <button (click)="loadMore()" style="align-self: center">Load older</button> }
    </div>
  `,
  styles: `
    .event { border-bottom: 1px solid var(--bg-darker); }
    .head { width: 100%; height: auto; min-height: 40px; background: none; border-radius: 0; padding: 8px 14px; flex-wrap: wrap; justify-content: flex-start; text-align: left; white-space: normal; }
    .when { width: 150px; font-size: 12px; }
    .comment { font-style: italic; }
    .body { margin: 0 14px 12px; background: var(--bg); padding: 8px 0; }
  `,
})
export class AuditPage {
  /** From ?resource= */
  readonly resource = input<string | undefined>();
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  protected readonly events = signal<AuditEventDto[]>([]);
  protected readonly loading = signal(true);
  protected readonly more = signal(false);
  protected readonly open = signal<number | null>(null);
  protected readonly filter = signal('');
  protected readonly envFilter = signal('');
  private readonly pageSize = 50;

  constructor() {
    effect(() => {
      const r = this.resource();
      if (r) untracked(() => this.filter.set(r));
    });
    effect(() => {
      const p = this.state.project()?.key;
      const resource = this.filter().trim();
      const env = this.envFilter();
      if (p) untracked(() => void this.load(p, resource, env));
    });
  }

  private async load(p: string, resource: string, env: string, before?: number): Promise<void> {
    this.loading.set(true);
    try {
      const page = await this.api.audit(p, { resource: resource || undefined, env: env || undefined, before, take: this.pageSize });
      this.events.update((list) => (before ? [...list, ...page] : page));
      this.more.set(page.length === this.pageSize);
    } catch (e) {
      this.state.fail(e);
    } finally {
      this.loading.set(false);
    }
  }

  protected loadMore(): void {
    const last = this.events().at(-1);
    if (last) void this.load(this.state.project()!.key, this.filter().trim(), this.envFilter(), last.id);
  }

  protected when(iso: string): string {
    return new Date(iso).toLocaleString();
  }

  protected diffOf(a: AuditEventDto) {
    if (a.before == null && a.after == null) return [];
    return diffLines(a.before == null ? '' : pretty(a.before), a.after == null ? '' : pretty(a.after), 2);
  }
}
