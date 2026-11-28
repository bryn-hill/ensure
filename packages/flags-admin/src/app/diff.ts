export interface DiffLine { kind: 'same' | 'add' | 'del' | 'gap'; text: string }

/** Line diff (LCS) with `context` unchanged lines around each change. */
export function diffLines(before: string, after: string, context = 1): DiffLine[] {
  const a = before.split('\n');
  const b = after.split('\n');
  const n = a.length;
  const m = b.length;
  const lcs: number[][] = Array.from({ length: n + 1 }, () => new Array<number>(m + 1).fill(0));
  for (let i = n - 1; i >= 0; i--)
    for (let j = m - 1; j >= 0; j--) lcs[i][j] = a[i] === b[j] ? lcs[i + 1][j + 1] + 1 : Math.max(lcs[i + 1][j], lcs[i][j + 1]);
  const all: DiffLine[] = [];
  let i = 0;
  let j = 0;
  while (i < n || j < m) {
    if (i < n && j < m && a[i] === b[j]) {
      all.push({ kind: 'same', text: a[i] });
      i++;
      j++;
    } else if (i < n && (j >= m || lcs[i + 1][j] >= lcs[i][j + 1])) {
      all.push({ kind: 'del', text: a[i++] });
    } else {
      all.push({ kind: 'add', text: b[j++] });
    }
  }
  const keep = all.map(() => false);
  all.forEach((l, k) => {
    if (l.kind !== 'same') for (let d = -context; d <= context; d++) if (all[k + d]) keep[k + d] = true;
  });
  const out: DiffLine[] = [];
  all.forEach((l, k) => {
    if (keep[k]) out.push(l);
    else if (out.length && out[out.length - 1].kind !== 'gap') out.push({ kind: 'gap', text: '…' });
  });
  if (out.length && out[out.length - 1].kind === 'gap') out.pop();
  return out;
}

export function pretty(v: unknown): string {
  return JSON.stringify(v, null, 2) ?? '';
}
