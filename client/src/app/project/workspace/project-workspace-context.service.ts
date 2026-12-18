import { Injectable, computed, inject, signal } from '@angular/core';
import { ApiService } from '../../core/services/api.service';
import { ProjectsStore } from '../../core/stores/projects.store';
import {
  DeploymentPartRole,
  DeploymentReadinessResult,
  DeploymentSummary,
  DeploymentStatus,
  ProjectDetail,
  ProjectHealthStatus,
  ProjectServicesResponse,
  ProviderName
} from '../../core/models/api.models';
import { PublishState, publishState } from '../../core/utils/publish-state';
import { parseTargetConfig } from '../../core/utils/target-config';

export interface LiveUrl {
  label: string;
  url: string;
}

/** Where one piece of the page stands. "Nothing there" and "could not look" are different answers. */
export enum LoadState {
  Loading = 'loading',
  Ready = 'ready',
  NotFound = 'not-found',
  Failed = 'failed'
}

/**
 * Loads a project's shared data once per workspace visit and reloads only when the route's
 * project id actually changes, instead of every tab independently calling getProject(). Scoped
 * (not providedIn: 'root') so each ProjectWorkspaceComponent instance gets its own state.
 */
@Injectable()
export class ProjectWorkspaceContext {
  private readonly api = inject(ApiService);
  private readonly projectsStore = inject(ProjectsStore);

  readonly projectId = signal<string | null>(null);
  readonly project = signal<ProjectDetail | null>(null);
  readonly services = signal<ProjectServicesResponse | null>(null);
  /** The most recent publishes, newest first. */
  readonly deployments = signal<DeploymentSummary[]>([]);
  readonly latestDeployment = computed(() => this.deployments()[0] ?? null);
  readonly deploymentReadiness = signal<DeploymentReadinessResult | null>(null);
  readonly projectState = signal(LoadState.Loading);
  readonly servicesState = signal(LoadState.Loading);
  readonly deploymentsState = signal(LoadState.Loading);
  readonly readinessState = signal(LoadState.Loading);

  readonly publishState = computed(() =>
    this.publishing() ? PublishState.Working : publishState(this.latestDeployment()?.status)
  );
  /**
   * Whether some version of the app has gone online. Not the same as the last publish working: one
   * that fails leaves the version before it up.
   */
  readonly published = computed(() => {
    const health = this.project()?.health?.status;
    return (
      health === ProjectHealthStatus.Healthy ||
      health === ProjectHealthStatus.Degraded ||
      this.deployments().some(
        (d) =>
          d.status === DeploymentStatus.Success ||
          d.status === DeploymentStatus.Partial ||
          d.targets.some((t) => t.isCurrent)
      )
    );
  });
  readonly hasSplitOrigin = computed(() => this.deploymentReadiness()?.usesSplitOrigin ?? false);
  readonly publishing = computed(() => this.projectsStore.deployingProjectId() === this.projectId());

  readonly coolifyBranchMismatch = computed<string | null>(() => {
    const project = this.project();
    if (!project) {
      return null;
    }

    for (const target of project.targets) {
      if (target.providerName !== ProviderName.Coolify) {
        continue;
      }
      const config = parseTargetConfig(target.config);
      const coolifyBranch = config.coolifyGitBranch;
      if (coolifyBranch && coolifyBranch !== project.defaultBranch) {
        // Stale until the next publish, which sends Coolify the branch and commit (plan 0.3).
        return `Coolify still points at the branch "${coolifyBranch}". Your next publish moves it to "${project.defaultBranch}". There is nothing you need to do.`;
      }
    }
    return null;
  });

