import { HttpClient } from '@angular/common/http';
import { DestroyRef, Injectable, inject } from '@angular/core';
import { NavigationEnd, Router } from '@angular/router';
import { EnsureAnalytics } from './analytics.service';
import { ENSURE_ANALYTICS_OPTIONS } from './options';

export interface HeatmapData {
  route: string;
  clicks: number;
  views: number;
  pageHeight: number;
  elements: { element: string; clicks: number; users: number }[];
  points: { element?: string; x?: number; y?: number; rx?: number; ry?: number }[];
}

export function matchesHotkey(event: KeyboardEvent, hotkey: string): boolean {
  const parts = hotkey.toLowerCase().split('+').map((p) => p.trim());
  const want = (m: string) => parts.includes(m);
  // With Alt held, macOS reports a different character in event.key, so compare the physical key too.
  const key = parts.at(-1)!;
  const pressed = event.key.toLowerCase() === key || event.code.toLowerCase() === `key${key}`;
  return (
    pressed &&
    event.ctrlKey === (want('ctrl') || want('control')) &&
    event.shiftKey === want('shift') &&
    event.altKey === (want('alt') || want('option')) &&
    event.metaKey === (want('meta') || want('cmd'))
  );
}

/** Where each click lands on the live page. Points tied to an element follow it if the layout moved. */
export function placePoints(data: HeatmapData, doc: Document): { x: number; y: number }[] {
  const root = doc.documentElement;
  const width = Math.max(root.scrollWidth, root.clientWidth);
  const win = doc.defaultView ?? window;
  const cache = new Map<string, DOMRect | null>();
  const rectOf = (selector: string): DOMRect | null => {
    if (!cache.has(selector)) {
      let rect: DOMRect | null = null;
      try {
        const el = doc.querySelector(selector);
        const r = el?.getBoundingClientRect();
        if (r && r.width > 0 && r.height > 0) rect = r;
      } catch {
        /* selector no longer valid */
      }
      cache.set(selector, rect);
    }
    return cache.get(selector)!;
  };
  const out: { x: number; y: number }[] = [];
  for (const p of data.points) {
    const rect = p.element ? rectOf(p.element) : null;
    if (rect && p.rx != null && p.ry != null) {
      out.push({ x: rect.left + win.scrollX + p.rx * rect.width, y: rect.top + win.scrollY + p.ry * rect.height });
    } else if (p.x != null && p.y != null) {
      out.push({ x: p.x * width, y: p.y });
    }
  }
  return out;
}

const STYLES = `
:host { all: initial; }
.layer { position: absolute; left: 0; top: 0; pointer-events: none; z-index: 2147482000; }
canvas { position: absolute; left: 0; top: 0; }
.badge { position: absolute; transform: translate(-50%, -50%); background: #0d1b3d; color: #fff; font: 600 11px/18px Inter, system-ui, sans-serif;
  padding: 0 6px; border-radius: 999px; box-shadow: 0 2px 6px rgba(13,27,61,.3); white-space: nowrap; }
.panel { position: fixed; top: 16px; right: 16px; z-index: 2147483001; width: 280px; pointer-events: auto;
  background: #fff; color: #1f2937; border: 1px solid rgba(13,27,61,.2); border-radius: 12px; box-shadow: 0 12px 28px rgba(13,27,61,.18);
  font: 13px/20px Inter, Roboto, system-ui, -apple-system, 'Segoe UI', sans-serif; overflow: hidden; }
.head { display: flex; align-items: center; gap: 8px; padding: 10px 12px; background: #0d1b3d; color: #fff; font-weight: 700; }
.head i { width: 8px; height: 8px; border-radius: 999px; background: #a5c249; }
.head button { margin-left: auto; background: none; border: 0; color: #fff; font-size: 18px; line-height: 1; cursor: pointer; }
.body { padding: 10px 12px; display: grid; gap: 8px; }
.route { font: 12px 'Fira Code', Consolas, monospace; color: #23376d; word-break: break-all; }
.stats { color: #6b7280; font-size: 12px; }
.row { display: flex; gap: 8px; }
select { flex: 1; height: 28px; border: 1px solid #e5e7eb; border-radius: 8px; font: inherit; padding: 0 6px; background: #fff; }
label.check { display: flex; gap: 6px; align-items: center; font-size: 12px; cursor: pointer; }
.scale { height: 6px; border-radius: 3px; background: linear-gradient(90deg, #2a62b8, #a5c249, #e53e3e); }
.legend { display: flex; justify-content: space-between; font-size: 11px; color: #6b7280; }
.msg { font-size: 12px; color: #6b7280; }
button:focus-visible, select:focus-visible, input:focus-visible { outline: 2px solid #a5c249; outline-offset: 2px; }
`;

