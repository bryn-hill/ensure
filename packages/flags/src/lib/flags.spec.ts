import { Component, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { collectEnsureContext, ENSURE_CONTEXT_CONTRIBUTORS, provideEnsure } from '@ensure/core';
import { EnsureFlagDirective } from './flag.directive';
import { EnsureFlags } from './flags.service';
import { provideEnsureFlags, withFlags } from './provide';

interface Call { url: string; body: any }

function mockFetch(flags: Record<string, unknown>, version = 3) {
  const calls: Call[] = [];
  spyOn(window, 'fetch').and.callFake(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    calls.push({ url, body: init?.body ? JSON.parse(String(init.body)) : null });
    const payload = url.endsWith('/sdk/evaluate') ? { version, flags } : {};
    return new Response(JSON.stringify(payload), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  return calls;
}

async function settle() {
  const flags = TestBed.inject(EnsureFlags);
  for (let i = 0; i < 50 && !flags.ready(); i++) await new Promise((r) => setTimeout(r, 5));
}

beforeEach(() => {
  localStorage.clear();
  sessionStorage.clear();
});

describe('EnsureFlags', () => {
  function setup(extra: Partial<Parameters<typeof provideEnsureFlags>[0]> = {}) {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideEnsureFlags({ clientKey: 'cli-test', streaming: false, flushIntervalMs: 60_000, ...extra }),
      ],
    });
    return TestBed.inject(EnsureFlags);
  }

  it('fetches values for the context and exposes them as signals', async () => {
    const calls = mockFetch({ 'checkout.new-flow': { value: true, variation: 0, reason: 'RuleMatch' } });
    const flags = setup({ context: { user: { key: 'u1', country: 'GB' } } });
    const on = flags.bool('checkout.new-flow');
    expect(on()).toBeFalse();
    await settle();
    expect(on()).toBeTrue();
    expect(flags.ready()).toBeTrue();
    expect(flags.version()).toBe(3);
    expect(calls[0].url).toBe('/_ensure/flags/sdk/evaluate');
    expect(calls[0].body.context.user).toEqual({ key: 'u1', country: 'GB' });
  });

  it('falls back to bootstrap, then defaults', async () => {
    mockFetch({});
    const flags = setup({ bootstrap: { limit: 25 } });
    expect(flags.value('limit', 10)()).toBe(25);
    expect(flags.value('missing', 'x')()).toBe('x');
  });

  it('gives anonymous visitors a stable key', async () => {
    const calls = mockFetch({});
    setup();
    await settle();
    const key = calls[0].body.context.user.key;
    expect(typeof key).toBe('string');
    expect(localStorage.getItem('ensure.flags.anonymous-id')).toBe(key);
  });

  it('overrides win over server values and can be cleared', async () => {
    mockFetch({ color: { value: 'red', variation: 0, reason: 'Fallthrough' } });
    const flags = setup();
    await settle();
    const color = flags.value('color', 'none');
    flags.override('color', 'blue');
    expect(color()).toBe('blue');
    expect(flags.flags().find((f) => f.key === 'color')?.source).toBe('override');
    flags.clearOverride('color');
    expect(color()).toBe('red');
  });

  it('sends one exposure per experiment, plus tracked metrics', async () => {
    const calls = mockFetch({ pricing: { value: 'B', variation: 1, reason: 'Fallthrough', experimentKey: 'pricing-test' } });
    const flags = setup({ context: { user: { key: 'u9' } } });
    await settle();
    flags.get('pricing', 'A');
    flags.get('pricing', 'A');
    flags.track('checkout.completed', 49.99);
    await flags.flush();
    const sent = calls.find((c) => c.url.endsWith('/sdk/events'))!.body.events;
    const exposures = sent.filter((e: any) => e.kind === 'exposure');
    expect(exposures.length).toBe(1);
    expect(exposures[0]).toEqual(jasmine.objectContaining({ experimentKey: 'pricing-test', variation: 1, contextKey: 'u9' }));
    expect(sent.find((e: any) => e.kind === 'track')).toEqual(jasmine.objectContaining({ metricKey: 'checkout.completed', value: 49.99 }));
    expect(flags.reportContext()).toEqual({ flags: { pricing: 'B' }, experiments: { 'pricing-test': 1 } });
  });

  it('identify() refetches for the new context', async () => {
    const calls = mockFetch({});
    const flags = setup();
    await settle();
    await flags.identify({ user: { key: 'bryn' }, org: { key: 'acme', plan: 'pro' } });
    expect(calls.at(-1)!.body.context).toEqual({ user: { key: 'bryn' }, org: { key: 'acme', plan: 'pro' } });
  });
});

describe('withFlags()', () => {
  it('uses the core endpoint and contributes flags and experiments context', async () => {
    const calls = mockFetch({ pricing: { value: 'B', variation: 1, reason: 'Fallthrough', experimentKey: 'p' } });
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideEnsure({ appName: 'Test', endpoint: '/api/_ensure/' }, withFlags({ clientKey: 'cli-test', streaming: false, sendEvents: false })),
      ],
    });
    TestBed.inject(EnsureFlags);
    await settle();
    expect(calls[0].url).toBe('/api/_ensure/flags/sdk/evaluate');
    const ctx = await collectEnsureContext(TestBed.inject(ENSURE_CONTEXT_CONTRIBUTORS));
    expect(ctx['flags']).toEqual({ pricing: 'B' });
    expect(ctx['experiments']).toEqual({ p: 1 });
  });
});

@Component({
  imports: [EnsureFlagDirective],
  template: `<span *ensureFlag="'beta'; else off">on</span><ng-template #off>off</ng-template>
    <b *ensureFlag="'layout'; value: 'B'">B</b>`,
})
class Host {}

describe('*ensureFlag', () => {
  it('switches between then and else templates live', async () => {
    mockFetch({ beta: { value: false, variation: 1, reason: 'Off' }, layout: { value: 'B', variation: 1, reason: 'Fallthrough' } });
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideEnsureFlags({ clientKey: 'cli-test', streaming: false, sendEvents: false })],
    });
    const fixture = TestBed.createComponent(Host);
    await settle();
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent.replace(/\s+/g, '')).toBe('offB');
    TestBed.inject(EnsureFlags).override('beta', true);
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent.replace(/\s+/g, '')).toBe('onB');
  });
});
