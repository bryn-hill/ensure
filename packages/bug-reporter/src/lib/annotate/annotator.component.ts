import {
  ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, input, model, signal, viewChild,
} from '@angular/core';
import { Screenshot } from '../screenshot';
import { Point, Shape, Tool, normRect, renderAll } from './shapes';

let nextId = 0;

@Component({
  selector: 'ensure-annotator',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<canvas #canvas
      [class]="'tool-' + tool()"
      (pointerdown)="down($event)" (pointermove)="move($event)" (pointerup)="up($event)" (pointercancel)="up($event)"
      role="img" aria-label="Screenshot with annotations"></canvas>`,
  styles: [`
    :host { display: block; min-height: 0; }
    canvas { display: block; width: 100%; height: auto; max-height: 100%; object-fit: contain; touch-action: none;
      border-radius: 8px; background: #fff; box-shadow: 0 1px 3px rgba(20,24,40,.12); cursor: crosshair; }
    canvas.tool-pin { cursor: copy; }
  `],
})
export class AnnotatorComponent {
  readonly screenshot = input.required<Screenshot>();
  readonly shapes = model<Shape[]>([]);
  readonly tool = input<Tool>('squiggle');
  readonly color = input<string>('#ef4444');
  readonly strokeWidth = input<number>(3);

  private readonly canvas = viewChild.required<ElementRef<HTMLCanvasElement>>('canvas');
  private readonly draft = signal<Shape | null>(null);

  constructor() {
    afterRenderEffect(() => {
      const shot = this.screenshot();
      const shapes = this.shapes();
      const draft = this.draft();
      const c = this.canvas().nativeElement;
      if (c.width !== shot.width || c.height !== shot.height) { c.width = shot.width; c.height = shot.height; }
      const ctx = c.getContext('2d')!;
      const all = draft ? [...shapes, draft] : shapes;
      renderAll(ctx, shot.canvas, all, { annotations: true, k: shot.scale });
      // Show blurred areas with a dashed outline while editing (not exported).
      ctx.save();
      ctx.setLineDash([6 * shot.scale, 4 * shot.scale]);
      ctx.strokeStyle = 'rgba(31,34,51,.7)';
      ctx.lineWidth = 1.5 * shot.scale;
      for (const s of all) if (s.type === 'blur') { const r = normRect(s.from, s.to); ctx.strokeRect(r.x, r.y, r.w, r.h); }
      ctx.restore();
    });
  }

  private point(ev: PointerEvent): Point {
    const c = this.canvas().nativeElement;
    const r = c.getBoundingClientRect();
    return { x: ((ev.clientX - r.left) / r.width) * c.width, y: ((ev.clientY - r.top) / r.height) * c.height };
  }

  down(ev: PointerEvent) {
    if (ev.button !== 0) return;
    const p = this.point(ev);
    const base = { id: `s${++nextId}`, color: this.color(), width: this.strokeWidth() };
    const tool = this.tool();
    if (tool === 'pin') {
      const n = this.shapes().filter(s => s.type === 'pin').length + 1;
      this.shapes.update(list => [...list, { ...base, type: 'pin', at: p, n, note: '' }]);
      return;
    }
    (ev.target as Element).setPointerCapture(ev.pointerId);
    if (tool === 'pen' || tool === 'highlight') this.draft.set({ ...base, type: tool, points: [p] });
    else this.draft.set({ ...base, type: tool, from: p, to: p });
  }

  move(ev: PointerEvent) {
    const d = this.draft();
    if (!d) return;
    const p = this.point(ev);
    if (d.type === 'pen' || d.type === 'highlight') this.draft.set({ ...d, points: [...d.points, p] });
    else if (d.type === 'squiggle' || d.type === 'arrow' || d.type === 'rect' || d.type === 'blur') {
      // Hold shift to keep a squiggle or arrow level.
      const to = ev.shiftKey && (d.type === 'squiggle' || d.type === 'arrow') ? { x: p.x, y: d.from.y } : p;
      this.draft.set({ ...d, to });
    }
  }

  up(ev: PointerEvent) {
    const target = ev.target as Element;
    if (target.hasPointerCapture?.(ev.pointerId)) target.releasePointerCapture(ev.pointerId);
    const d = this.draft();
    this.draft.set(null);
    if (!d) return;
    let tiny = false;
    if (d.type === 'pen' || d.type === 'highlight') tiny = d.points.length < 2;
    else if ('from' in d) tiny = Math.hypot(d.to.x - d.from.x, d.to.y - d.from.y) < 4;
    if (!tiny) this.shapes.update(list => [...list, d]);
  }
}
