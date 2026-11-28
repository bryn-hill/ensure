/** Enterview tokens (light theme), scoped to the panel's shadow root so the host app's CSS never leaks in or out. */
export const PANEL_STYLES = `
:host {
  --brand-primary: #0d1b3d;
  --brand-secondary: #23376d;
  --brand-accent: #a5c249;
  --on-brand: #ffffff;
  --action: #0d1b3d;
  --on-action: #ffffff;
  --surface-bg: #f7f9fc;
  --surface-card: #ffffff;
  --surface-subtle: #f3f4f9;
  --brand-soft: rgba(13, 27, 61, 0.06);
  --selected: rgba(13, 27, 61, 0.1);
  --text-primary: #1f2937;
  --text-secondary: #6b7280;
  --border-light: #e5e7eb;
  --border-strong: rgba(13, 27, 61, 0.2);
  --error: #e53e3e;
  --error-ink: #b91c1c;
  --error-soft: rgba(229, 62, 62, 0.1);
  --success-ink: #15803d;
  --warning: #d97706;
  --warning-ink: #b45309;
  --warning-soft: rgba(217, 119, 6, 0.12);
  --info: #2a62b8;
  --info-ink: #1e4f99;
  --info-soft: rgba(42, 98, 184, 0.1);
  --ai: #5b3fa6;
  --font: 'Inter', 'Roboto', system-ui, -apple-system, 'Segoe UI', sans-serif;
  --mono: 'Fira Code', 'SFMono-Regular', Consolas, 'Liberation Mono', Menlo, monospace;
  all: initial;
  font-family: var(--font);
  font-size: 13px;
  line-height: 20px;
  color: var(--text-primary);
}
* { box-sizing: border-box; }
button { font: inherit; color: inherit; cursor: pointer; }
button:focus-visible, input:focus-visible, select:focus-visible, summary:focus-visible {
  outline: 2px solid var(--brand-accent); outline-offset: 2px;
}
svg { width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.75; stroke-linecap: round; stroke-linejoin: round; flex: none; }
code, .mono { font-family: var(--mono); font-variant-numeric: tabular-nums; }

.launcher {
  position: fixed; right: 16px; bottom: 16px; z-index: 2147483000;
  display: inline-flex; align-items: center; gap: 8px; height: 36px; padding: 0 14px;
  border: 0; border-radius: 999px; background: var(--brand-primary); color: var(--on-brand);
  font-weight: 600; box-shadow: 0 12px 28px rgba(13, 27, 61, 0.18);
}
.launcher .dot { width: 8px; height: 8px; border-radius: 999px; background: var(--brand-accent); }
.launcher .dot.bad { background: #f87171; }

.drawer {
  position: fixed; left: 0; right: 0; bottom: 0; z-index: 2147483000;
  display: flex; flex-direction: column; background: var(--surface-card);
  border-top: 1px solid var(--border-strong); box-shadow: 0 -12px 28px rgba(13, 27, 61, 0.18);
}
.resize { position: absolute; top: -4px; left: 0; right: 0; height: 8px; cursor: ns-resize; }

.bar {
  display: flex; align-items: center; gap: 10px; min-height: 36px; padding: 0 8px 0 12px;
  background: var(--brand-primary); color: var(--on-brand); flex-wrap: wrap;
}
.bar .meta { opacity: 0.75; font-size: 12px; }
.bar .icon { width: 28px; height: 28px; display: grid; place-items: center; border: 0; border-radius: 6px; background: transparent; color: var(--on-brand); }
.bar .icon:hover { background: rgba(255, 255, 255, 0.12); }
.chip { border: 0; border-radius: 999px; padding: 2px 10px; background: rgba(255, 255, 255, 0.14); color: var(--on-brand); font-size: 12px; }

.tabs { display: flex; gap: 2px; padding: 0 8px; border-bottom: 1px solid var(--border-light); overflow-x: auto; flex: none; }
.tabs button { border: 0; background: transparent; padding: 9px 12px 7px; color: var(--text-secondary); border-bottom: 2px solid transparent; white-space: nowrap; }
.tabs button:hover { color: var(--text-primary); }
.tabs button.active { color: var(--text-primary); font-weight: 600; border-bottom-color: var(--brand-accent); }
.tabs button.alert { color: var(--error-ink); }

.body { flex: 1; min-height: 0; overflow: hidden; display: flex; }
.body > * { flex: 1; min-width: 0; }
.split { display: flex; min-height: 0; height: 100%; }
.list { width: 320px; flex: none; border-right: 1px solid var(--border-light); overflow-y: auto; }
.list.wide { width: 50%; min-width: 360px; }
.detail { flex: 1; min-width: 0; overflow-y: auto; padding: 14px 18px; display: flex; flex-direction: column; gap: 10px; }
.detail-head { display: flex; align-items: baseline; gap: 10px; flex-wrap: wrap; }
.pad { padding: 12px 16px; overflow-y: auto; height: 100%; }
.stack { display: flex; flex-direction: column; gap: 8px; }
.cols { display: flex; gap: 24px; flex-wrap: wrap; }
.cols > * { flex: 1 1 360px; min-width: 0; }
.grow { flex: 1; }
h2 { margin: 0; font-size: 15px; font-weight: 600; }

.section-title { font-size: 11px; font-weight: 700; letter-spacing: 0.04em; color: var(--text-secondary); padding: 4px 0; }
.list .section-title { padding: 8px 12px 4px; }
.sub { font-size: 12px; color: var(--text-secondary); }
.muted { color: var(--text-secondary); }
.empty { color: var(--text-secondary); padding: 16px; margin: 0; }
.note { margin: 0; font-size: 12px; color: var(--text-secondary); }
.ok-ink { color: var(--success-ink); }
.warn-ink { color: var(--warning-ink); }
.error-ink { color: var(--error-ink); }

.row { display: flex; flex-direction: column; width: 100%; text-align: left; padding: 8px 12px; border: 0; border-left: 3px solid transparent; border-bottom: 1px solid var(--surface-subtle); background: transparent; }
.row:hover { background: var(--brand-soft); }
.row.selected { background: var(--selected); border-left-color: var(--brand-accent); }
.row.quiet { opacity: 0.65; }
.row-main { display: flex; justify-content: space-between; gap: 8px; }
.row .label { font-weight: 500; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }

.btn { height: 26px; padding: 0 10px; font-size: 12px; border: 1px solid var(--border-light); border-radius: 8px; background: var(--surface-card); }
.btn:hover { background: var(--brand-soft); }
.btn.primary { background: var(--action); color: var(--on-action); border-color: var(--action); }
.link { border: 0; background: none; color: var(--info-ink); text-decoration: underline; padding: 0 4px; font-size: 12px; }

.waterfall { display: flex; flex-direction: column; gap: 2px; font-size: 12px; }
.wf-row { display: grid; grid-template-columns: minmax(180px, 34%) minmax(0, 1fr) 64px; gap: 10px; align-items: center; min-height: 20px; }
.wf-row.head { color: var(--text-secondary); }
.wf-row.err .wf-label { color: var(--error-ink); }
.wf-row.hinted .wf-label { color: var(--warning-ink); }
.wf-label { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.kind { display: inline-block; min-width: 30px; margin-right: 6px; font-size: 10px; font-weight: 700; color: var(--text-secondary); }
.scale { display: flex; justify-content: space-between; }
.track { position: relative; height: 12px; background: var(--surface-subtle); border-radius: 4px; }
.bar-fill { position: absolute; top: 0; height: 12px; border-radius: 4px; min-width: 2px; }
.bar-fill.pending { opacity: 0.5; }
.k-browser-http.bar-fill { background: var(--info); }
.k-http-server.bar-fill { background: var(--brand-primary); }
.k-http-client.bar-fill { background: var(--ai); }
.k-db.bar-fill { background: var(--success-ink); }
.k-internal.bar-fill { background: var(--text-secondary); }
.wf-row.hinted .bar-fill { background: var(--warning); }
.wf-row.err .bar-fill { background: var(--error); }
.num { text-align: right; }

.hint { display: flex; gap: 8px; align-items: center; padding: 8px 12px; border-radius: 8px; font-size: 13px; }
.hint-warning { background: var(--warning-soft); color: var(--warning-ink); }
.hint-error { background: var(--error-soft); color: var(--error-ink); }
.hint-info { background: var(--info-soft); color: var(--info-ink); }

.code { margin: 0; border: 1px solid var(--border-light); border-radius: 8px; background: var(--surface-subtle); padding: 8px 12px; font-family: var(--mono); font-size: 12px; line-height: 18px; white-space: pre-wrap; word-break: break-word; overflow: auto; }
.code.small { max-height: 260px; }
.lv-debug { color: var(--text-secondary); }
.lv-info { color: var(--info-ink); }
.lv-warn { color: var(--warning-ink); }
.lv-error { color: var(--error-ink); font-weight: 600; }

.net-row { display: grid; grid-template-columns: 60px minmax(0, 1fr) 52px 64px 64px; gap: 8px; width: 100%; padding: 5px 12px; border: 0; border-bottom: 1px solid var(--surface-subtle); background: transparent; text-align: left; font-size: 12px; align-items: center; }
.net-row.head { color: var(--text-secondary); position: sticky; top: 0; background: var(--surface-card); }
button.net-row:hover { background: var(--brand-soft); }
.net-row.selected { background: var(--selected); }
.net-row.err { color: var(--error-ink); }
.ellipsis { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.kv { display: grid; grid-template-columns: max-content minmax(0, 1fr); gap: 2px 12px; margin: 0; font-size: 12px; }
.kv dt { color: var(--text-secondary); }
.kv dd { margin: 0; word-break: break-all; }

.filters { display: flex; gap: 12px; align-items: end; flex-wrap: wrap; margin-bottom: 8px; }
label { display: flex; flex-direction: column; gap: 2px; font-size: 12px; color: var(--text-secondary); }
input, select { height: 28px; padding: 0 8px; border: 1px solid var(--border-light); border-radius: 8px; font: inherit; color: var(--text-primary); background: var(--surface-card); }
.logs { max-height: none; height: calc(100% - 48px); }
.log-line { display: flex; gap: 8px; }
.log-line .side { color: var(--text-secondary); width: 18px; flex: none; }
.log-line .cat { color: var(--text-secondary); max-width: 220px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: none; }
.log-line .msg { flex: 1; min-width: 0; }

.card { border: 1px solid var(--border-light); border-radius: 12px; padding: 10px 12px; background: var(--surface-card); }
.error-card summary { display: flex; gap: 8px; align-items: center; cursor: pointer; list-style: none; }
.error-card .msg { font-weight: 500; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.error-card[open] .msg { white-space: normal; }
.pill { display: inline-flex; align-items: center; padding: 0 8px; border-radius: 999px; font-size: 11px; font-weight: 600; background: var(--brand-soft); color: var(--text-secondary); white-space: nowrap; }
.pill.error { background: var(--error-soft); color: var(--error-ink); }
.launcher .pill.error { background: #f87171; color: var(--brand-primary); }
.launcher .pill.persona { background: rgba(255, 255, 255, 0.16); color: var(--on-brand); }

.row-head { display: flex; gap: 8px; align-items: center; }
.persona { display: flex; flex-direction: column; align-items: flex-start; text-align: left; padding: 8px 12px; border: 1px solid var(--border-light); border-radius: 6px; background: transparent; }
.persona:hover:not([disabled]) { background: var(--brand-soft); }
.persona.active { border: 2px solid var(--brand-accent); background: rgba(165, 194, 73, 0.16); }
.persona[disabled] { opacity: 0.55; cursor: not-allowed; }
.checks { display: flex; flex-direction: column; gap: 4px; }
.check { display: flex; flex-direction: column; font-family: var(--mono); font-size: 12px; }
.flag-row { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1fr) auto auto; gap: 8px; align-items: center; padding: 4px 0; border-bottom: 1px solid var(--surface-subtle); }

@media (max-width: 720px) {
  .split { flex-direction: column; }
  .list, .list.wide { width: 100%; min-width: 0; max-height: 40%; border-right: 0; border-bottom: 1px solid var(--border-light); }
  .wf-row { grid-template-columns: minmax(120px, 40%) minmax(0, 1fr) 52px; }
}
@media (prefers-reduced-motion: reduce) { * { transition: none !important; } }
`;
