import {
  ChangeDetectionStrategy, Component, ViewEncapsulation, computed, effect, inject, signal, untracked,
} from '@angular/core';
import { DomSanitizer, SafeHtml } from '@angular/platform-browser';
import { FormsModule } from '@angular/forms';
import { AnnotatorComponent } from './annotate/annotator.component';
import { COLORS, Shape, Tool } from './annotate/shapes';
import { BugReporter } from './bug-reporter.service';
import { ICONS } from './icons';
import { BUG_REPORTER_OPTIONS, DEFAULT_KINDS, TEXT_MODE_LABELS, TextMode } from './options';
import { Screenshot } from './screenshot';

type Phase = 'edit' | 'sending' | 'sent' | 'error';

@Component({
  selector: 'ensure-bug-reporter',
  imports: [FormsModule, AnnotatorComponent],
  encapsulation: ViewEncapsulation.ShadowDom,
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(document:keydown)': 'onKey($event)', '[style.--accent]': 'accent' },
  templateUrl: './shell.component.html',
  styleUrl: './shell.component.css',
})
export class BugReporterShell {
  protected readonly reporter = inject(BugReporter);
  private readonly options = inject(BUG_REPORTER_OPTIONS, { optional: true }) ?? {};
  private readonly sanitizer = inject(DomSanitizer);

  protected readonly accent = this.options.accent ?? '#4f46e5';
  protected readonly showLauncher = this.options.launcher !== false;
  protected readonly position = this.options.position ?? 'bottom-right';
  protected readonly kinds = this.options.kinds ?? DEFAULT_KINDS;
  protected readonly modes: TextMode[] = this.options.allowedTextModes ?? ['scramble-all', 'scramble-marked', 'visible'];
  protected readonly modeLabels = TEXT_MODE_LABELS;
  protected readonly colors = COLORS;
  protected readonly tools: { id: Tool; label: string }[] = [
    { id: 'squiggle', label: 'Squiggle (S)' }, { id: 'pen', label: 'Pen (P)' }, { id: 'highlight', label: 'Highlighter (H)' },
    { id: 'arrow', label: 'Arrow (A)' }, { id: 'rect', label: 'Box (R)' }, { id: 'blur', label: 'Blur area (B)' },
    { id: 'pin', label: 'Numbered pin (N)' },
  ];

  protected readonly allowScreenshot = this.options.allowScreenshot !== false;
  /** Whether a screenshot goes with the report. The reporter can switch it off in the dialog. */
  protected readonly includeScreenshot = signal(this.allowScreenshot && this.options.screenshot !== false);
  protected readonly screenshot = signal<Screenshot | null>(null);
  protected readonly shapes = signal<Shape[]>([]);
  private readonly redoStack = signal<Shape[][]>([]);
  private readonly history = signal<Shape[][]>([]);
  protected readonly tool = signal<Tool>('squiggle');
  protected readonly color = signal(COLORS[0]);
  protected readonly mode = signal<TextMode>(this.options.textMode ?? 'scramble-all');
  protected readonly phase = signal<Phase>('edit');
  protected readonly error = signal<string | null>(null);
  protected readonly sentId = signal<string | null>(null);
  protected readonly counts = signal({ console: 0, network: 0, errors: 0, failed: 0 });

  protected title = '';
  protected description = '';
  protected kind = this.kinds[0]?.value ?? 'bug';
  protected readonly files = signal<File[]>([]);
  protected readonly pins = computed(() => this.shapes().filter(s => s.type === 'pin') as Extract<Shape, { type: 'pin' }>[]);

  constructor() {
    // Each time the dialog opens: reset the draft and take a fresh screenshot.
    effect(() => {
      if (!this.reporter.isOpen()) return;
      untracked(() => {
        this.reset();
        this.counts.set(this.reporter.summary());
        if (this.includeScreenshot()) void this.recapture();
      });
    });
  }

  // Built once: returning a fresh SafeHtml per change detection would re-render the icons and swallow clicks.
  private readonly iconCache = Object.fromEntries(Object.entries(ICONS).map(([k, v]) => [k, this.sanitizer.bypassSecurityTrustHtml(v)]));
  protected icon(name: string): SafeHtml { return this.iconCache[name] ?? ''; }

  protected async recapture() {
    this.error.set(null);
    try {
      this.screenshot.set(await this.reporter.screenshot(this.mode()));
    } catch (e) {
      this.screenshot.set(null);
      this.error.set('Could not take a screenshot. You can still send the report without one.');
      console.warn('[ensure] screenshot failed', e);
    }
  }

