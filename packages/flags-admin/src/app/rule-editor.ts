import { Component, computed, input, OnInit, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Clause, JsonValue, Op, OPS, Serve } from '@ensure/flags';
import { SegmentDto, VariationDto } from './models';
import { pct, show, VARIATION_COLORS } from './util';

export const OP_LABELS: Record<Op, string> = {
  in: 'is one of', contains: 'contains', startsWith: 'starts with', endsWith: 'ends with', matches: 'matches regex',
  lessThan: '<', lessThanOrEqual: '≤', greaterThan: '>', greaterThanOrEqual: '≥', before: 'is before', after: 'is after',
  semVerEqual: 'semver =', semVerLessThan: 'semver <', semVerGreaterThan: 'semver >', inSegment: 'is in segment',
};

const NUMERIC: Op[] = ['lessThan', 'lessThanOrEqual', 'greaterThan', 'greaterThanOrEqual'];
const STRINGY: Op[] = ['contains', 'startsWith', 'endsWith', 'matches', 'semVerEqual', 'semVerLessThan', 'semVerGreaterThan'];

/** "GB, IE, 42, true, \"007\"" → ['GB', 'IE', 42, true, '007'], typed by the operator. */
export function parseValues(text: string, op: Op): JsonValue[] {
  return splitList(text).map((raw) => {
    if (STRINGY.includes(op) || op === 'inSegment') return unquote(raw);
    if (NUMERIC.includes(op)) return Number(unquote(raw));
    if (/^".*"$/.test(raw)) return raw.slice(1, -1);
    if (raw === 'true' || raw === 'false') return raw === 'true';
    if (op === 'in' && /^-?\d+(\.\d+)?$/.test(raw) && !/^0\d/.test(raw)) return Number(raw);
    return raw;
  });
}

export function formatValues(values: JsonValue[]): string {
  return values.map((v) => (typeof v === 'string' ? (/^(true|false|-?\d+(\.\d+)?)$/.test(v) ? `"${v}"` : v) : JSON.stringify(v))).join(', ');
}

function splitList(text: string): string[] {
  return text.split(/[,\n]/).map((s) => s.trim()).filter(Boolean);
}

function unquote(s: string): string {
  return /^".*"$/.test(s) ? s.slice(1, -1) : s;
}

/** One condition: attribute, operator, values. Keeps its own text so typing commas isn't fought by re-formatting. */
@Component({
  selector: 'ef-clause',
  imports: [FormsModule],
  template: `
    <div class="row">
      <span class="muted" style="width: 28px">{{ first() ? 'If' : 'and' }}</span>
      @if (clause().op !== 'inSegment') {
        <input class="attr" list="ef-attributes" [ngModel]="clause().attribute" (ngModelChange)="clause().attribute = $event; changed.emit()"
          placeholder="attribute" aria-label="Attribute" [disabled]="disabled()" style="width: 150px">
      } @else {
        <span class="chip attr">{{ kindOf() }}</span>
      }
      <select class="op" [ngModel]="opChoice()" (ngModelChange)="setOp($event)" aria-label="Operator" [disabled]="disabled()">
        @for (o of ops; track o) {
          <option [value]="o">{{ labels[o] }}</option>
          @if (o !== 'inSegment') { <option [value]="'!' + o">not {{ labels[o] }}</option> }
        }
        <option value="!inSegment">is not in segment</option>
      </select>
      @if (clause().op === 'inSegment') {
        <select [ngModel]="clause().values[0] ?? ''" (ngModelChange)="clause().values = $event ? [$event] : []; changed.emit()" aria-label="Segment" [disabled]="disabled()">
          <option value="" disabled>Choose a segment</option>
          @for (s of segments(); track s.key) { <option [value]="s.key">{{ s.name }}</option> }
        </select>
      } @else {
        <input class="lit" [ngModel]="text" (ngModelChange)="setText($event)" [placeholder]="placeholder()" aria-label="Values"
          [disabled]="disabled()" style="flex: 1; min-width: 140px">
      }
      <button class="ghost" (click)="remove.emit()" [disabled]="disabled()" aria-label="Remove condition" title="Remove condition">✕</button>
    </div>
  `,
})
export class ClauseEditor implements OnInit {
  readonly clause = input.required<Clause>();
  readonly first = input(false);
  readonly segments = input<SegmentDto[]>([]);
  readonly disabled = input(false);
  readonly changed = output<void>();
  readonly remove = output<void>();

  protected readonly ops = OPS;
  protected readonly labels = OP_LABELS;
  protected text = '';

  protected readonly opChoice = computed(() => (this.clause().negate ? '!' : '') + this.clause().op);
  protected readonly kindOf = computed(() => this.segments().find((s) => s.key === this.clause().values[0])?.contextKind ?? 'user');
  protected readonly placeholder = computed(() => {
    const op = this.clause().op;
    if (NUMERIC.includes(op)) return '18';
    if (op === 'before' || op === 'after') return '2026-12-01T00:00:00Z';
    if (op.startsWith('semVer')) return '4.2.0';
    if (op === 'matches') return '^admin-';
    return 'GB, IE';
  });

