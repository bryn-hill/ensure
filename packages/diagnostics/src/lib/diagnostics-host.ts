import {
  ApplicationRef,
  ComponentRef,
  EnvironmentInjector,
  Injectable,
  createComponent,
  inject,
  isDevMode,
  signal,
} from '@angular/core';
import { DiagnosticsApi } from './api';
import { ENSURE_DIAGNOSTICS_OPTIONS } from './options';
import { EnsureDiagnosticsPanel } from './panel.component';

export function matchesHotkey(event: KeyboardEvent, hotkey: string): boolean {
  const parts = hotkey.toLowerCase().split('+').map((p) => p.trim());
  const key = parts.at(-1);
  const want = (m: string) => parts.includes(m);
  return (
    event.key.toLowerCase() === key &&
    event.ctrlKey === (want('ctrl') || want('control')) &&
    event.shiftKey === want('shift') &&
    event.altKey === (want('alt') || want('option')) &&
    event.metaKey === (want('meta') || want('cmd'))
  );
}

/** Mounts the panel outside the app's own component tree, so it works with any root component. */
@Injectable({ providedIn: 'root' })
export class DiagnosticsHost {
  private readonly options = inject(ENSURE_DIAGNOSTICS_OPTIONS);
  private readonly appRef = inject(ApplicationRef);
  private readonly injector = inject(EnvironmentInjector);
  private readonly api = inject(DiagnosticsApi);
  private ref: ComponentRef<EnsureDiagnosticsPanel> | null = null;
  private started = false;

  /** True once the .NET side has confirmed access (or in dev mode). */
  readonly available = signal(false);

  start(): void {
    if (this.started || typeof document === 'undefined' || this.options.enabled === false) return;
    this.started = true;

    document.addEventListener('keydown', (event) => {
      if (!matchesHotkey(event, this.options.hotkey)) return;
      event.preventDefault();
      if (this.ref) this.ref.instance.toggle();
      else this.probeThenMount(true);
    });

    const always = this.options.enabled === true || (this.options.enabled === 'auto' && isDevMode());
    if (always) {
      // Wait for bootstrap so the panel lands after the app's root component.
      queueMicrotask(() => this.mount(this.options.startOpen));
    }
  }

  open(): void {
    if (this.ref) this.ref.instance.open.set(true);
    else this.probeThenMount(true);
  }

  close(): void {
    this.ref?.instance.open.set(false);
  }

  private probeThenMount(open: boolean): void {
    // In production the backend answers 404 unless the signed-in user holds Ensure.Access.
    this.api.info().subscribe({
      next: () => this.mount(open),
      error: () => undefined,
    });
  }

  private mount(open: boolean): void {
    if (this.ref) return;
    this.available.set(true);
    this.ref = createComponent(EnsureDiagnosticsPanel, { environmentInjector: this.injector });
    this.ref.instance.open.set(open);
    this.appRef.attachView(this.ref.hostView);
    document.body.appendChild(this.ref.location.nativeElement);
  }

  /** Removes the panel (tests, or apps that want to unmount on logout). */
  destroy(): void {
    if (!this.ref) return;
    this.appRef.detachView(this.ref.hostView);
    this.ref.destroy();
    this.ref = null;
  }
}
