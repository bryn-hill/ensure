import { Component, inject, Injectable, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { AdminApi } from './api';
import { DirectoryEntry, DirectoryKind, DirectoryStatus } from './models';

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function isObjectId(s: string): boolean {
  return GUID.test(s.trim());
}

/** Entra ID lookups (when the server has Graph access) and a cache of names for the object ids stored in segments. */
@Injectable({ providedIn: 'root' })
export class Directory {
  private readonly api = inject(AdminApi);
  readonly status = signal<DirectoryStatus | null>(null);
  readonly names = signal<Record<string, DirectoryEntry>>({});
  private statusLoad: Promise<DirectoryStatus> | null = null;
  private readonly asked = new Set<string>();

  async load(): Promise<DirectoryStatus> {
    this.statusLoad ??= this.api.directory().catch(() => ({ enabled: false }) as DirectoryStatus).then((s) => {
      this.status.set(s);
      return s;
    });
    return this.statusLoad;
  }

  async search(kind: DirectoryKind, q: string): Promise<DirectoryEntry[]> {
    const found = await this.api.searchDirectory(kind === 'user' ? 'users' : 'groups', q);
    this.remember(found);
    return found;
  }

  /** Looks up names for ids not seen yet. Silent when the directory is off or Graph fails: ids are shown as they are. */
  async resolve(ids: string[]): Promise<void> {
    const todo = [...new Set(ids.map((i) => i.toLowerCase()))].filter((id) => isObjectId(id) && !this.asked.has(id));
    if (!todo.length || !(await this.load()).enabled) return;
    todo.forEach((id) => this.asked.add(id));
    try {
      this.remember(await this.api.resolveDirectory(todo));
    } catch {
      /* keep ids */
    }
  }

  name(id: string): string | null {
    return this.names()[id.toLowerCase()]?.displayName ?? null;
  }

  remember(entries: DirectoryEntry[]): void {
    if (!entries.length) return;
    this.names.update((n) => ({ ...n, ...Object.fromEntries(entries.map((e) => [e.id.toLowerCase(), e])) }));
  }
}

/** Search box for Entra users or groups. Without Graph access it takes a pasted object id. */
@Component({
  selector: 'ef-entra-picker',
  imports: [FormsModule],
  template: `
    <div class="picker">
      <input [ngModel]="q()" (ngModelChange)="type($event)" (keydown.enter)="enter($event)" [disabled]="disabled()"
        [placeholder]="dir.status()?.enabled ? (kind() === 'user' ? 'Search people by name or email' : 'Search groups by name') : 'Paste an Entra object id'"
        [attr.aria-label]="kind() === 'user' ? 'Add a person' : 'Add a group'">
      @if (results().length) {
        <div class="menu" role="listbox">
          @for (r of results(); track r.id) {
            <button type="button" role="option" (click)="pick(r)">
              <span>{{ r.displayName }}</span>
              @if (r.detail) { <span class="muted">{{ r.detail }}</span> }
            </button>
          }
        </div>
      } @else if (hint()) {
        <div class="hint muted">{{ hint() }}</div>
      }
    </div>
  `,
  styles: `
    .picker { position: relative; }
    .picker input { width: 100%; }
    .menu { position: absolute; z-index: 5; left: 0; right: 0; top: calc(100% + 2px); background: var(--bg-darker); border: 1px solid var(--selection); border-radius: 4px; max-height: 260px; overflow: auto; }
    .menu button { display: flex; flex-direction: column; align-items: flex-start; gap: 0; width: 100%; height: auto; padding: 6px 10px; background: none; border-radius: 0; text-align: left; }
    .menu button:hover { background: var(--selection); }
    .menu .muted { font-size: 12px; }
    .hint { font-size: 12px; margin-top: 4px; }
  `,
})
export class EntraPicker {
  protected readonly dir = inject(Directory);
  readonly kind = input<DirectoryKind>('user');
  readonly disabled = input(false);
  readonly picked = output<DirectoryEntry>();
  protected readonly q = signal('');
  protected readonly results = signal<DirectoryEntry[]>([]);
  protected readonly hint = signal<string | null>(null);
  private timer: ReturnType<typeof setTimeout> | undefined;
  private seq = 0;

  constructor() {
    void this.dir.load();
  }

  protected type(text: string): void {
    this.q.set(text);
    clearTimeout(this.timer);
    this.results.set([]);
    this.hint.set(null);
    if (!this.dir.status()?.enabled || text.trim().length < 2 || isObjectId(text)) return;
    const seq = ++this.seq;
    this.timer = setTimeout(async () => {
      try {
        const found = await this.dir.search(this.kind(), text.trim());
        if (seq !== this.seq) return;
        this.results.set(found);
        if (!found.length) this.hint.set('No matches in Entra ID.');
      } catch (e) {
        if (seq === this.seq) this.hint.set(e instanceof Error ? e.message : String(e));
      }
    }, 250);
  }

  protected enter(e: Event): void {
    e.preventDefault();
    const text = this.q().trim();
    if (isObjectId(text)) this.pick({ id: text.toLowerCase(), kind: this.kind(), displayName: this.dir.name(text) ?? text });
    else if (this.results().length) this.pick(this.results()[0]);
    else if (!this.dir.status()?.enabled) this.hint.set('That is not an object id. Copy it from the Entra admin center (Overview → Object ID).');
  }

  protected pick(entry: DirectoryEntry): void {
    this.dir.remember([entry]);
    this.picked.emit({ ...entry, id: entry.id.toLowerCase() });
    this.q.set('');
    this.results.set([]);
    this.hint.set(null);
  }
}

/** An Entra user or group shown by name, with its id on hover. */
@Component({
  selector: 'ef-entra-chip',
  template: `
    <span class="chip entra" [title]="id()">
      <span aria-hidden="true">{{ kind() === 'group' ? '👥' : '👤' }}</span>
      {{ dir.name(id()) ?? id() }}
      @if (!disabled()) { <button class="ghost" (click)="remove.emit()" [attr.aria-label]="'Remove ' + (dir.name(id()) ?? id())">✕</button> }
    </span>
  `,
  styles: `
    .entra { display: inline-flex; align-items: center; gap: 6px; }
    .entra button { height: 18px; padding: 0 4px; }
  `,
})
export class EntraChip {
  protected readonly dir = inject(Directory);
  readonly id = input.required<string>();
  readonly kind = input<DirectoryKind>('user');
  readonly disabled = input(false);
  readonly remove = output<void>();
}