/**
 * The heatmap drawn over the real page, for people with Ensure access only. Nothing about the page is sent
 * anywhere: the clicks come from the server, the page is whatever the viewer already sees.
 */
@Injectable({ providedIn: 'root' })
export class EnsureHeatmapOverlay {
  private readonly http = inject(HttpClient);
  private readonly analytics = inject(EnsureAnalytics);
  private readonly options = inject(ENSURE_ANALYTICS_OPTIONS);
  private readonly router = inject(Router, { optional: true });
  private readonly destroyRef = inject(DestroyRef);

  private host: HTMLElement | null = null;
  private shadow: ShadowRoot | null = null;
  private data: HeatmapData | null = null;
  private days = '30';
  private device = '';
  private counts = true;
  private started = false;
  private redrawTimer: ReturnType<typeof setTimeout> | undefined;
  private resizeObserver: ResizeObserver | null = null;

  get isOpen(): boolean {
    return !!this.host;
  }

  start(): void {
    if (this.started || typeof document === 'undefined' || !this.options.overlay || !this.options.enabled) return;
    this.started = true;
    const onKey = (e: KeyboardEvent) => {
      if (!matchesHotkey(e, this.options.overlayHotkey)) return;
      e.preventDefault();
      void this.toggle();
    };
    document.addEventListener('keydown', onKey);
    const sub = this.router?.events.subscribe((e) => {
      if (e instanceof NavigationEnd && this.host) void this.load();
    });
    this.destroyRef.onDestroy(() => {
      document.removeEventListener('keydown', onKey);
      sub?.unsubscribe();
      this.close();
    });
    if (new URLSearchParams(location.search).get('ensure-heatmap') === '1') setTimeout(() => void this.open(), 300);
  }

  async toggle(): Promise<void> {
    if (this.host) this.close();
    else await this.open();
  }

  async open(): Promise<void> {
    if (this.host) return;
    const allowed = await this.get<{ canView: boolean }>(`${this.analytics.endpoint}/client-config`);
    if (!allowed?.canView) {
      console.info('[ensure] The analytics heatmap needs Ensure access.');
      return;
    }
    this.device = window.innerWidth < 768 ? 'mobile' : window.innerWidth < 1200 ? 'tablet' : 'desktop';
    this.host = document.createElement('ensure-heatmap');
    this.host.setAttribute('data-ensure-ui', '');
    this.shadow = this.host.attachShadow({ mode: 'open' });
    document.body.appendChild(this.host);
    const onResize = () => this.scheduleRedraw();
    window.addEventListener('resize', onResize);
    this.resizeObserver = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(onResize) : null;
    this.resizeObserver?.observe(document.body);
    (this.host as unknown as { _cleanup: () => void })._cleanup = () => window.removeEventListener('resize', onResize);
    await this.load();
  }

  close(): void {
    if (!this.host) return;
    (this.host as unknown as { _cleanup?: () => void })._cleanup?.();
    this.resizeObserver?.disconnect();
    this.resizeObserver = null;
    this.host.remove();
    this.host = null;
    this.shadow = null;
    this.data = null;
  }

  private async load(): Promise<void> {
    const route = this.analytics.currentRoute();
    const to = new Date();
    const from = new Date(Date.now() - (Number(this.days) - 1) * 864e5);
    const params = new URLSearchParams({ route, from: from.toISOString().slice(0, 10), to: to.toISOString().slice(0, 10) });
    if (this.device) params.set('device', this.device);
    this.data = await this.get<HeatmapData>(`${this.analytics.endpoint}/heatmap?${params}`);
    this.render();
  }

  private scheduleRedraw(): void {
    clearTimeout(this.redrawTimer);
    this.redrawTimer = setTimeout(() => this.render(), 150);
  }