  // Deployment-target URLs only — the Settings tab additionally polls live per-service status
  // (getProjectServiceStatus) and can surface a service's URL even without a deployment record;
  // that fallback stays local to the Settings tab rather than duplicating polling here.
  //
  // Read from the newest publish that worked, part by part. Reading only the latest one made a failed
  // publish take the address off the page while the version before it was still online.
  readonly liveUrls = computed<LiveUrl[]>(() => {
    if (!this.published()) {
      return [];
    }
    const sync = this.project()?.environmentSync;
    const targets = this.deployments().flatMap((d) => d.targets.filter((t) => t.deployUrl && !t.removed));
    const serving = targets.filter((t) => t.isCurrent || t.status === DeploymentStatus.Success);
    const find = (matches: (target: DeploymentSummary['targets'][number]) => boolean) =>
      (serving.find(matches) ?? targets.find(matches))?.deployUrl;
    const byRole = (role: DeploymentPartRole) => find((t) => t.role?.toLowerCase() === role);

    const urls: LiveUrl[] = [];
    const websiteUrl =
      sync?.resolvedWebsiteUrl ||
      byRole(DeploymentPartRole.Website) ||
      find((t) => t.providerName === ProviderName.Vercel);
    if (websiteUrl) {
      urls.push({ label: 'Website', url: websiteUrl });
    }

    const apiUrl =
      sync?.resolvedApiUrl ||
      byRole(DeploymentPartRole.Server) ||
      find((t) => t.providerName === ProviderName.Railway);
    if (apiUrl && apiUrl !== websiteUrl) {
      urls.push({ label: 'Server', url: apiUrl });
    }

    if (urls.length === 0) {
      const coolifyUrl = find((t) => t.providerName === ProviderName.Coolify);
      if (coolifyUrl) {
        urls.push({ label: 'Website', url: coolifyUrl });
      }
    }

    return urls;
  });

  /** No-op when already loaded for this project id — callers can call this on every tab activation. */
  load(projectId: string): void {
    if (this.projectId() === projectId && this.project()) {
      return;
    }
    this.projectId.set(projectId);
    this.project.set(null);
    this.services.set(null);
    this.deployments.set([]);
    this.deploymentReadiness.set(null);
    this.projectState.set(LoadState.Loading);
    this.servicesState.set(LoadState.Loading);
    this.deploymentsState.set(LoadState.Loading);
    this.readinessState.set(LoadState.Loading);
    // An answer for the app the user has already left must not land on the one they opened after it.
    const current = () => this.projectId() === projectId;

    this.api.getProject(projectId).subscribe({
      next: (project) => {
        if (!current()) {
          return;
        }
        this.project.set(project);
        this.projectState.set(LoadState.Ready);
        // Read for every app: it was gated on the AI switch (removed, D-L), which left the drift banner
        // and the setup strip blind to split origin on every device that had never turned it on.
        this.loadDeploymentReadiness();
      },
      error: (err) => current() && this.projectState.set(err?.status === 404 ? LoadState.NotFound : LoadState.Failed)
    });

    this.loadServices();

    this.api.listDeployments(projectId).subscribe({
      next: (response) => {
        if (current()) {
          this.deployments.set(response.deployments);
          this.deploymentsState.set(LoadState.Ready);
        }
      },
      error: () => current() && this.deploymentsState.set(LoadState.Failed)
    });
  }

  /** The app's parts and databases. Read again after a database was added, without emptying the page. */
  loadServices(): void {
    const projectId = this.projectId();
    if (!projectId) {
      return;
    }
    const current = () => this.projectId() === projectId;
    if (!this.services()) {
      this.servicesState.set(LoadState.Loading);
    }
    this.api.getProjectServices(projectId).subscribe({
      next: (response) => {
        if (current()) {
          this.services.set(response);
          this.servicesState.set(LoadState.Ready);
        }
      },
      error: () => current() && this.servicesState.set(LoadState.Failed)
    });
  }

  reload(): void {
    const id = this.projectId();
    if (!id) {
      return;
    }
    this.projectId.set(null);
    this.load(id);
  }

  publish(): void {
    const projectId = this.projectId();
    if (!projectId) {
      return;
    }
    // No readiness gate here (Applyat live run, 2026-12-10): one toasted "Generate split-origin
    // deployment files" and never reached Publish, which adds the files DeployAt writes after one
    // approval (plan item 4.21) and repairs a project stored in the wrong shape before it reads
    // readiness (4.19). This page's readiness is from before that repair, so it cannot decide.
    void this.projectsStore.triggerDeploy(projectId);
  }

  /** What the code still needs. Asked again after files were added, which changes the answer. */
  loadDeploymentReadiness(): void {
    const project = this.project();
    if (!project) {
      return;
    }
    const current = () => this.projectId() === project.id;
    this.readinessState.set(LoadState.Loading);
    this.api.getProjectDeploymentReadiness(project.id, project.defaultBranch).subscribe({
      next: (result) => {
        if (current()) {
          this.deploymentReadiness.set(result);
          this.readinessState.set(LoadState.Ready);
        }
      },
      error: () => current() && this.readinessState.set(LoadState.Failed)
    });
  }
}
