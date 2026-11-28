import { ATTR, TextMode } from './options';

/** Small seeded PRNG so a report scrambles the same way every time it is re-rendered. */
export function seeded(seed: number) {
  let s = seed >>> 0 || 1;
  return () => {
    s ^= s << 13; s >>>= 0; s ^= s >>> 17; s ^= s << 5; s >>>= 0;
    return s / 4294967296;
  };
}

const LOWER = 'abcdefghijklmnopqrstuvwxyz';
const UPPER = LOWER.toUpperCase();

/**
 * Replaces letters with random letters of the same case and digits with random digits.
 * Spaces, punctuation and length stay, so layout and line breaks look the same.
 */
export function scrambleText(text: string, rnd: () => number): string {
  let out = '';
  for (const ch of text) {
    if (ch >= 'a' && ch <= 'z') out += LOWER[Math.floor(rnd() * 26)];
    else if (ch >= 'A' && ch <= 'Z') out += UPPER[Math.floor(rnd() * 26)];
    else if (ch >= '0' && ch <= '9') out += String(Math.floor(rnd() * 10));
    else if (/\p{L}/u.test(ch)) out += ch === ch.toUpperCase() ? UPPER[Math.floor(rnd() * 26)] : LOWER[Math.floor(rnd() * 26)];
    else out += ch;
  }
  return out;
}

export interface Selectors { redact: string[]; scramble: string[]; keep: string[] }

const MARK = 'data-ensure-cap';

/**
 * Tags matching elements in the live DOM with a temporary attribute (no visual change), so the
 * screenshot clone can be processed without re-running selectors on a detached tree.
 * Returns a cleanup function.
 */
export function markForCapture(root: ParentNode, selectors: Selectors): () => void {
  const tagged: Element[] = [];
  const tag = (sel: string[], value: string) => {
    if (!sel.length) return;
    root.querySelectorAll(sel.join(',')).forEach(el => {
      const prev = el.getAttribute(MARK);
      // redact wins over scramble wins over keep
      const rank = { r: 3, s: 2, k: 1 } as Record<string, number>;
      if (!prev || rank[value] > rank[prev]) { el.setAttribute(MARK, value); tagged.push(el); }
    });
  };
  tag(['input[type=password]', `[${ATTR.keep}]`, ...selectors.keep], 'k');
  tag([`[${ATTR.scramble}]`, ...selectors.scramble], 's');
  tag([`[${ATTR.redact}]`, ...selectors.redact], 'r');
  // Password fields are always masked: give them the redact mark explicitly.
  root.querySelectorAll('input[type=password]').forEach(el => { el.setAttribute(MARK, 'r'); tagged.push(el); });
  return () => tagged.forEach(el => el.removeAttribute(MARK));
}

export interface CloneOptions { mode: TextMode; images: 'keep' | 'blur' | 'hide'; seed: number }

/** Applies scrambling, masking and redaction to the cloned DOM before it is rendered. */
export function processClone(root: Node, opts: CloneOptions) {
  const rnd = seeded(opts.seed);

  const visit = (node: Node, scramble: boolean) => {
    if (node.nodeType === Node.TEXT_NODE) {
      if (scramble && node.nodeValue && node.nodeValue.trim()) node.nodeValue = scrambleText(node.nodeValue, rnd);
      return;
    }
    if (node.nodeType !== Node.ELEMENT_NODE) return;
    const el = node as HTMLElement;
    const mark = el.getAttribute(MARK);
    el.removeAttribute(MARK);

    if (mark === 'r') { redact(el); return; }

    let next = scramble;
    if (opts.mode === 'scramble-all') next = mark === 'k' ? false : (mark === 's' ? true : scramble);
    else if (opts.mode === 'scramble-marked') next = mark === 's' ? true : (mark === 'k' ? false : scramble);
    else next = mark === 's';

    const tag = el.tagName;
    // Typed values are masked in every mode except "visible", even outside marked areas.
    if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') { maskField(el, next || (opts.mode !== 'visible' && mark !== 'k'), rnd); return; }
    if ((tag === 'IMG' || tag === 'VIDEO' || tag === 'CANVAS' || tag === 'PICTURE') && mark !== 'k') treatImage(el, opts.images);
    if (el.isContentEditable || el.getAttribute('contenteditable') === 'true') next = next || opts.mode !== 'visible';
    for (const child of Array.from(el.childNodes)) visit(child, next);
  };

  visit(root, opts.mode === 'scramble-all');
}

function redact(el: HTMLElement) {
  const style = el.style;
  style.setProperty('background', '#1f2233', 'important');
  style.setProperty('color', 'transparent', 'important');
  style.setProperty('background-image', 'none', 'important');
  style.setProperty('border-radius', '3px');
  if (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') {
    el.setAttribute('value', '');
    (el as HTMLInputElement).value = '';
    el.setAttribute('placeholder', '');
  }
  for (const child of Array.from(el.childNodes)) {
    if (child.nodeType === Node.TEXT_NODE) child.nodeValue = (child.nodeValue ?? '').replace(/\S/g, ' ');
    else if (child.nodeType === Node.ELEMENT_NODE) (child as HTMLElement).style?.setProperty('visibility', 'hidden', 'important');
  }
}

function maskField(el: HTMLElement, scramble: boolean, rnd: () => number) {
  const input = el as HTMLInputElement;
  const type = (input.type || '').toLowerCase();
  if (['checkbox', 'radio', 'range', 'color', 'button', 'submit', 'reset'].includes(type)) return;
  const value = input.value ?? el.getAttribute('value') ?? '';
  const masked = scramble ? '•'.repeat(Math.min(value.length, 40)) : value;
  if (el.tagName === 'SELECT') {
    if (scramble) Array.from((el as HTMLSelectElement).options).forEach(o => (o.text = scrambleText(o.text, rnd)));
    return;
  }
  input.value = masked;
  el.setAttribute('value', masked);
  if (el.tagName === 'TEXTAREA') el.textContent = masked;
  const ph = el.getAttribute('placeholder');
  if (ph && scramble) el.setAttribute('placeholder', scrambleText(ph, rnd));
}

function treatImage(el: HTMLElement, how: 'keep' | 'blur' | 'hide') {
  if (how === 'blur') el.style.setProperty('filter', 'blur(10px)', 'important');
  if (how === 'hide') {
    el.style.setProperty('filter', 'brightness(0) invert(0.85)', 'important');
    el.style.setProperty('opacity', '0.6', 'important');
  }
}
