import { Injectable, inject } from '@angular/core';
import { ENSURE_CONFIG } from './config';

const DEFAULT_HEADERS = ['authorization', 'cookie', 'set-cookie', 'proxy-authorization', 'x-api-key', 'x-functions-key'];
const DEFAULT_KEYS = [
  'password',
  'passwd',
  'secret',
  'token',
  'apikey',
  'api_key',
  'api-key',
  'connectionstring',
  'clientsecret',
  'privatekey',
  'credential',
  'cardnumber',
  'cvv',
];

export const MASK = '[redacted]';

function luhnValid(candidate: string): boolean {
  const digits = candidate.replace(/\D/g, '');
  if (digits.length < 13 || digits.length > 19) return false;
  let sum = 0;
  for (let i = 0; i < digits.length; i++) {
    let d = Number(digits[digits.length - 1 - i]);
    if (i % 2 === 1) {
      d *= 2;
      if (d > 9) d -= 9;
    }
    sum += d;
  }
  return sum % 10 === 0;
}

/** Scrubs secrets and personal data from anything Ensure captures, before it is shown, stored or sent. */
@Injectable({ providedIn: 'root' })
export class EnsureRedactor {
  private readonly config = inject(ENSURE_CONFIG, { optional: true });
  private readonly headers = new Set([...DEFAULT_HEADERS, ...(this.config?.redaction?.headers ?? []).map((h) => h.toLowerCase())]);
  private readonly keys = [...DEFAULT_KEYS, ...(this.config?.redaction?.keys ?? []).map((k) => k.toLowerCase())];
  private readonly patterns = this.config?.redaction?.patterns ?? [];

  redactText(text: string): string {
    if (!text) return text;
    let result = text
      .replace(/Bearer\s+[A-Za-z0-9\-._~+/]+=*/gi, `Bearer ${MASK}`)
      .replace(/\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]*/g, MASK)
      .replace(/[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g, '[email]')
      .replace(/\b(?:\d[ -]?){12,18}\d\b/g, (m) => (luhnValid(m) ? '[card]' : m))
      .replace(
        /(\b(?:password|pwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret)\b\s*[=:]\s*)[^\s;&,"]+/gi,
        `$1${MASK}`,
      );
    for (const p of this.patterns) {
      const regex = p.regex.global ? p.regex : new RegExp(p.regex.source, p.regex.flags + 'g');
      result = result.replace(regex, p.replacement ?? MASK);
    }
    return result;
  }

  isSensitiveKey(key: string): boolean {
    const k = key.toLowerCase().replace(/[:._]/g, '');
    return this.keys.some((fragment) => k.includes(fragment.replace(/[:._]/g, '')));
  }

  redactHeaders(headers: Record<string, string>): Record<string, string> {
    const result: Record<string, string> = {};
    for (const [key, value] of Object.entries(headers)) {
      result[key] = this.headers.has(key.toLowerCase()) || this.isSensitiveKey(key) ? MASK : this.redactText(value);
    }
    return result;
  }

  /** Deep copy with sensitive keys masked and every string scrubbed. Cycles become '[circular]'. */
  redactJson<T>(value: T): T {
    const seen = new WeakSet<object>();
    const walk = (v: unknown, key?: string): unknown => {
      if (key !== undefined && this.isSensitiveKey(key)) return MASK;
      if (typeof v === 'string') return this.redactText(v);
      if (v === null || typeof v !== 'object') return v;
      if (seen.has(v as object)) return '[circular]';
      seen.add(v as object);
      if (Array.isArray(v)) return v.map((item) => walk(item));
      if (v instanceof Date) return v.toISOString();
      const out: Record<string, unknown> = {};
      for (const [k, child] of Object.entries(v as Record<string, unknown>)) out[k] = walk(child, k);
      return out;
    };
    return walk(value) as T;
  }
}