  protected toggleScreenshot(on: boolean) {
    if (!this.allowScreenshot) return;
    this.includeScreenshot.set(on);
    // Capture lazily: only when the reporter turns it on and we have nothing yet.
    if (on && !this.screenshot() && !this.reporter.busy()) void this.recapture();
    if (!on) this.error.set(null);
  }

  protected setMode(m: TextMode) {
    if (m === this.mode()) return;
    this.mode.set(m);
    void this.recapture();
  }

  protected setShapes(next: Shape[]) {
    this.history.update(h => [...h, this.shapes()].slice(-50));
    this.redoStack.set([]);
    this.shapes.set(next);
  }
  protected undo() {
    const h = this.history(); if (!h.length) return;
    this.redoStack.update(r => [...r, this.shapes()]);
    this.shapes.set(h[h.length - 1]); this.history.set(h.slice(0, -1));
  }
  protected redo() {
    const r = this.redoStack(); if (!r.length) return;
    this.history.update(h => [...h, this.shapes()]);
    this.shapes.set(r[r.length - 1]); this.redoStack.set(r.slice(0, -1));
  }
  protected clearShapes() { if (this.shapes().length) this.setShapes([]); }
  protected canUndo = computed(() => this.history().length > 0);
  protected canRedo = computed(() => this.redoStack().length > 0);

  protected setPinNote(id: string, note: string) {
    this.shapes.update(list => list.map(s => (s.id === id && s.type === 'pin' ? { ...s, note } : s)));
  }

  protected addFiles(ev: Event) {
    const input = ev.target as HTMLInputElement;
    const picked = Array.from(input.files ?? []);
    this.files.update(f => [...f, ...picked].slice(0, 5));
    input.value = '';
  }
  protected removeFile(i: number) { this.files.update(f => f.filter((_, j) => j !== i)); }

  protected async send() {
    if (!this.title.trim()) { this.error.set('Add a short title so the team knows what went wrong.'); return; }
    this.phase.set('sending');
    this.error.set(null);
    try {
      const res = await this.reporter.submit({
        title: this.title, description: this.description, kind: this.kind,
        // Annotations (and pin notes) belong to the screenshot, so they are dropped with it.
        shapes: this.includeScreenshot() ? this.shapes() : [],
        screenshot: this.includeScreenshot() ? this.screenshot() : null,
        attachments: this.files(),
      });
      this.sentId.set(res.id);
      this.phase.set('sent');
    } catch (e) {
      console.warn('[ensure] report upload failed', e);
      this.error.set('Sending failed. Check your connection and try again.');
      this.phase.set('edit');
    }
  }

  protected close() { this.reporter.close(); }

  private reset() {
    this.title = ''; this.description = ''; this.kind = this.kinds[0]?.value ?? 'bug';
    this.shapes.set([]); this.history.set([]); this.redoStack.set([]); this.files.set([]);
    this.phase.set('edit'); this.error.set(null); this.sentId.set(null); this.screenshot.set(null);
    this.mode.set(this.options.textMode ?? 'scramble-all');
    this.includeScreenshot.set(this.allowScreenshot && this.options.screenshot !== false);
  }

  protected onKey(ev: KeyboardEvent) {
    const sc = this.options.shortcut === undefined ? 'ctrl+shift+b' : this.options.shortcut;
    if (!this.reporter.isOpen()) {
      if (sc && matches(ev, sc)) { ev.preventDefault(); void this.reporter.open(); }
      return;
    }
    if (ev.key === 'Escape') { this.close(); return; }
    if (!this.includeScreenshot()) return;
    const path = ev.composedPath();
    if (path.some(n => n instanceof HTMLElement && (n.tagName === 'INPUT' || n.tagName === 'TEXTAREA'))) return;
    if ((ev.ctrlKey || ev.metaKey) && ev.key.toLowerCase() === 'z') { ev.preventDefault(); ev.shiftKey ? this.redo() : this.undo(); return; }
    const map: Record<string, Tool> = { s: 'squiggle', p: 'pen', h: 'highlight', a: 'arrow', r: 'rect', b: 'blur', n: 'pin' };
    const t = map[ev.key.toLowerCase()];
    if (t && !ev.ctrlKey && !ev.metaKey && !ev.altKey) this.tool.set(t);
  }
}

function matches(ev: KeyboardEvent, combo: string): boolean {
  const parts = combo.toLowerCase().split('+').map(p => p.trim());
  const key = parts.pop();
  const want = (m: string) => parts.includes(m);
  return ev.key.toLowerCase() === key
    && (want('ctrl') ? ev.ctrlKey || ev.metaKey : !(ev.ctrlKey || ev.metaKey))
    && want('shift') === ev.shiftKey && want('alt') === ev.altKey;
}
