import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { AdminApi } from './api';
import { AccessRole, AccessTokenDto, SdkKeyDto, SdkKeyKind } from './models';
import { AppState } from './state';
import { ago } from './util';

@Component({
  selector: 'ef-keys',
  imports: [FormsModule],
  template: `
    <div class="page">
      <h1>Keys &amp; tokens</h1>
      @if (revealed(); as r) {
        <div class="card reveal" role="alert">
          <div><strong>Copy this {{ r.label }} now.</strong> It won't be shown again.</div>
          <div class="row"><code class="secret">{{ r.value }}</code><button (click)="copy(r.value)">Copy</button><button class="ghost" (click)="revealed.set(null)">Done</button></div>
        </div>
      }

      <section class="card">
        <div class="row">
          <h2>SDK keys</h2>
          <span class="muted">Client keys (<code>cli-</code>) are public and go in the Angular app. Server keys (<code>srv-</code>) download all rules: keep them secret.</span>
        </div>
        @for (env of state.environments(); track env.key) {
          <div class="env">
            <div class="row"><strong>{{ env.name }}</strong><span class="muted">{{ env.connectedSdks }} connected</span><span class="spacer"></span>
              <button (click)="createKey(env.key, 'Client')" [disabled]="!state.isOwner()">+ Client key</button>
              <button (click)="createKey(env.key, 'Server')" [disabled]="!state.isOwner()">+ Server key</button>
            </div>
            <table>
              <tbody>
                @for (k of keysFor(env.key); track k.id) {
                  <tr [class.muted]="!!k.revokedAt">
                    <td style="width: 90px"><span class="pill" [class.cyan]="k.kind === 'Client'" [class.pink]="k.kind === 'Server'">{{ k.kind }}</span></td>
                    <td>{{ k.name }}</td>
                    <td><code>{{ k.value ?? k.prefix + '…' }}</code>
                      @if (k.value) { <button class="ghost" (click)="copy(k.value)">Copy</button> }</td>
                    <td class="muted">created {{ ago(k.createdAt) }}</td>
                    <td style="text-align: right">
                      @if (k.revokedAt) { <span>revoked {{ ago(k.revokedAt) }}</span> }
                      @else { <button class="danger" (click)="revokeKey(k)" [disabled]="!state.isOwner()">Revoke</button> }
                    </td>
                  </tr>
                } @empty {
                  <tr><td class="muted">No keys yet.</td></tr>
                }
              </tbody>
            </table>
          </div>
        }
      </section>

      <section class="card">
        <div class="row"><h2>Access tokens</h2><span class="muted">For this admin UI, the API and CI scripts.</span></div>
        @if (!state.isOwner()) {
          <div class="muted">Only owners manage access tokens.</div>
        } @else {
          <form class="row" (submit)="createToken($event)">
            <input name="tname" [(ngModel)]="tokenName" placeholder="Name, e.g. CI deploy" required style="flex: 1; min-width: 180px">
            <select name="trole" [(ngModel)]="tokenRole" aria-label="Role">
              <option value="Viewer">Viewer</option><option value="Editor">Editor</option><option value="Owner">Owner</option>
            </select>
            <select name="texp" [(ngModel)]="tokenDays" aria-label="Expires">
              <option [ngValue]="30">30 days</option><option [ngValue]="90">90 days</option><option [ngValue]="365">1 year</option><option [ngValue]="null">Never</option>
            </select>
            <button class="primary" type="submit" [disabled]="!tokenName.trim()">Create token</button>
          </form>
          <table>
            <thead><tr><th>Name</th><th>Role</th><th>Token</th><th>Expires</th><th></th></tr></thead>
            <tbody>
              @for (t of tokens(); track t.id) {
                <tr [class.muted]="!!t.revokedAt">
                  <td>{{ t.name }}</td><td><span class="pill">{{ t.role }}</span></td><td><code>{{ t.prefix }}…</code></td>
                  <td>{{ expiry(t) }}</td>
                  <td style="text-align: right">
                    @if (t.revokedAt) { revoked } @else { <button class="danger" (click)="revokeToken(t)">Revoke</button> }
                  </td>
                </tr>
              }
            </tbody>
          </table>
        }
      </section>
    </div>
  `,
  styles: `
    .env { border-top: 1px solid var(--bg-darker); padding-top: 10px; display: flex; flex-direction: column; gap: 6px; }
    .reveal { border-left: 3px solid var(--orange); }
    .secret { background: var(--bg); padding: 4px 8px; border-radius: 2px; word-break: break-all; color: var(--green); }
    td { padding: 6px 8px; }
  `,
})
export class KeysPage {
  protected readonly state = inject(AppState);
  private readonly api = inject(AdminApi);
  protected readonly ago = ago;
  protected readonly keys = signal<SdkKeyDto[]>([]);
  protected readonly tokens = signal<AccessTokenDto[]>([]);
  protected readonly revealed = signal<{ label: string; value: string } | null>(null);
  protected tokenName = '';
  protected tokenRole: AccessRole = 'Editor';
  protected tokenDays: number | null = 90;

  private readonly byEnv = computed(() => {
    const m: Record<string, SdkKeyDto[]> = {};
    for (const k of this.keys()) (m[k.environment] ??= []).push(k);
    return m;
  });

  constructor() {
    effect(() => {
      const p = this.state.project()?.key;
      const owner = this.state.isOwner();
      if (p) untracked(() => void this.load(p, owner));
    });
  }

  private async load(p: string, owner: boolean): Promise<void> {
    try {
      this.keys.set(await this.api.sdkKeys(p));
      if (owner) this.tokens.set(await this.api.tokens());
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected keysFor(env: string): SdkKeyDto[] {
    return this.byEnv()[env] ?? [];
  }

  protected expiry(t: AccessTokenDto): string {
    if (!t.expiresAt) return 'never';
    const at = new Date(t.expiresAt);
    return at.getTime() < Date.now() ? 'expired' : at.toLocaleDateString();
  }

  protected async createKey(env: string, kind: SdkKeyKind): Promise<void> {
    const name = prompt(`Name for the new ${kind.toLowerCase()} key`, kind === 'Client' ? 'Web app' : 'API');
    if (!name) return;
    try {
      const k = await this.api.createSdkKey(this.state.project()!.key, env, kind, name);
      if (kind === 'Server' && k.value) this.revealed.set({ label: 'server key', value: k.value });
      await this.load(this.state.project()!.key, this.state.isOwner());
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected async revokeKey(k: SdkKeyDto): Promise<void> {
    if (!confirm(`Revoke ${k.name}? Apps using it stop getting flag updates and fall back to their cached values.`)) return;
    try {
      await this.api.revokeSdkKey(this.state.project()!.key, k.id);
      await this.load(this.state.project()!.key, this.state.isOwner());
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected async createToken(e: Event): Promise<void> {
    e.preventDefault();
    try {
      const t = await this.api.createToken(this.tokenName.trim(), this.tokenRole, this.tokenDays);
      if (t.value) this.revealed.set({ label: 'access token', value: t.value });
      this.tokenName = '';
      this.tokens.set(await this.api.tokens());
    } catch (err) {
      this.state.fail(err);
    }
  }

  protected async revokeToken(t: AccessTokenDto): Promise<void> {
    if (!confirm(`Revoke ${t.name}?`)) return;
    try {
      await this.api.revokeToken(t.id);
      this.tokens.set(await this.api.tokens());
    } catch (e) {
      this.state.fail(e);
    }
  }

  protected copy(v: string): void {
    void navigator.clipboard?.writeText(v).then(() => this.state.notify('Copied.'));
  }
}
