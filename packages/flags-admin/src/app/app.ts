import { Component, effect, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AdminApi } from './api';
import { AppState } from './state';

@Component({
  selector: 'ef-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, FormsModule],
  template: `
    @if (state.loading()) {
      <div class="empty">Loading…</div>
    } @else if (!state.me()) {
      <main class="login">
        <form class="card" (submit)="signIn($event)">
          <div class="row"><span class="logo">⚑</span><h1>Ensure Flags</h1></div>
          <p class="muted">Paste an access token (<code>ens_…</code>). Owners create them under Keys &amp; tokens; the first one comes
            from the <code>Ensure:Flags:BootstrapToken</code> setting.</p>
          <label class="field">Access token
            <input name="token" type="password" autocomplete="off" [(ngModel)]="tokenInput" placeholder="ens_…" required autofocus>
          </label>
          @if (loginError()) { <div class="error-text">{{ loginError() }}</div> }
          <button class="primary" type="submit" [disabled]="!tokenInput.trim()">Sign in</button>
        </form>
      </main>
    } @else {
      <div class="shell">
        <nav class="side" aria-label="Main">
          <div class="brand"><span class="logo">⚑</span> Ensure Flags</div>
          @if (state.project()) {
            <label class="proj-switch">
              <span class="muted">Project</span>
              <select aria-label="Project" [ngModel]="state.project()!.key" (ngModelChange)="state.selectProject($event)">
                @for (p of state.projects(); track p.key) { <option [value]="p.key">{{ p.name }}</option> }
              </select>
            </label>
          }
          <a routerLink="/projects" routerLinkActive="active">All projects <span class="count">{{ state.projects().length }}</span></a>
          <div class="sep"></div>
          <a routerLink="/flags" routerLinkActive="active">Flags</a>
          <a routerLink="/segments" routerLinkActive="active">Segments</a>
          <a routerLink="/experiments" routerLinkActive="active">Experiments</a>
          <a routerLink="/audit" routerLinkActive="active">Audit log</a>
          <a routerLink="/keys" routerLinkActive="active">Keys &amp; tokens</a>
          <div class="me">
            <div>{{ state.me()!.name }}</div>
            <div class="row"><span class="pill">{{ state.me()!.role }}</span>
              @if (api.token()) { <button class="ghost" (click)="signOut()">Sign out</button> }</div>
          </div>
        </nav>
        <div class="content">
          @if (state.project()) {
            <router-outlet />
          } @else {
            <div class="page">
              <h1>Create your first project</h1>
              <form class="card" (submit)="createProject($event)" style="max-width: 420px">
                <label class="field">Name <input name="name" [(ngModel)]="newProjectName" required></label>
                <label class="field">Key <input name="key" [(ngModel)]="newProjectKey" pattern="[a-z0-9][a-z0-9-]*" required></label>
                <p class="muted">Gets Development, Staging and Production environments. Production changes need a comment.</p>
                <button class="primary" [disabled]="!state.canEdit()">Create project</button>
              </form>
            </div>
          }
        </div>
      </div>
    }
    @if (state.toast(); as t) {
      <div class="toast" [class.error]="t.kind === 'error'" role="status">{{ t.text }}</div>
    }
  `,
  styles: `
    .login { min-height: 100vh; display: grid; place-items: center; padding: 16px; }
    .login form { width: min(420px, 100%); gap: 14px; padding: 24px; }
    .logo { color: var(--pink); font-size: 18px; }
    .shell { display: flex; min-height: 100vh; }
    .side { width: 208px; flex: none; background: var(--bg-darker); padding: 16px 12px; display: flex; flex-direction: column; gap: 2px; position: sticky; top: 0; height: 100vh; }
    .brand { font-weight: 600; padding: 0 8px 12px; display: flex; gap: 8px; align-items: center; }
    .proj-switch { display: flex; flex-direction: column; gap: 4px; margin: 0 8px 8px; font-size: 12px; }
    .proj-switch select { font-size: 14px; }
    .count { float: right; color: var(--comment); font-size: 12px; }
    .sep { height: 1px; background: var(--selection); margin: 8px; }
    .side a { color: var(--fg); padding: 6px 8px; border-radius: 2px; border-left: 2px solid transparent; }
    .side a:hover { background: var(--bg-dark); text-decoration: none; }
    .side a.active { background: var(--bg-dark); border-left-color: var(--pink); }
    .me { margin-top: auto; padding: 8px; font-size: 12px; display: flex; flex-direction: column; gap: 4px; }
    .content { flex: 1; min-width: 0; }
    .toast { position: fixed; bottom: 16px; right: 16px; max-width: 420px; background: var(--selection); border-left: 3px solid var(--green); padding: 10px 14px; border-radius: 4px; box-shadow: 0 6px 24px #0008; }
    .toast.error { border-left-color: var(--red); }
    @media (max-width: 720px) {
      .shell { flex-direction: column; }
      .side { width: auto; height: auto; position: static; flex-direction: row; flex-wrap: wrap; align-items: center; }
      .me { margin: 0 0 0 auto; }
    }
  `,
})
export class App {
  protected readonly api = inject(AdminApi);
  protected readonly state = inject(AppState);
  protected tokenInput = '';
  protected newProjectName = '';
  protected newProjectKey = '';
  protected readonly loginError = signal<string | null>(null);

  constructor() {
    void this.state.load();
    effect(() => {
      if (this.api.unauthorized() && this.state.me()) this.state.me.set(null);
    });
  }

  protected async signIn(e: Event): Promise<void> {
    e.preventDefault();
    this.api.setToken(this.tokenInput.trim());
    await this.state.load();
    if (!this.state.me()) {
      this.loginError.set('That token was not accepted. Check it has not expired or been revoked.');
      this.api.setToken(null);
    } else {
      this.loginError.set(null);
      this.tokenInput = '';
    }
  }

  protected signOut(): void {
    this.api.setToken(null);
    this.state.me.set(null);
  }

  protected async createProject(e: Event): Promise<void> {
    e.preventDefault();
    try {
      await this.api.createProject({ key: this.newProjectKey, name: this.newProjectName });
      await this.state.reloadProjects();
      this.state.selectProject(this.newProjectKey);
    } catch (err) {
      this.state.fail(err);
    }
  }
}
