/*
 * Public API Surface of @ensure/bug-reporter
 */
export { withBugReporter } from './lib/provide';
export { BugReporter, type Draft } from './lib/bug-reporter.service';
export {
  BUG_REPORTER_OPTIONS, BUG_REPORT_CONTEXT, ATTR as BUG_REPORTER_ATTRIBUTES,
  type BugReporterOptions, type BugReportContribution, type BugReportContextProvider, type TextMode,
} from './lib/options';
export type { BugReportPayload, SubmitResult } from './lib/payload';
export type { Shape, Tool, Point } from './lib/annotate/shapes';
export { scrambleText } from './lib/scramble';
