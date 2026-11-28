import { InjectionToken } from '@angular/core';

/** How text in the screenshot is treated before it leaves the browser. */
export type TextMode = 'scramble-all' | 'scramble-marked' | 'visible';

export interface BugReporterOptions {
  /** Show the floating launcher button. Default true. */
  launcher?: boolean;
  /** Launcher corner. Default 'bottom-right'. */
  position?: 'bottom-right' | 'bottom-left';
  /** Keyboard shortcut, e.g. 'ctrl+shift+b' (ctrl also matches cmd on macOS). Null disables it. */
  shortcut?: string | null;
  /** Sent as X-Ensure-Key when the server requires an ingest key. */
  apiKey?: string;
  /** Override the ingest URL. Default `${ENSURE_CONFIG.endpoint}/bug-reports/reports`. */
  endpoint?: string;
  /**
   * Whether the screenshot starts switched on. The reporter can switch it off (or on) in the dialog.
   * Default true. When false, nothing is captured until the reporter asks for a screenshot.
   */
  screenshot?: boolean;
  /** Set false to remove screenshots entirely (no capture, no toggle, no annotation tools). Default true. */
  allowScreenshot?: boolean;
  /** Starting text mode. Default 'scramble-all' (safe for production). */
  textMode?: TextMode;
  /** Modes the reporter may switch to in the dialog. Default all three. */
  allowedTextModes?: TextMode[];
  /** Images and videos in the screenshot: keep, blur or hide. Default 'blur' when scrambling everything, else 'keep'. */
  images?: 'keep' | 'blur' | 'hide';
  /** Capture only what is on screen (default) or the whole page. */
  area?: 'viewport' | 'page';
  /** Max pixel ratio for the screenshot. Default min(devicePixelRatio, 2). */
  maxScale?: number;
  /** Extra CSS selectors, merged with ENSURE_CONFIG.redaction.selectors. */
  selectors?: { redact?: string[]; scramble?: string[]; keep?: string[] };
  /** Returns a stable, non-PII id for the current user (e.g. a hash). */
  reporterId?: () => string | undefined | null;
  /** Labels for the "what kind" picker. */
  kinds?: { value: string; label: string }[];
  /** Accent colour for the launcher and buttons. */
  accent?: string;
}

export const BUG_REPORTER_OPTIONS = new InjectionToken<BugReporterOptions>('BUG_REPORTER_OPTIONS');

/** Extra data attached to every report. Other Ensure tools (flags, diagnostics) provide these. */
export interface BugReportContribution {
  flags?: Record<string, unknown>;
  context?: Record<string, unknown>;
  /** Any other key (e.g. `experiments` from @ensure/flags) is added to the report context under that key. */
  [key: string]: Record<string, unknown> | undefined;
}
export type BugReportContextProvider = () => BugReportContribution | Promise<BugReportContribution> | null | undefined;

/** Multi provider: `{ provide: BUG_REPORT_CONTEXT, multi: true, useFactory: () => () => ({ flags }) }`. */
export const BUG_REPORT_CONTEXT = new InjectionToken<BugReportContextProvider[]>('BUG_REPORT_CONTEXT');

export const DEFAULT_KINDS = [
  { value: 'bug', label: 'Something broke' },
  { value: 'visual', label: 'Looks wrong' },
  { value: 'idea', label: 'Idea' },
];

export const TEXT_MODE_LABELS: Record<TextMode, string> = {
  'scramble-all': 'Scrambled',
  'scramble-marked': 'Marked only',
  visible: 'Visible',
};

/** Attributes the app can put on elements. */
export const ATTR = {
  ignore: 'data-ensure-ignore',
  redact: 'data-ensure-redact',
  scramble: 'data-ensure-scramble',
  keep: 'data-ensure-keep',
} as const;
