import { Routes } from '@angular/router';
import { Billing } from './billing';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'billing' },
  { path: 'billing', component: Billing },
  { path: 'billing/:customerId', component: Billing },
];
