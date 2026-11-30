import { NetworkEntry } from '@ensure/core';
import { buildRequests, requestFromTiming } from './page-load';

function timing(p: Partial<PerformanceResourceTiming> & { name: string; startTime: number; duration: number }): PerformanceResourceTiming {
  return {
    initiatorType: 'fetch', domainLookupStart: 0, domainLookupEnd: 0, connectStart: 0, connectEnd: 0, secureConnectionStart: 0,
    requestStart: p.startTime + 2, responseStart: p.startTime + p.duration - 5, responseEnd: p.startTime + p.duration,
    transferSize: 900, encodedBodySize: 600, decodedBodySize: 1200, nextHopProtocol: 'h2',
    ...p,
  } as PerformanceResourceTiming;
}

function captured(p: Partial<NetworkEntry> & { url: string; timestamp: number }): NetworkEntry {
  return { id: 'r', method: 'GET', requestHeaders: {}, pending: false, ...p } as NetworkEntry;
}

describe('page load network rows', () => {
  it('turns resource timings into network rows without query strings', () => {
    const row = requestFromTiming(timing({ name: 'https://app.test/api/orders?customer=jane@x.com', startTime: 1100, duration: 300 }), 1000);
    expect(row.url).toBe('https://app.test/api/orders');
    expect(row.start).toBe(100);
    expect(row.duration).toBe(300);
    expect(row.wait).toBe(293);
    expect(row.receive).toBe(5);
    expect(row.transferSize).toBe(900);
    expect(row.protocol).toBe('h2');
    expect(JSON.stringify(row)).not.toContain('jane');
  });

  it('marks cache hits', () => {
    expect(requestFromTiming(timing({ name: 'https://app.test/a.js', startTime: 0, duration: 2, transferSize: 0 }), 0).cached).toBeTrue();
  });

  it('joins timings to the calls the interceptor saw (method, status, trace) and leaves out Ensure tooling', () => {
    const timeOrigin = 1_700_000_000_000;
    const rows = buildRequests(
      [
        timing({ name: 'https://app.test/api/orders?x=1', startTime: 1200, duration: 250 }),
        timing({ name: 'https://app.test/api/orders', startTime: 1900, duration: 90 }),
        timing({ name: 'https://app.test/_ensure/analytics/events', startTime: 1300, duration: 20 }),
        timing({ name: 'https://app.test/logo.png', startTime: 1010, duration: 40, initiatorType: 'img' }),
      ],
      [
        captured({ url: '/api/orders?x=1', method: 'POST', timestamp: timeOrigin + 1203, status: 201, traceId: 't'.repeat(32), spanId: 's'.repeat(16), serverMs: 120 }),
        captured({ url: '/api/orders', timestamp: timeOrigin + 1901, status: 500, traceId: 'u'.repeat(32), spanId: 'v'.repeat(16) }),
        // Never reached the browser's timing buffer (aborted): still listed from capture.
        captured({ url: '/api/stock', timestamp: timeOrigin + 1500, status: 0, error: 'aborted', durationMs: 12 }),
        captured({ url: '/_ensure/analytics/events', timestamp: timeOrigin + 1300, status: 202 }),
      ],
      1000,
      timeOrigin,
      'https://app.test/orders',
    );
    expect(rows.map((r) => r.url)).toEqual(['https://app.test/logo.png', 'https://app.test/api/orders', '/api/stock', 'https://app.test/api/orders']);
    expect(rows[1]).toEqual(jasmine.objectContaining({ method: 'POST', status: 201, traceId: 't'.repeat(32), serverMs: 120, start: 200 }));
    expect(rows[3]).toEqual(jasmine.objectContaining({ status: 500, spanId: 'v'.repeat(16) }));
    expect(rows[2]).toEqual(jasmine.objectContaining({ failed: true, start: 500, duration: 12 }));
    expect(rows[0].method).toBe('GET');
  });
});
