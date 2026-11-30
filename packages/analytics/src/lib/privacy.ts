/**
 * What the browser side does to keep personal information (POPIA / GDPR) out of analytics:
 * it never reads text, input values, titles or query strings. Routes are templates, elements are
 * described by tag and stable attributes only. The .NET side checks all of this again.
 */

const GUID = /^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$/i;
const DIGIT_RUN = /\d{3,}/;

function looksLikeValue(segment: string): boolean {
  return (
    segment.includes('@') ||
    GUID.test(segment) ||
    DIGIT_RUN.test(segment) ||
    segment.length > 32 ||
    (segment.length >= 16 && /^[A-Za-z0-9_\-=+]+$/.test(segment) && /\d/.test(segment))
  );
}

/** '/orders/8f0c…/lines/42?tab=x#y' -> '/orders/:id/lines/:id'. */
export function normalizeRoute(url: string): string {
  let path = url.split(/[?#]/)[0] ?? '/';
  try {
    if (/^https?:\/\//i.test(path)) path = new URL(path).pathname;
  } catch {
    /* keep as is */
  }
  const segments = path
    .split('/')
    .filter(Boolean)
    .map((s) => {
      let decoded = s;
      try {
        decoded = decodeURIComponent(s);
      } catch {
        /* keep raw */
      }
      if (decoded.startsWith(':')) return decoded;
      return looksLikeValue(decoded) ? ':id' : decoded.toLowerCase();
    })
    .slice(0, 20);
  return '/' + segments.join('/');
}

const ANCHOR_ATTRS = ['data-ensure-feature', 'data-ensure-track', 'data-testid', 'data-test', 'data-cy'];
const SAFE_VALUE = /^[A-Za-z0-9._:\- ]{1,80}$/;

function stableId(id: string): boolean {
  // Generated ids (mat-input-3, cdk-overlay-12, row-1234) change between renders or hold data.
  return SAFE_VALUE.test(id) && !/\d/.test(id) && !id.startsWith('ng-');
}

function cssEscape(value: string): string {
  return typeof CSS !== 'undefined' && CSS.escape ? CSS.escape(value) : value.replace(/["\\]/g, '\\$&');
}

/**
 * A CSS selector for an element built only from tag names, stable attributes and positions among
 * siblings. It stops at the nearest ancestor with a stable anchor (feature tag, test id, id).
 * Never includes text, classes, or attribute values that could hold data.
 */
export function elementKey(el: Element, maxDepth = 6): string {
  const parts: string[] = [];
  let current: Element | null = el;
  for (let depth = 0; current && depth < maxDepth; depth++) {
    const tag = current.tagName.toLowerCase();
    if (tag === 'body' || tag === 'html') break;
    const anchorAttr = ANCHOR_ATTRS.find((a) => {
      const v = current!.getAttribute(a);
      return v !== null && SAFE_VALUE.test(v) && !/\d{3,}/.test(v) && !v.includes('@');
    });
    if (anchorAttr) {
      parts.unshift(`${tag}[${anchorAttr}="${current.getAttribute(anchorAttr)!}"]`); // SAFE_VALUE has no quotes or backslashes
      break;
    }
    if (current.id && stableId(current.id)) {
      parts.unshift(`#${cssEscape(current.id)}`);
      break;
    }
    const parent: Element | null = current.parentElement;
    let part = tag;
    if (parent) {
      const sameTag = Array.from(parent.children).filter((c) => c.tagName === current!.tagName);
      if (sameTag.length > 1) part += `:nth-of-type(${sameTag.indexOf(current) + 1})`;
    }
    parts.unshift(part);
    current = parent;
  }
  return parts.join(' > ');
}

/** Keys and names: identifiers only. Anything holding an email or a long number is refused. */
export function cleanKey(key: string | null | undefined): string | null {
  if (!key) return null;
  const k = key.trim();
  if (!k || k.includes('@') || DIGIT_RUN.test(k)) return null;
  return k.replace(/[^A-Za-z0-9._:/\- ]/g, '-').slice(0, 100);
}
