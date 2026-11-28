import { HttpRequest } from '@angular/common/http';
import { Injectable, computed, signal } from '@angular/core';
import { ENSURE_HEADERS } from '@ensure/core';

const STORAGE_KEY = 'ensure-persona';

export interface ActivePersona {
  name: string;
  roles: string[];
  groups: string[];
  scopes: string[];
  anonymous: boolean;
}

function read(): ActivePersona | null {
  try {
    const raw = sessionStorage.getItem(STORAGE_KEY);
    return raw ? (JSON.parse(raw) as ActivePersona) : null;
  } catch {
    return null;
  }
}

/**
 * The Entra ID persona this browser tab is using. The .NET side applies it to every request (header plus a session
 * cookie); the Angular side exposes it so your own role checks can follow it:
 *
 * ```ts
 * hasRole(role: string) {
 *   return (this.identity.roles() ?? this.msalRoles()).includes(role);
 * }
 * ```
 */
@Injectable({ providedIn: 'root' })
export class EnsureIdentity {
  private readonly state = signal<ActivePersona | null>(typeof sessionStorage === 'undefined' ? null : read());

  /** The active persona, or null when you are yourself. */
  readonly persona = this.state.asReadonly();

  /** Persona roles to use instead of the token's, or null when no persona is active. */
  readonly roles = computed(() => this.state()?.roles ?? null);

  readonly groups = computed(() => this.state()?.groups ?? null);

  readonly scopes = computed(() => this.state()?.scopes ?? null);

  /** True when the persona signs requests out entirely. */
  readonly anonymous = computed(() => this.state()?.anonymous ?? false);

  /** Request decorator registered by withDiagnostics(): sends the persona with every same-app request. */
  readonly decorator = (req: HttpRequest<unknown>): HttpRequest<unknown> => {
    const persona = this.state();
    return persona ? req.clone({ setHeaders: { [ENSURE_HEADERS.persona]: persona.name } }) : req;
  };

  /** Checks a role against the persona when one is active, else against the roles you pass in. */
  hasRole(role: string, ownRoles: readonly string[] = []): boolean {
    return (this.roles() ?? ownRoles).includes(role);
  }

  set(persona: ActivePersona | null): void {
    this.state.set(persona);
    try {
      if (persona) sessionStorage.setItem(STORAGE_KEY, JSON.stringify(persona));
      else sessionStorage.removeItem(STORAGE_KEY);
    } catch {
      // Storage blocked: the persona still applies for this page's lifetime.
    }
  }
}
