import { Evaluator } from './evaluation/evaluator';
import { entraContext } from './entra';

describe('entraContext', () => {
  it('keys on the object id and carries groups, roles and tenant', () => {
    const ctx = entraContext({
      oid: '1111', sub: 'pairwise', tid: 't1', name: 'Ada', preferred_username: 'ada@contoso.com',
      roles: ['Ensure.Access'], groups: ['0B7C-AA', '0b7c-aa', 'g2'],
    }, { country: 'GB' });
    expect(ctx['user'] as unknown).toEqual({
      key: '1111', anonymous: false, email: 'ada@contoso.com', name: 'Ada', roles: ['Ensure.Access'],
      groups: ['0b7c-aa', 'g2'], tenantId: 't1', country: 'GB',
    });
  });

  it('returns an empty context when nobody is signed in', () => {
    expect(entraContext(undefined)).toEqual({});
  });

  it('matches a ring rule through its segments', () => {
    const ruleset = {
      version: 1, environment: 'production',
      segments: {
        core: { key: 'core', rules: [{ clauses: [{ attribute: 'groups', op: 'in' as const, values: ['g-core'] }] }] },
        mgmt: { key: 'mgmt', rules: [{ clauses: [{ attribute: 'groups', op: 'in' as const, values: ['g-mgmt'] }] }] },
      },
      flags: {
        f: {
          key: 'f', enabled: true, variations: [true, false], offVariation: 1, fallthrough: { variation: 1 },
          rules: [{ id: 'rings', serve: { variation: 0 }, rings: { segments: ['core', 'mgmt'], stage: 0 },
            clauses: [{ attribute: 'key', op: 'inSegment' as const, values: ['core'] }] }],
        },
      },
    };
    expect(new Evaluator(ruleset as never).evaluate('f', entraContext({ oid: 'a', groups: ['G-CORE'] })).value).toBeTrue();
    expect(new Evaluator(ruleset as never).evaluate('f', entraContext({ oid: 'b', groups: ['g-mgmt'] })).value).toBeFalse();
  });
});