  ngOnInit(): void {
    this.text = formatValues(this.clause().values);
  }

  protected setOp(choice: string): void {
    const c = this.clause();
    const negate = choice.startsWith('!');
    const op = choice.replace('!', '') as Op;
    const wasSegment = c.op === 'inSegment';
    c.op = op;
    c.negate = negate;
    if (op === 'inSegment') {
      c.attribute = 'key';
      c.values = [];
    } else {
      if (wasSegment) c.attribute = '';
      c.values = parseValues(this.text, op);
    }
    this.changed.emit();
  }

  protected setText(text: string): void {
    this.text = text;
    this.clause().values = parseValues(text, this.clause().op);
    this.changed.emit();
  }
}

/** What a rule (or everyone else) gets: one variation, or a sticky percentage rollout. */
@Component({
  selector: 'ef-serve',
  imports: [FormsModule],
  template: `
    @let s = serve();
    <div class="row">
      <span class="muted">serve</span>
      <select [ngModel]="mode()" (ngModelChange)="setMode($event)" aria-label="Serve" [disabled]="disabled() || locked()" class="val">
        @for (v of variations(); track $index) { <option [value]="'v' + $index">{{ label($index) }}</option> }
        <option value="rollout">percentage rollout…</option>
      </select>
      @if (s.rollout?.experimentKey) { <span class="pill cyan" [title]="locked() ? 'Locked while the experiment runs' : ''">A/B {{ s.rollout!.experimentKey }}{{ locked() ? ' · locked' : '' }}</span> }
    </div>
    @if (s.rollout; as r) {
      <div class="stack" style="gap: 6px; padding-left: 36px">
        <div class="row" style="font-size: 12px">
          <span>Sticky by</span>
          <input class="attr" list="ef-attributes" [ngModel]="r.bucketBy || 'key'" (ngModelChange)="r.bucketBy = $event; changed.emit()" style="width: 120px"
            aria-label="Bucket by attribute" [disabled]="disabled() || locked()">
          <span class="spacer"></span>
          @for (w of r.weights; track w.variation) {
            <label class="row" style="gap: 4px">
              <span [style.color]="color(w.variation)">●</span>{{ short(w.variation) }}
              <input type="number" min="0" max="100" step="0.1" [ngModel]="w.weight / 1000" (ngModelChange)="w.weight = toWeight($event); changed.emit()"
                style="width: 64px" [attr.aria-label]="'Percent for ' + short(w.variation)" [disabled]="disabled() || locked()">%
            </label>
          }
        </div>
        <div class="bar" aria-hidden="true">
          @for (w of r.weights; track w.variation) { <span [style.width.%]="w.weight / 1000" [style.background]="color(w.variation)"></span> }
        </div>
        @if (total() !== 100000) { <div class="error-text">Weights add up to {{ pct(total()) }}; they must total 100%.</div> }
      </div>
    }
  `,
})
export class ServeEditor {
  readonly serve = input.required<Serve>();
  readonly variations = input.required<VariationDto[]>();
  readonly disabled = input(false);
  readonly locked = input(false);
  /** Re-evaluated on parent changes so totals stay current. */
  readonly rev = input(0);
  readonly changed = output<void>();
  protected readonly pct = pct;

  protected readonly mode = computed(() => {
    this.rev();
    const s = this.serve();
    return s.rollout ? 'rollout' : `v${s.variation ?? 0}`;
  });
  protected readonly total = computed(() => {
    this.rev();
    return (this.serve().rollout?.weights ?? []).reduce((a, w) => a + w.weight, 0);
  });

  protected label(i: number): string {
    const v = this.variations()[i];
    return v?.name ? `${v.name} · ${show(v.value)}` : show(v?.value);
  }
  protected short(i: number): string {
    const v = this.variations()[i];
    return v?.name ?? show(v?.value);
  }
  protected color(i: number): string {
    return VARIATION_COLORS[i % VARIATION_COLORS.length];
  }
  protected toWeight(p: number): number {
    return Math.max(0, Math.min(100_000, Math.round((Number(p) || 0) * 1000)));
  }

  protected setMode(m: string): void {
    const s = this.serve();
    if (m === 'rollout') {
      const n = this.variations().length;
      const each = Math.floor(100_000 / n);
      s.rollout = { bucketBy: 'key', weights: this.variations().map((_, i) => ({ variation: i, weight: i === 0 ? 100_000 - each * (n - 1) : each })) };
      s.variation = null;
    } else {
      s.variation = Number(m.slice(1));
      s.rollout = null;
    }
    this.changed.emit();
  }
}
