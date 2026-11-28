import spec from '../../../../../spec/flags-evaluation/cases.json';
import buckets from '../../../../../spec/flags-evaluation/buckets.json';
import { bucket, Evaluator, murmur3 } from './evaluator';
import { FlagConfig, FlagContext, Ruleset } from './models';

interface SpecCase {
  name: string;
  flag: string;
  context: FlagContext;
  expect: { reason: string; variation?: number | null; value?: unknown; ruleIndex?: number; experiment?: string | null };
}

describe('TS evaluator against the shared spec', () => {
  it('murmur3 matches the reference vectors', () => {
    for (const v of spec.murmur3) expect(murmur3(v.input)).withContext(v.input).toBe(v.expected);
  });

  it('buckets match the fixtures', () => {
    for (const b of buckets as { salt: string; value: string; bucket: number }[])
      expect(bucket(b.salt, b.value)).withContext(`${b.salt}.${b.value}`).toBe(b.bucket);
  });

  for (const suite of spec.suites) {
    describe(suite.name, () => {
      const evaluator = new Evaluator(suite.ruleset as unknown as Ruleset);
      for (const c of suite.cases as unknown as SpecCase[]) {
        it(c.name, () => {
          const r = evaluator.evaluate(c.flag, c.context);
          expect(r.reason.kind as string).toBe(c.expect.reason);
          if ('variation' in c.expect) expect(r.variationIndex).toBe(c.expect.variation ?? null);
          if ('value' in c.expect) expect(r.value as unknown).toEqual(c.expect.value);
          if ('ruleIndex' in c.expect) expect(r.reason.ruleIndex).toBe(c.expect.ruleIndex);
          if ('experiment' in c.expect) expect(r.reason.experimentKey ?? null).toBe(c.expect.experiment ?? null);
        });
      }
    });
  }

  it('splits a 25/75 rollout close to its weights and stays sticky', () => {
    const flag: FlagConfig = {
      key: 'dist', enabled: true, variations: [true, false], offVariation: 1,
      fallthrough: { rollout: { bucketBy: 'key', weights: [{ variation: 0, weight: 25_000 }, { variation: 1, weight: 75_000 }] } },
    };
    const ev = new Evaluator({ version: 1, flags: { dist: flag }, segments: {} });
    let on = 0;
    for (let i = 0; i < 20_000; i++) if (ev.evaluate('dist', { user: { key: `user-${i}` } }).variationIndex === 0) on++;
    expect(on / 20_000).toBeGreaterThan(0.235);
    expect(on / 20_000).toBeLessThan(0.265);
    const first = ev.evaluate('dist', { user: { key: 'bryn' } }).variationIndex;
    for (let i = 0; i < 20; i++) expect(ev.evaluate('dist', { user: { key: 'bryn' } }).variationIndex).toBe(first);
  });
});
