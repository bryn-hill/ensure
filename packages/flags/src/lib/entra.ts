import { FlagContext } from './evaluation/models';

/** The ID token claims Entra ID sends (MSAL: `account.idTokenClaims`). Only the ones used here. */
export interface EntraClaims {
  oid?: string;
  sub?: string;
  tid?: string;
  name?: string;
  email?: string;
  preferred_username?: string;
  upn?: string;
  roles?: string[];
  groups?: string[];
  [claim: string]: unknown;
}

/**
 * Builds a flag context from an Entra ID sign-in, matching the .NET SDK's ClaimsFlagContextFactory:
 * the key is the object id (`oid`, the same in every app of the tenant), plus email, name, roles,
 * groups (object ids, lower-cased) and tenantId. Merge in your own attributes with `extra`.
 *
 * ```ts
 * const account = msal.instance.getActiveAccount();
 * await flags.identify(entraContext(account?.idTokenClaims, { country: 'GB' }));
 * ```
 *
 * Groups only arrive when the app registration's token configuration includes them, and Entra leaves them out
 * above 200 groups (overage). Values from the browser decide what someone sees, not what they may do:
 * keep authorization checks on the server.
 */
export function entraContext(claims: EntraClaims | null | undefined, extra: Record<string, unknown> = {}): FlagContext {
  if (!claims) return {};
  const key = claims.oid ?? claims.sub;
  if (!key) return {};
  const user: Record<string, unknown> = { key, anonymous: false };
  const email = claims.email ?? claims.preferred_username ?? claims.upn;
  if (email) user['email'] = email;
  if (claims.name) user['name'] = claims.name;
  if (claims.roles?.length) user['roles'] = [...new Set(claims.roles)];
  if (claims.groups?.length) user['groups'] = [...new Set(claims.groups.map((g) => g.toLowerCase()))];
  if (claims.tid) user['tenantId'] = claims.tid;
  return { user: { ...user, ...extra, key } } as FlagContext;
}
