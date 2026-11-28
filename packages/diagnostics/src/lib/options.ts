import { EnvironmentProviders, InjectionToken, Provider, Signal, inject, makeEnvironmentProviders, provideEnvironmentInitializer } from '@angular/core';
import { ENSURE_REQUEST_DECORATORS, EnsureFeature } from '@ensure/core';
import { DiagnosticsHost } from './diagnostics-host';
import { EnsureIdentity } from './identity';

export type DiagnosticsTab = 'trace' | 'network' | 'logs' | 'errors' | 'identity' | 'flags' | 'env';

export interface DiagnosticsOptions {
  /**
   * 'auto' (default): the launcher shows in dev mode; in production the panel opens only after the hotkey is pressed
   * and the .NET side confirms access (it returns 404 to anyone without the Ensure.Access role).
   * true: always mount. false: never.
   */
  enabled?: boolean | 'auto';
  /** Toggle shortcut. Default 'ctrl+shift+d'. */
  hotkey?: string;
  /** Show the small launcher pill when the drawer is closed. Default true in dev mode. */
  launcher?: boolean;
  startOpen?: boolean;
  defaultTab?: DiagnosticsTab;
  /** How often the open panel polls the server for logs and trace detail, in ms. Default 2000. */
  pollMs?: number;
  /** Policies and roles the Identity tab checks for the current persona. */
  checks?: { policies?: string[]; roles?: string[] };
}

export const ENSURE_DIAGNOSTICS_OPTIONS = new InjectionToken<Required<Omit<DiagnosticsOptions, 'checks'>> & Pick<DiagnosticsOptions, 'checks'>>(
  'ENSURE_DIAGNOSTICS_OPTIONS',
);

/**
 * A flag as the Flags tab shows it. `EnsureFlags` from @ensure/flags already has this shape:
 * `{ provide: ENSURE_DIAGNOSTICS_FLAGS, useExisting: EnsureFlags }`. Any other flag system can supply an adapter.
 */
export interface DiagnosticsFlagView {
  key: string;
  value: unknown;
  variant?: string | number | null;
  source?: string;
  reason?: string;
}

export interface DiagnosticsFlagAdapter {
  flags: Signal<DiagnosticsFlagView[]>;
  override(key: string, value: unknown): void;
  clearOverride(key: string): void;
}

export const ENSURE_DIAGNOSTICS_FLAGS = new InjectionToken<DiagnosticsFlagAdapter>('ENSURE_DIAGNOSTICS_FLAGS');

function resolve(options: DiagnosticsOptions) {
  return {
    enabled: options.enabled ?? 'auto',
    hotkey: options.hotkey ?? 'ctrl+shift+d',
    launcher: options.launcher ?? true,
    startOpen: options.startOpen ?? false,
    defaultTab: options.defaultTab ?? 'trace',
    pollMs: options.pollMs ?? 2000,
    checks: options.checks,
  } as const;
}

function diagnosticsProviders(options: DiagnosticsOptions): (Provider | EnvironmentProviders)[] {
  return [
    { provide: ENSURE_DIAGNOSTICS_OPTIONS, useValue: resolve(options) },
    { provide: ENSURE_REQUEST_DECORATORS, multi: true, useFactory: () => inject(EnsureIdentity).decorator },
    provideEnvironmentInitializer(() => inject(DiagnosticsHost).start()),
  ];
}

/** Use with provideEnsure(config, withDiagnostics({ ... })). */
export function withDiagnostics(options: DiagnosticsOptions = {}): EnsureFeature {
  return { kind: 'diagnostics', providers: diagnosticsProviders(options) };
}

/** Standalone form, for apps that call provideEnsure() separately. */
export function provideEnsureDiagnostics(options: DiagnosticsOptions = {}): EnvironmentProviders {
  return makeEnvironmentProviders(diagnosticsProviders(options));
}
