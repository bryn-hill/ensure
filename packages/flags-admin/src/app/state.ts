import { computed, inject, Injectable, signal } from '@angular/core';
import { AdminApi } from './api';
import { EnvironmentDto, Me, ProjectDto } from './models';

/** Signed-in user, the project list and the current project and environment. */
@Injectable({ providedIn: 'root' })
export class AppState {
  private readonly api = inject(AdminApi);

  readonly me = signal<Me | null>(null);
  readonly projects = signal<ProjectDto[]>([]);
  readonly projectKey = signal<string | null>(null);
  readonly envKey = signal<string | null>(null);
  readonly loading = signal(true);
  readonly toast = signal<{ kind: 'ok' | 'error'; text: string } | null>(null);

  readonly project = computed<ProjectDto | null>(() => this.projects().find((p) => p.key === this.projectKey()) ?? this.projects()[0] ?? null);
  readonly environments = computed<EnvironmentDto[]>(() => [...(this.project()?.environments ?? [])].sort((a, b) => a.sortOrder - b.sortOrder));
  readonly env = computed<EnvironmentDto | null>(() => this.environments().find((e) => e.key === this.envKey()) ?? this.environments()[0] ?? null);
  readonly canEdit = computed(() => this.me()?.role === 'Editor' || this.me()?.role === 'Owner');
  readonly isOwner = computed(() => this.me()?.role === 'Owner');

  private toastTimer: ReturnType<typeof setTimeout> | undefined;

  async load(): Promise<void> {
    this.loading.set(true);
    try {
      this.me.set(await this.api.me());
      await this.reloadProjects();
    } catch {
      this.me.set(null);
    } finally {
      this.loading.set(false);
    }
  }

  async reloadProjects(): Promise<void> {
    const projects = await this.api.projects();
    this.projects.set(projects);
    const saved = localStorageGet('ensure.flags-admin.project');
    if (!this.projectKey() || !projects.some((p) => p.key === this.projectKey()))
      this.projectKey.set(projects.find((p) => p.key === saved)?.key ?? projects[0]?.key ?? null);
    if (!this.envKey()) this.envKey.set(localStorageGet('ensure.flags-admin.env'));
  }

  selectProject(key: string): void {
    this.projectKey.set(key);
    localStorageSet('ensure.flags-admin.project', key);
  }

  selectEnv(key: string): void {
    this.envKey.set(key);
    localStorageSet('ensure.flags-admin.env', key);
  }

  notify(text: string, kind: 'ok' | 'error' = 'ok'): void {
    clearTimeout(this.toastTimer);
    this.toast.set({ kind, text });
    this.toastTimer = setTimeout(() => this.toast.set(null), kind === 'error' ? 7000 : 3500);
  }

  fail(e: unknown): void {
    this.notify(e instanceof Error ? e.message : String(e), 'error');
  }
}

function localStorageGet(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function localStorageSet(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    /* ignore */
  }
}
