import { Component, computed, inject } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { LoadState, ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ProjectHealthStatus, ProjectServiceView } from '../../../core/models/api.models';
import { isFreeAddress } from '../../../core/utils/domain-target';
import { partName } from '../../../core/utils/part-name';
import { PublishState } from '../../../core/utils/publish-state';
import { databaseEngineLabel, providerLabel } from '../../../core/utils/target-config';
import { EnvironmentDriftBannerComponent } from '../../../shared/environment-drift-banner/environment-drift-banner.component';
import { ProjectHealthBannerComponent } from '../../../shared/project-health-banner/project-health-banner.component';
import { DeploymentStatusStripComponent } from '../../../shared/deployment-status-strip/deployment-status-strip.component';
import { ProjectUploadComponent } from '../../../shared/project-upload/project-upload.component';
import { uploadIdOf } from '../../../core/utils/uploaded-project';
import { IconComponent } from '../../../shared/ui/icon/icon.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { ShopFrontComponent, ShopSign } from './shop-front/shop-front.component';

/** One thing the app is made of, and where it runs. */
interface AppPart {
  id: string;
  name: string;
  where: string;
}

@Component({
  selector: 'app-project-overview',
  standalone: true,
  imports: [
    RouterLink,
    EnvironmentDriftBannerComponent,
    ProjectHealthBannerComponent,
    DeploymentStatusStripComponent,
    IconComponent,
    ButtonComponent,
    ProjectUploadComponent,
    ShopFrontComponent
  ],
  templateUrl: './project-overview.component.html',
  styleUrl: './project-overview.component.scss'
})
export class ProjectOverviewComponent {
  readonly context = inject(ProjectWorkspaceContext);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);

  readonly LoadState = LoadState;

  /** Set when the app's code was uploaded rather than read from GitHub. */
  readonly uploadId = computed(() => uploadIdOf(this.context.project()?.githubRepoFullName));

  readonly down = computed(() => this.context.project()?.health?.status === ProjectHealthStatus.Down);
  readonly address = computed(() => this.context.liveUrls()[0]?.url ?? null);
  readonly onFreeAddress = computed(() => !!this.address() && isFreeAddress(this.address()!));

  readonly sign = computed(() => {
    if (this.down()) {
      return ShopSign.Closed;
    }
    if (this.context.published()) {
      return ShopSign.Open;
    }
    if (this.context.deploymentsState() === LoadState.Failed) {
      return ShopSign.Unknown;
    }
    return this.context.publishState() === PublishState.Working ? ShopSign.Soon : ShopSign.Closed;
  });

  readonly headline = computed(() => {
    if (this.down()) {
      return 'Your app may be down.';
    }
    if (this.context.published()) {
      return 'Your app is online.';
    }
    if (this.context.deploymentsState() === LoadState.Failed) {
      return 'We could not see if it is online.';
    }
    return this.context.publishState() === PublishState.Working ? 'Opening soon.' : 'Not online yet.';
  });

  readonly explanation = computed(() => {
    if (this.down()) {
      return 'Our last check could not use it. Open it yourself to see, or let us find out why.';
    }
    if (this.context.published()) {
      if (this.address()) {
        return 'This is the address to share.';
      }
      return this.context.deploymentsState() === LoadState.Failed
        ? 'We could not read its address. Reload the page to try again.'
        : 'It has no address to open. That is normal for an app that only works in the background.';
    }
    if (this.context.deploymentsState() === LoadState.Failed) {
      return 'We could not read its publish history. Reload the page to try again.';
    }
    switch (this.context.publishState()) {
      case PublishState.Working:
        return 'DeployAt is putting it online now. Its address shows up here when it is ready.';
      case PublishState.New:
        return 'Press Publish and it gets a free address you can share.';
      default:
        return 'It gets its address the first time a publish works.';
    }
  });

  readonly parts = computed<AppPart[]>(() => {
    const services = this.context.services();
    if (!services) {
      return [];
    }
    const part = (service: ProjectServiceView, name: string): AppPart => ({
      id: service.id,
      name,
      where: `on ${providerLabel(service.providerName)}`
    });
    return [
      ...services.applicationServices.map((s) => part(s, partName(s.role, s.providerName, s.displayName))),
      ...services.dataServices.map((s) =>
        part(s, s.databaseEngine ? `${databaseEngineLabel(s.databaseEngine)} database` : partName(s.role, s.providerName, 'Database'))
      )
    ];
  });

  displayUrl(url: string): string {
    return url.replace(/^https?:\/\//i, '').replace(/\/$/, '');
  }

  async copyUrl(url: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(url);
      this.toast.success('Address copied');
    } catch {
      this.toast.error('Your browser did not let us copy it. Select the address and copy it yourself.');
    }
  }

  findProblem(): void {
    void this.router.navigate(['/projects', this.context.projectId(), 'troubleshoot']);
  }

  openDomains(): void {
    void this.router.navigate(['/projects', this.context.projectId(), 'domains']);
  }
}
