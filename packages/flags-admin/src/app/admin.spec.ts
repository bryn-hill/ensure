import { diffLines } from './diff';
import { Op } from '@ensure/flags';
import { formatValues, parseValues as parse } from './rule-editor';

const parseValues = (text: string, op: Op) => parse(text, op) as unknown[];

describe('rule editor values', () => {
  it('types values by operator', () => {
    expect(parseValues('GB, IE', 'in')).toEqual(['GB', 'IE']);
    expect(parseValues('42, true, "007", 0123', 'in')).toEqual([42, true, '007', '0123']);
    expect(parseValues('18', 'greaterThan')).toEqual([18]);
    expect(parseValues('4.2.0', 'semVerGreaterThan')).toEqual(['4.2.0']);
    expect(parseValues('123', 'contains')).toEqual(['123']);
  });

  it('round-trips through formatValues', () => {
    const values: (string | number | boolean)[] = ['GB', '42', 7, true];
    expect(parseValues(formatValues(values), 'in')).toEqual(values);
  });
});

describe('diffLines', () => {
  it('shows removals before additions, with context', () => {
    const d = diffLines('a\nb\nc\nd\ne', 'a\nb\nX\nd\ne', 1);
    expect(d.map((l) => `${l.kind}:${l.text}`)).toEqual(['same:b', 'del:c', 'add:X', 'same:d']);
  });
});
