import { ApplicationConfig, provideBrowserGlobalErrorListeners, provideZonelessChangeDetection } from '@angular/core';
import { provideRouter, Routes, withComponentInputBinding } from '@angular/router';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'flags' },
  { path: 'projects', loadComponent: () => import('./projects').then((m) => m.ProjectsPage) },
  { path: 'flags', loadComponent: () => import('./flags-list').then((m) => m.FlagsList) },
  { path: 'flags/:key', loadComponent: () => import('./flag-detail').then((m) => m.FlagDetailPage) },
  { path: 'segments', loadComponent: () => import('./segments').then((m) => m.SegmentsPage) },
  { path: 'experiments', loadComponent: () => import('./experiments').then((m) => m.ExperimentsPage) },
  { path: 'experiments/:key', loadComponent: () => import('./experiment-results').then((m) => m.ExperimentResultsPage) },
  { path: 'audit', loadComponent: () => import('./audit').then((m) => m.AuditPage) },
  { path: 'keys', loadComponent: () => import('./keys').then((m) => m.KeysPage) },
  { path: '**', redirectTo: 'flags' },
];

export const appConfig: ApplicationConfig = {
  providers: [provideBrowserGlobalErrorListeners(), provideZonelessChangeDetection(), provideRouter(routes, withComponentInputBinding())],
};
