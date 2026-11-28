import { Component, inject, input } from '@angular/core';
import { JsonValue } from '@ensure/flags';
import { AppState } from './state';
import { VariationDto } from './models';

export function show(v: JsonValue | undefined): string {
  if (v === undefined) return '—';
  return typeof v === 'string' ? v : JSON.stringify(v);
}

export function variationLabel(variations: VariationDto[], i: number | null | undefined): string {
  if (i === null || i === undefined) return '—';
  const v = variations[i];
  if (!v) return `#${i}`;
  return v.name ? `${v.name} (${show(v.value)})` : show(v.value);
}

export function ago(iso: string | null | undefined): string {
  if (!iso) return 'never';
  const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return 'just now';
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  if (s < 86400 * 30) return `${Math.floor(s / 86400)} d ago`;
  return new Date(iso).toLocaleDateString();
}

export function pct(weight: number): string {
  const p = weight / 1000;
  return `${Number.isInteger(p) ? p : p.toFixed(1)}%`;
}

/** Variation colours, in Dracula order. */
export const VARIATION_COLORS = ['#50fa7b', '#bd93f9', '#ff79c6', '#8be9fd', '#ffb86c', '#f1fa8c', '#ff5555', '#6272a4'];

/** Environment switcher shared by the flag pages. */
@Component({
  selector: 'ef-env-tabs',
  template: `
    <div class="tabs" role="tablist" aria-label="Environment">
      @for (e of state.environments(); track e.key) {
        <button role="tab" [attr.aria-selected]="e.key === state.env()?.key" (click)="state.selectEnv(e.key)">
          {{ e.name }}
          @if (dots(); as d) { @if (d[e.key] !== undefined) {
            <span [style.color]="d[e.key] ? 'var(--green)' : 'var(--comment)'" aria-hidden="true">●</span>
          } }
        </button>
      }
    </div>
  `,
})
export class EnvTabs {
  protected readonly state = inject(AppState);
  /** Optional on/off dot per environment. */
  readonly dots = input<Record<string, boolean> | null>(null);
}
