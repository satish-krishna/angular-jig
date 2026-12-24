import { Routes } from '@angular/router';
import { requireAuthenticatedGuard, requireGuestOrAuthGuard } from '@angular-jig/bff-auth';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'home' },
  {
    path: 'sign-in',
    loadComponent: () => import('./sign-in/sign-in').then((m) => m.SignIn),
  },
  {
    path: 'signed-out',
    loadComponent: () => import('./sign-in/sign-in').then((m) => m.SignIn),
  },
  {
    path: 'home',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./home/home').then((m) => m.Home),
  },
  {
    path: 'dashboard',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./dashboard/dashboard').then((m) => m.Dashboard),
  },
  {
    path: 'roster',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./roster/roster').then((m) => m.Roster),
  },
  {
    path: 'detail/:id',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./hero-detail/hero-detail').then((m) => m.HeroDetail),
  },
  {
    path: 'recruit',
    canActivate: [requireAuthenticatedGuard],
    loadComponent: () => import('./recruit/recruit').then((m) => m.Recruit),
  },
  {
    path: 'missions',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./missions/missions').then((m) => m.Missions),
  },
  {
    path: 'threats',
    canActivate: [requireGuestOrAuthGuard],
    loadComponent: () => import('./threats/threats').then((m) => m.Threats),
  },
  {
    path: 'settings',
    canActivate: [requireAuthenticatedGuard],
    loadComponent: () => import('./settings/settings').then((m) => m.Settings),
  },
];
