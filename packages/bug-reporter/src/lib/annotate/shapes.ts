export type Point = { x: number; y: number };
export type Tool = 'squiggle' | 'pen' | 'highlight' | 'arrow' | 'rect' | 'blur' | 'pin';

interface ShapeBase { id: string; color: string; width: number }
export interface StrokeShape extends ShapeBase { type: 'pen' | 'highlight'; points: Point[] }
export interface SegmentShape extends ShapeBase { type: 'squiggle' | 'arrow' | 'rect' | 'blur'; from: Point; to: Point }
export interface PinShape extends ShapeBase { type: 'pin'; at: Point; n: number; note: string }
export type Shape = StrokeShape | SegmentShape | PinShape;

export const COLORS = ['#ef4444', '#4f46e5', '#f59e0b', '#10b981', '#111827'];

/** Wavy "something is wrong here" stroke from a to b. */
export function squigglePath(ctx: CanvasRenderingContext2D, a: Point, b: Point, amp: number) {
  const dx = b.x - a.x, dy = b.y - a.y;
  const len = Math.hypot(dx, dy);
  if (len < 1) return;
  const ux = dx / len, uy = dy / len, nx = -uy, ny = ux;
  const half = amp * 1.6; // half wavelength
  const steps = Math.max(1, Math.round(len / half));
  const step = len / steps;
  ctx.moveTo(a.x, a.y);
  for (let i = 0; i < steps; i++) {
    const s0 = i * step, mid = s0 + step / 2, s1 = s0 + step;
    const sign = i % 2 === 0 ? -1 : 1;
    ctx.quadraticCurveTo(
      a.x + ux * mid + nx * amp * 2 * sign, a.y + uy * mid + ny * amp * 2 * sign,
      a.x + ux * s1, a.y + uy * s1);
  }
}

export function normRect(a: Point, b: Point) {
  return { x: Math.min(a.x, b.x), y: Math.min(a.y, b.y), w: Math.abs(b.x - a.x), h: Math.abs(b.y - a.y) };
}

/** Pixelates the region in place. Applied to the clean screenshot too, so blurred data never leaves the browser. */
export function pixelate(ctx: CanvasRenderingContext2D, s: SegmentShape, block: number) {
  const r = normRect(s.from, s.to);
  const x = Math.max(0, Math.floor(r.x)), y = Math.max(0, Math.floor(r.y));
  const w = Math.min(ctx.canvas.width - x, Math.ceil(r.w)), h = Math.min(ctx.canvas.height - y, Math.ceil(r.h));
  if (w < 1 || h < 1) return;
  const img = ctx.getImageData(x, y, w, h);
  const d = img.data;
  for (let by = 0; by < h; by += block) {
    for (let bx = 0; bx < w; bx += block) {
      let r0 = 0, g0 = 0, b0 = 0, n = 0;
      for (let yy = by; yy < Math.min(by + block, h); yy++) for (let xx = bx; xx < Math.min(bx + block, w); xx++) {
        const i = (yy * w + xx) * 4; r0 += d[i]; g0 += d[i + 1]; b0 += d[i + 2]; n++;
      }
      r0 /= n; g0 /= n; b0 /= n;
      for (let yy = by; yy < Math.min(by + block, h); yy++) for (let xx = bx; xx < Math.min(bx + block, w); xx++) {
        const i = (yy * w + xx) * 4; d[i] = r0; d[i + 1] = g0; d[i + 2] = b0;
      }
    }
  }
  ctx.putImageData(img, x, y);
}

/** Draws one non-blur shape. `k` scales stroke widths (1 = image pixels). */
export function drawShape(ctx: CanvasRenderingContext2D, s: Shape, k: number) {
  ctx.save();
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  ctx.strokeStyle = s.color;
  ctx.fillStyle = s.color;
  ctx.lineWidth = s.width * k;
  switch (s.type) {
    case 'pen':
    case 'highlight': {
      if (s.type === 'highlight') { ctx.globalAlpha = 0.35; ctx.lineWidth = s.width * 5 * k; ctx.lineCap = 'butt'; }
      ctx.beginPath();
      s.points.forEach((p, i) => (i ? ctx.lineTo(p.x, p.y) : ctx.moveTo(p.x, p.y)));
      ctx.stroke();
      break;
    }
    case 'squiggle': {
      ctx.beginPath();
      squigglePath(ctx, s.from, s.to, Math.max(2.5, s.width * 1.2) * k);
      ctx.stroke();
      break;
    }
    case 'arrow': {
      const { from: a, to: b } = s;
      const ang = Math.atan2(b.y - a.y, b.x - a.x), head = Math.max(12, s.width * 4) * k;
      ctx.beginPath(); ctx.moveTo(a.x, a.y); ctx.lineTo(b.x - Math.cos(ang) * head * 0.6, b.y - Math.sin(ang) * head * 0.6); ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(b.x, b.y);
      ctx.lineTo(b.x - head * Math.cos(ang - 0.45), b.y - head * Math.sin(ang - 0.45));
      ctx.lineTo(b.x - head * Math.cos(ang + 0.45), b.y - head * Math.sin(ang + 0.45));
      ctx.closePath(); ctx.fill();
      break;
    }
    case 'rect': {
      const r = normRect(s.from, s.to);
      ctx.beginPath(); ctx.roundRect(r.x, r.y, r.w, r.h, 4 * k); ctx.stroke();
      break;
    }
    case 'blur': {
      // In the editor, outline the blurred area so it can be seen; not drawn in exports.
      break;
    }
    case 'pin': {
      const rad = 12 * k;
      ctx.beginPath(); ctx.arc(s.at.x, s.at.y, rad, 0, Math.PI * 2); ctx.fill();
      ctx.lineWidth = 2 * k; ctx.strokeStyle = '#fff'; ctx.stroke();
      ctx.fillStyle = '#fff';
      ctx.font = `700 ${13 * k}px system-ui, sans-serif`;
      ctx.textAlign = 'center'; ctx.textBaseline = 'middle';
      ctx.fillText(String(s.n), s.at.x, s.at.y + 0.5 * k);
      break;
    }
  }
  ctx.restore();
}

/** Renders base image + blur + annotations into ctx at image resolution. */
export function renderAll(ctx: CanvasRenderingContext2D, base: CanvasImageSource, shapes: Shape[], opts: { annotations: boolean; k: number }) {
  ctx.clearRect(0, 0, ctx.canvas.width, ctx.canvas.height);
  ctx.drawImage(base, 0, 0, ctx.canvas.width, ctx.canvas.height);
  for (const s of shapes) if (s.type === 'blur') pixelate(ctx, s, Math.max(8, Math.round(10 * opts.k)));
  if (!opts.annotations) return;
  for (const s of shapes) if (s.type !== 'blur') drawShape(ctx, s, opts.k);
}
