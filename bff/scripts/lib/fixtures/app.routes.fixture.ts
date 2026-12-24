import { Routes } from '@angular/router';
import { requireAuthenticatedGuard, requireGuestOrAuthGuard } from '@angular-jig/bff-auth';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'home' },
  { path: 'sign-in', loadComponent: () => import('./sign-in').then((m) => m.SignIn) },
  {
    path: 'home',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./home').then((m) => m.Home),
  },
  {
    path: 'ledger/:id',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./ledger-detail').then((m) => m.LedgerDetail),
  },
  {
    path: 'vault',
    canActivate: [requireAuthenticatedGuard],
    loadComponent: () => import('./vault').then((m) => m.Vault),
  },
  { path: '**', redirectTo: 'home' },
];
