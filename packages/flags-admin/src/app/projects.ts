import { Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { AdminApi } from './api';
import { EnvironmentDto, ProjectDto } from './models';
import { AppState } from './state';
import { ago } from './util';

interface NewProject {
  name: string; key: string; envs: string; copyFrom: string; copySegments: boolean; copyFlags: boolean;
}

/** Every app in one place: what each project holds, and where to create, rename and reuse. */
@Component({
  selector: 'ef-projects',
  imports: [FormsModule],
  template: `
    <div class="page">
      <div class="page-head">
        <h1>Projects</h1>
        <span class="muted">One project per app. Each has its own flags, segments, environments and SDK keys.</span>
        <span class="spacer"></span>
        @if (state.projects().length > 6) { <input [ngModel]="filter()" (ngModelChange)="filter.set($event)" placeholder="Filter projects" aria-label="Filter projects" style="width: 200px"> }
        <button class="primary" (click)="startNew()" [disabled]="!state.canEdit()">+ New project</button>
      </div>

      @if (draft; as n) {
        <form class="card new" (submit)="create($event)">
          <div class="label">New project</div>
          <div class="grid2">
            <label class="field">Name <input name="name" [(ngModel)]="n.name" (ngModelChange)="suggestKey()" required placeholder="Recruitment portal"></label>
            <label class="field">Key <input name="key" class="mono" [(ngModel)]="n.key" (ngModelChange)="keyTouched = true" required pattern="[a-z0-9][a-z0-9._-]*"></label>
          </div>
          <label class="field">Environments <input name="envs" class="mono" [(ngModel)]="n.envs" placeholder="development, staging, production"></label>
          <div class="grid2">
            <label class="field">Start from
              <select name="copyFrom" [(ngModel)]="n.copyFrom">
                <option value="">An empty project</option>
                @for (p of state.projects(); track p.key) { <option [value]="p.key">A copy of {{ p.name }}</option> }
              </select>
            </label>
            @if (n.copyFrom) {
              <div class="stack copy-opts">
                <label class="check"><input type="checkbox" name="copySegments" [(ngModel)]="n.copySegments"> Its segments (Entra groups and people)</label>
                <label class="check"><input type="checkbox" name="copyFlags" [(ngModel)]="n.copyFlags"> Its flags, switched off, without rules</label>
              </div>
            }
          </div>
          <p class="muted" style="margin: 0">Production (or prod) needs a comment on every change. SDK keys are made per environment under Keys &amp; tokens.</p>
          @if (error()) { <div class="error-text">{{ error() }}</div> }
          <div class="row"><span class="spacer"></span>
            <button type="button" (click)="draft = null">Cancel</button>
            <button class="primary" [disabled]="busy() || !n.name.trim() || !n.key.trim()">Create project</button>
          </div>
        </form>
      }

      <div class="grid">
        @for (p of shown(); track p.key) {
          <article class="card project" [class.current]="p.key === state.project()?.key">
            <div class="row">
              @if (renaming === p.key) {
                <input [(ngModel)]="renameText" (keydown.enter)="rename(p)" (keydown.escape)="renaming = null" aria-label="Project name" style="flex: 1" autofocus>
                <button class="primary" (click)="rename(p)">Save</button>
              } @else {
                <h2>{{ p.name }}</h2>
                <span class="key muted">{{ p.key }}</span>
                <span class="spacer"></span>
                @if (p.key === state.project()?.key) { <span class="pill pink">Current</span> }
              }
            </div>
            <div class="stats">
              <div><b>{{ p.stats?.flags ?? '–' }}</b><span class="muted">flags</span></div>
              <div><b>{{ p.stats?.segments ?? '–' }}</b><span class="muted">segments</span></div>
              <div><b [class.ok]="!!p.stats?.runningExperiments">{{ p.stats?.runningExperiments ?? '–' }}</b><span class="muted">experiments running</span></div>
            </div>
            <div class="envs">
              @for (e of sorted(p.environments); track e.key) {
                <span class="chip" [title]="e.connectedSdks + ' SDKs connected now'">
                  <span [style.color]="e.connectedSdks ? 'var(--green)' : 'var(--comment)'" aria-hidden="true">●</span>
                  {{ e.name }}@if (e.requiresComment) { <span class="muted" title="Changes need a comment"> ✎</span> }
                </span>
              }
            </div>
            <div class="muted" style="font-size: 12px">
              Last change {{ ago(p.stats?.lastChangeAt) }}{{ p.stats?.lastChangeBy ? ' by ' + p.stats?.lastChangeBy : '' }}
            </div>

            @if (editing === p.key) {
              <div class="stack env-edit">
                <div class="label">Environments</div>
                @for (e of sorted(p.environments); track e.key) {
                  <div class="row">
                    <code class="key" style="min-width: 96px">{{ e.key }}</code>
                    <input [ngModel]="e.name" (change)="updateEnv(p, e, $any($event.target).value, e.requiresComment)" [attr.aria-label]="'Name of ' + e.key" style="flex: 1">
                    <label class="check"><input type="checkbox" [ngModel]="e.requiresComment" (ngModelChange)="updateEnv(p, e, e.name, $event)"> Needs a comment</label>
                  </div>
                }
                <div class="row">
                  <input [(ngModel)]="newEnvKey" placeholder="new environment key, e.g. qa" class="mono" style="flex: 1" aria-label="New environment key">
                  <button (click)="addEnv(p)" [disabled]="!newEnvKey.trim()">Add environment</button>
                </div>
              </div>
            }

            <div class="row actions">
              <button class="primary" (click)="open(p)">Open flags</button>
              <button class="ghost" (click)="openPage(p, '/segments')">Segments</button>
              <span class="spacer"></span>
              @if (state.canEdit()) {
                <button class="ghost" (click)="renaming = p.key; renameText = p.name">Rename</button>
                <button class="ghost" (click)="editing = editing === p.key ? null : p.key">{{ editing === p.key ? 'Done' : 'Environments' }}</button>
              }
            </div>
          </article>
        } @empty {
          <div class="card empty">No projects match.</div>
        }
      </div>

      <section class="card tips">
        <div class="label">Reusing groups across projects</div>
        <div class="muted">Segments belong to one project, so each app can shape its own audiences. To share the same Entra groups
          (core stakeholders, management, recruiters…), start a new project as a copy of another, or open a segment and use
          <i>Copy to</i>. Copies are independent from then on.</div>
      </section>
    </div>
  `,
  styles: `
    .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(320px, 1fr)); gap: 16px; }
    .project { gap: 10px; }
    .project.current { border-left: 2px solid var(--pink); }
    .project h2 { margin: 0; font-size: 17px; }
    .stats { display: flex; gap: 20px; }
    .stats div { display: flex; flex-direction: column; }
    .stats b { font-size: 20px; font-weight: 600; }
    .stats .muted { font-size: 12px; }
    .envs { display: flex; gap: 6px; flex-wrap: wrap; }
    .actions { border-top: 1px solid var(--selection); padding-top: 10px; margin-top: auto; }
    .env-edit { background: var(--bg); padding: 10px; border-radius: 4px; }
    .new { margin-bottom: 16px; max-width: 760px; }
    .copy-opts { justify-content: flex-end; padding-bottom: 4px; }
    .tips { margin-top: 16px; max-width: 760px; }
  `,
})
export class ProjectsPage implements OnInit {
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  private readonly router = inject(Router);
  protected readonly ago = ago;
  protected readonly filter = signal('');
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal(false);
  protected draft: NewProject | null = null;
  protected keyTouched = false;
  protected renaming: string | null = null;
  protected renameText = '';
  protected editing: string | null = null;
  protected newEnvKey = '';

  protected readonly shown = computed(() => {
    const f = this.filter().trim().toLowerCase();
    return this.state.projects().filter((p) => !f || p.name.toLowerCase().includes(f) || p.key.includes(f));
  });

  ngOnInit(): void {
    void this.state.reloadProjects(); // fresh counts
  }

  protected sorted(envs: EnvironmentDto[]): EnvironmentDto[] {
    return [...envs].sort((a, b) => a.sortOrder - b.sortOrder);
  }

  protected startNew(): void {
    this.keyTouched = false;
    this.error.set(null);
    this.draft = { name: '', key: '', envs: 'development, staging, production', copyFrom: '', copySegments: true, copyFlags: false };
  }

  protected suggestKey(): void {
    if (this.draft && !this.keyTouched) this.draft.key = this.draft.name.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  }

  protected async create(e: Event): Promise<void> {
    e.preventDefault();
    const n = this.draft!;
    this.busy.set(true);
    this.error.set(null);
    try {
      const environments = n.envs.split(/[,\s]+/).map((s) => s.trim().toLowerCase()).filter(Boolean);
      const p = await this.api.createProject({
        key: n.key.trim(), name: n.name.trim(), environments,
        copyFrom: n.copyFrom || null, copySegments: !!n.copyFrom && n.copySegments, copyFlags: !!n.copyFrom && n.copyFlags,
      });
      await this.state.reloadProjects();
      this.draft = null;
      this.state.notify(`Created ${p.name}. Make SDK keys under Keys & tokens to connect your app.`);
    } catch (err) {
      this.error.set(err instanceof Error ? err.message : String(err));
    } finally {
      this.busy.set(false);
    }
  }

  protected async rename(p: ProjectDto): Promise<void> {
    if (!this.renameText.trim() || this.renameText.trim() === p.name) { this.renaming = null; return; }
    try {
      await this.api.renameProject(p.key, this.renameText.trim());
      this.renaming = null;
      await this.state.reloadProjects();
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected async updateEnv(p: ProjectDto, e: EnvironmentDto, name: string, requiresComment: boolean): Promise<void> {
    if (!name.trim()) return;
    try {
      await this.api.updateEnvironment(p.key, e.key, name.trim(), requiresComment);
      await this.state.reloadProjects();
    } catch (err) {
      this.state.fail(err);
    }
  }

  protected async addEnv(p: ProjectDto): Promise<void> {
    const key = this.newEnvKey.trim().toLowerCase();
    try {
      await this.api.createEnvironment(p.key, key, key.charAt(0).toUpperCase() + key.slice(1), key === 'production' || key === 'prod');
      this.newEnvKey = '';
      await this.state.reloadProjects();
    } catch (err) {
      this.state.fail(err);
    }
  }

  protected open(p: ProjectDto): void {
    this.openPage(p, '/flags');
  }

  protected openPage(p: ProjectDto, path: string): void {
    this.state.selectProject(p.key);
    void this.router.navigateByUrl(path);
  }
}
