import { Component, provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ENSURE_CONTEXT_CONTRIBUTORS, provideEnsure } from '@ensure/core';
import { EnsureAnalytics } from './analytics.service';
import { EnsureFeatureDirective } from './feature.directive';
import { HeatmapData, matchesHotkey, placePoints } from './heatmap-overlay';
import { cleanKey, elementKey, normalizeRoute } from './privacy';
import { withAnalytics } from './provide';

describe('privacy helpers', () => {
  it('turns URLs into route templates without ids, emails or query strings', () => {
    expect(normalizeRoute('/orders/8F0C2B1E-1234-4C3D-9E8F-0123456789AB/lines/45321?email=a@b.com#x')).toBe('/orders/:id/lines/:id');
    expect(normalizeRoute('https://app.contoso.com/People/jane.doe@contoso.com')).toBe('/people/:id');
    expect(normalizeRoute('/orders/:id')).toBe('/orders/:id');
    expect(normalizeRoute('')).toBe('/');
  });

  it('describes elements by tag and stable attributes only, never text or data', () => {
    const host = document.createElement('div');
    host.innerHTML = `
      <section id="orders">
        <ul><li>Jane Smith</li><li><button class="btn x-123">Delete Jane</button></li></ul>
        <div id="row-12345"><a>Open</a></div>
        <span data-ensure-feature="orders.export"><i>icon</i></span>
      </section>`;
    document.body.appendChild(host);
    try {
      const button = host.querySelector('button')!;
      const key = elementKey(button);
      expect(key).toBe('#orders > ul > li:nth-of-type(2) > button');
      expect(document.querySelector(key)).toBe(button);
      expect(key).not.toContain('Jane');
      expect(elementKey(host.querySelector('a')!)).toBe('#orders > div > a'); // id with a number is skipped
      expect(elementKey(host.querySelector('i')!)).toBe('span[data-ensure-feature="orders.export"] > i');
    } finally {
      host.remove();
    }
  });

  it('refuses keys holding emails or numbers', () => {
    expect(cleanKey('orders.export')).toBe('orders.export');
    expect(cleanKey('export for jane@x.com')).toBeNull();
    expect(cleanKey('customer-80010150')).toBeNull();
  });

  it('matches the overlay hotkey by physical key as well', () => {
    const e = new KeyboardEvent('keydown', { key: 'Ó', code: 'KeyH', altKey: true, shiftKey: true });
    expect(matchesHotkey(e, 'alt+shift+h')).toBeTrue();
    expect(matchesHotkey(new KeyboardEvent('keydown', { key: 'h', code: 'KeyH' }), 'alt+shift+h')).toBeFalse();
  });
});

@Component({
  imports: [EnsureFeatureDirective],
  template: `<main>
    <p class="customer">Jane Smith, 082 555 1234</p>
    <button ensureFeature="orders.bulk-edit" ensureFeatureAction="open"><b>Bulk edit</b></button>
    <button data-ensure-track="help.opened">Help</button>
    <div data-ensure-ignore><button class="secret">Ignored</button></div>
    <input class="name" value="Jane" />
  </main>`,
})
class Host {}

@Component({ template: '' })
class Blank {}