  private render(): void {
    if (!this.shadow) return;
    const d = this.data;
    const root = document.documentElement;
    const width = Math.max(root.scrollWidth, root.clientWidth);
    const height = Math.min(Math.max(root.scrollHeight, root.clientHeight), 20000);
    this.shadow.innerHTML = `<style>${STYLES}</style>
      <div class="layer" style="width:${width}px;height:${height}px"><canvas></canvas><div class="badges"></div></div>
      <div class="panel" role="dialog" aria-label="Click heatmap">
        <div class="head"><i></i>Click heatmap<button type="button" aria-label="Close heatmap" data-close>×</button></div>
        <div class="body">
          <div class="route">${escapeHtml(d?.route ?? this.analytics.currentRoute())}</div>
          <div class="stats">${d ? `${d.clicks.toLocaleString()} clicks · ${d.views.toLocaleString()} views` : 'Could not load clicks.'}</div>
          <div class="row">
            <select data-days aria-label="Period">${[['7', '7 days'], ['30', '30 days'], ['90', '90 days']].map(([v, t]) => `<option value="${v}" ${v === this.days ? 'selected' : ''}>${t}</option>`).join('')}</select>
            <select data-device aria-label="Device">${[['', 'All devices'], ['desktop', 'Desktop'], ['tablet', 'Tablet'], ['mobile', 'Mobile']].map(([v, t]) => `<option value="${v}" ${v === this.device ? 'selected' : ''}>${t}</option>`).join('')}</select>
          </div>
          <label class="check"><input type="checkbox" data-counts ${this.counts ? 'checked' : ''}> Show click counts on elements</label>
          <div class="scale"></div><div class="legend"><span>fewer</span><span>more clicks</span></div>
          ${d && !d.clicks ? '<div class="msg">No clicks on this page in this period yet.</div>' : ''}
          <div class="msg">Alt+Shift+H to close. Only clicks are shown; nothing from this page is stored.</div>
        </div>
      </div>`;
    this.shadow.querySelector('[data-close]')!.addEventListener('click', () => this.close());
    this.shadow.querySelector<HTMLSelectElement>('[data-days]')!.addEventListener('change', (e) => {
      this.days = (e.target as HTMLSelectElement).value;
      void this.load();
    });
    this.shadow.querySelector<HTMLSelectElement>('[data-device]')!.addEventListener('change', (e) => {
      this.device = (e.target as HTMLSelectElement).value;
      void this.load();
    });
    this.shadow.querySelector<HTMLInputElement>('[data-counts]')!.addEventListener('change', (e) => {
      this.counts = (e.target as HTMLInputElement).checked;
      this.render();
    });
    if (d) {
      this.draw(this.shadow.querySelector('canvas')!, width, height, d);
      if (this.counts) this.drawBadges(this.shadow.querySelector('.badges')!, d);
    }
  }

  private draw(canvas: HTMLCanvasElement, width: number, height: number, d: HeatmapData): void {
    // Keep the bitmap within browser limits on long pages.
    const scale = Math.min(window.devicePixelRatio || 1, 16000 / Math.max(height, 1), 1);
    canvas.width = Math.round(width * scale);
    canvas.height = Math.round(height * scale);
    canvas.style.width = `${width}px`;
    canvas.style.height = `${height}px`;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    ctx.scale(scale, scale);
    const r = 28;
    for (const p of placePoints(d, document)) {
      const g = ctx.createRadialGradient(p.x, p.y, 0, p.x, p.y, r);
      g.addColorStop(0, 'rgba(0,0,0,0.22)');
      g.addColorStop(1, 'rgba(0,0,0,0)');
      ctx.fillStyle = g;
      ctx.fillRect(p.x - r, p.y - r, r * 2, r * 2);
    }
    colorize(ctx, canvas.width, canvas.height);
  }

  private drawBadges(layer: HTMLElement, d: HeatmapData): void {
    const total = Math.max(1, d.clicks);
    for (const e of d.elements.slice(0, 15)) {
      let el: Element | null = null;
      try {
        el = document.querySelector(e.element);
      } catch {
        continue;
      }
      const rect = el?.getBoundingClientRect();
      if (!rect || !rect.width) continue;
      const badge = document.createElement('div');
      badge.className = 'badge';
      badge.style.left = `${rect.right + window.scrollX - 4}px`;
      badge.style.top = `${rect.top + window.scrollY + 4}px`;
      badge.textContent = `${e.clicks.toLocaleString()} · ${Math.round((100 * e.clicks) / total)}%`;
      layer.appendChild(badge);
    }
  }

  private get<T>(url: string): Promise<T | null> {
    return new Promise((resolve) =>
      this.http.get<T>(url).subscribe({ next: (v) => resolve(v), error: () => resolve(null) }),
    );
  }
}

/** Grey intensity -> blue, green, red. */
function colorize(ctx: CanvasRenderingContext2D, w: number, h: number): void {
  if (!w || !h) return;
  const img = ctx.getImageData(0, 0, w, h);
  const px = img.data;
  for (let i = 0; i < px.length; i += 4) {
    const a = px[i + 3];
    if (!a) continue;
    const t = Math.min(1, a / 200);
    const [r, g, b] = t < 0.33 ? [42, 98 + 300 * t, 184] : t < 0.66 ? [165, 194, 73] : [229 - 40 * (1 - t), 62 + 120 * (1 - t), 62];
    px[i] = r;
    px[i + 1] = g;
    px[i + 2] = b;
    px[i + 3] = Math.min(200, 50 + a);
  }
  ctx.putImageData(img, 0, 0);
}

function escapeHtml(s: string): string {
  return s.replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]!);
}
