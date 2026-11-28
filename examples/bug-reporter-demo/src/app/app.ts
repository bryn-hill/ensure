import { Component } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  template: `
    <header class="top">
      <div class="logo"></div><b>Acme Billing</b>
      <nav class="app-nav"><a routerLink="/billing" routerLinkActive="on" [routerLinkActiveOptions]="{ exact: true }">Overview</a>
        <a routerLink="/billing/marlow" routerLinkActive="on">Marlow Foods</a></nav>
      <span class="spacer"></span><span class="user">jane.cooper&#64;acme.example</span>
    </header>
    <router-outlet />
  `,
})
export class App {}
