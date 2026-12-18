import { Routes } from '@angular/router';
import { authGuard, guestGuard } from './core/guards/auth.guard';
import { AppShellComponent } from './shared/app-shell/app-shell.component';

export const routes: Routes = [
  {
    path: 'login',
    title: 'Sign in · DeployAt',
    loadComponent: () => import('./auth/login/login.component').then(m => m.LoginComponent),
    canActivate: [guestGuard]
  },
  {
    path: 'auth/callback',
    loadComponent: () => import('./auth/callback/auth-callback.component').then(m => m.AuthCallbackComponent)
  },
  // The public front page: what DeployAt does, said plainly. A signed-in visitor goes straight to
  // their apps, as before.
  {
    path: '',
    pathMatch: 'full',
    loadComponent: () => import('./landing/landing.component').then(m => m.LandingComponent),
    data: { plain: true },
    canActivate: [guestGuard]
  },
  // The same page, open to signed-in users too. Before for/:story, which would take it for a story.
  {
    path: 'for/everyone',
    loadComponent: () => import('./landing/landing.component').then(m => m.LandingComponent),
    data: { plain: true }
  },
  // The example stories are optional. This link picks one, a different one on each visit.
  {
    path: 'stories',
    loadComponent: () => import('./landing/landing.component').then(m => m.LandingComponent)
  },
  // One story, chosen by the link (/for/agencies) — for ads and posts aimed at one kind of visitor.
  // Open to signed-in users too, so a link can be checked before it is shared.
  {
    path: 'for/:story',
    loadComponent: () => import('./landing/landing.component').then(m => m.LandingComponent)
  },
  {
    path: '',
    component: AppShellComponent,
    canActivate: [authGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'dashboard' },
      {
        path: 'dashboard',
        title: 'Your apps · DeployAt',
        loadComponent: () => import('./dashboard/dashboard.component').then(m => m.DashboardComponent)
      },
      {
        path: 'fleet',
        title: 'Health · DeployAt',
        loadComponent: () => import('./fleet/fleet-health.component').then(m => m.FleetHealthComponent)
      },
      {
        path: 'settings',
        loadComponent: () => import('./settings/settings-shell.component').then(m => m.SettingsShellComponent),
        children: [
          { path: '', pathMatch: 'full', redirectTo: 'connections' },
          {
            path: 'connections',
            title: 'Connections · DeployAt',
            loadComponent: () => import('./settings/connections/connections.component').then(m => m.ConnectionsComponent)
          },
          {
            path: 'notifications',
            title: 'Notifications · DeployAt',
            loadComponent: () => import('./settings/notifications/notifications.component').then(m => m.NotificationsComponent)
          },
          {
            path: 'account',
            title: 'Account · DeployAt',
            loadComponent: () => import('./settings/account/account.component').then(m => m.AccountComponent)
          }
        ]
      },
      {
        path: 'projects/new',
        title: 'Add an app · DeployAt',
        loadComponent: () => import('./project/project-wizard.component').then(m => m.ProjectWizardComponent)
      },
      {
        path: 'projects/:projectId/deploy/:deploymentId',
        title: 'Publishing · DeployAt',
        loadComponent: () => import('./publish/publish-view.component').then(m => m.PublishViewComponent)
      },
      {
        path: 'projects/:id',
        loadComponent: () => import('./project/workspace/project-workspace.component').then(m => m.ProjectWorkspaceComponent),
        children: [
          { path: '', pathMatch: 'full', redirectTo: 'overview' },
          {
            path: 'overview',
            loadComponent: () => import('./project/workspace/overview/project-overview.component').then(m => m.ProjectOverviewComponent)
          },
          {
            path: 'activity',
            loadComponent: () => import('./project/workspace/activity/project-activity.component').then(m => m.ProjectActivityComponent)
          },
          {
            path: 'domains',
            loadComponent: () => import('./project/workspace/domains/project-domains.component').then(m => m.ProjectDomainsComponent)
          },
          {
            path: 'troubleshoot',
            loadComponent: () => import('./project/workspace/troubleshoot/project-troubleshoot-tab.component').then(m => m.ProjectTroubleshootTabComponent)
          },
          {
            path: 'settings',
            loadComponent: () => import('./project/workspace/settings/project-settings.component').then(m => m.ProjectSettingsComponent)
          }
        ]
      },
      {
        path: 'publish/:id',
        loadComponent: () => import('./publish/publish-redirect.component').then(m => m.PublishRedirectComponent)
      }
    ]
  },
  { path: '**', redirectTo: 'dashboard' }
];