describe('EnsureAnalytics', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([{ path: 'orders/:id', component: Blank }, { path: '**', component: Blank }]),
        provideEnsure({ appName: 'Orders', release: '1.0.0' }, withAnalytics({ flushIntervalMs: 60_000, overlay: false })),
        { provide: ENSURE_CONTEXT_CONTRIBUTORS, multi: true, useValue: () => ({ flags: { 'new-nav': true }, experiments: { x: 1 } }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('records feature clicks, tracked elements and heatmap positions, with no page text', async () => {
    const analytics = TestBed.inject(EnsureAnalytics);
    const fixture = TestBed.createComponent(Host);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    document.body.appendChild(el);
    try {
      (el.querySelector('b') as HTMLElement).click();
      (el.querySelector('[data-ensure-track]') as HTMLElement).click();
      (el.querySelector('.secret') as HTMLElement).click();
      (el.querySelector('input') as HTMLElement).click();

      const types = analytics.pending().map((e) => e.type);
      expect(types).toEqual(['feature', 'click', 'event', 'click', 'click']);
      const feature = analytics.pending()[0];
      expect(feature.feature).toBe('orders.bulk-edit');
      expect(feature.name).toBe('open');
      const click = analytics.pending()[1];
      expect(click.element).toBe('button[data-ensure-feature="orders.bulk-edit"]');
      expect(click.x).toBeGreaterThanOrEqual(0);
      expect(click.rx).toBeDefined();

      const flushed = analytics.flush();
      await Promise.resolve();
      await new Promise((r) => setTimeout(r));
      const req = http.expectOne('/_ensure/analytics/events');
      const body = req.request.body;
      expect(body.app).toBe('Orders');
      expect(body.variants).toEqual({ 'new-nav': true });
      expect(body.events.length).toBe(5);
      const text = JSON.stringify(body);
      expect(text).not.toContain('Jane');
      expect(text).not.toContain('082');
      expect(text).not.toContain('Bulk edit');
      req.flush({ accepted: 5, dropped: 0 }, { status: 202, statusText: 'Accepted' });
      await flushed;
      expect(analytics.pending().length).toBe(0);
    } finally {
      el.remove();
    }
  });

  it('records page views with the route template, once per page', async () => {
    const analytics = TestBed.inject(EnsureAnalytics);
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/orders/8812345?tab=notes');
    await router.navigateByUrl('/orders/8812345?tab=lines');
    const views = analytics.pending().filter((e) => e.type === 'page_view');
    expect(views.length).toBe(1);
    expect(views[0].route).toBe('/orders/:id');
  });

  it('ignores feature names that carry personal data', () => {
    const analytics = TestBed.inject(EnsureAnalytics);
    analytics.feature('export for jane@x.com');
    analytics.track('customer 80010150');
    expect(analytics.pending().filter((e) => e.type !== 'page_view').length).toBe(0);
  });
});

describe('heatmap placement', () => {
  it('follows the element when it exists and falls back to page position', () => {
    const btn = document.createElement('button');
    btn.id = 'heat-target';
    btn.style.cssText = 'position:absolute;left:100px;top:200px;width:50px;height:20px';
    document.body.appendChild(btn);
    try {
      const data: HeatmapData = {
        route: '/', clicks: 2, views: 1, pageHeight: 1000, elements: [],
        points: [
          { element: '#heat-target', rx: 0.5, ry: 0.5, x: 0.9, y: 900 },
          { element: '#gone', rx: 0.5, ry: 0.5, x: 0, y: 40 },
        ],
      };
      const [a, b] = placePoints(data, document);
      expect(Math.round(a.x)).toBe(125 + Math.round(window.scrollX));
      expect(Math.round(a.y)).toBe(210 + Math.round(window.scrollY));
      expect(b).toEqual({ x: 0, y: 40 });
    } finally {
      btn.remove();
    }
  });
});

describe('EnsureAnalytics without routes', () => {
  it('records the page view and page load of an app that has no router', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideEnsure({ appName: 'Orders' }, withAnalytics({ flushIntervalMs: 60_000, overlay: false })),
      ],
    });
    const analytics = TestBed.inject(EnsureAnalytics);
    expect(analytics.pending().map((e) => e.type)).toEqual(['page_view']);
    // The page is complete and quiet in the test browser, so the load is handed over within ~1.5 s.
    for (let i = 0; i < 40 && !analytics.pendingLoads().length; i++) await new Promise((r) => setTimeout(r, 100));
    const load = analytics.pendingLoads()[0];
    expect(load).toBeDefined();
    expect(load.kind).toBe('load');
    expect(load.requests[0].type).toBe('document');
    TestBed.inject(HttpTestingController).verify();
  });
});
