import { Component, computed, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ProjectHealthState, ProjectHealthStatus } from '../../core/models/api.models';
import { timeAgo } from '../../core/utils/publish-state';

/** What the hourly check last found. */
@Component({
  selector: 'app-project-health-banner',
  standalone: true,
  imports: [RouterLink],
  templateUrl: './project-health-banner.component.html',
  styleUrl: './project-health-banner.component.scss'
})
export class ProjectHealthBannerComponent {
  readonly health = input<ProjectHealthState | null | undefined>(null);
  readonly published = input(false);
  readonly projectId = input.required<string>();

  readonly status = computed(() => this.health()?.status ?? ProjectHealthStatus.Unknown);
  readonly checkedAgo = computed(() => timeAgo(this.health()?.lastCheckedAt));

  readonly title = computed(() => {
    switch (this.status()) {
      case ProjectHealthStatus.Healthy:
        return 'All good';
      case ProjectHealthStatus.Degraded:
        return 'Something needs a look';
      case ProjectHealthStatus.Down:
        return 'It may be down';
      // Distinct from Unknown, which means no check has ever run. This one means DeployAI checked
      // and could not see — and it fell into "Unknown" before, so an app the platform had entirely
      // lost sight of looked exactly like one it had never looked at. The summary carries the reason.
      case ProjectHealthStatus.Inconclusive:
        return 'Could not check';
      default:
        return 'Not checked yet';
    }
  });

  readonly message = computed(() => {
    const summary = this.health()?.summary;
    if (summary) {
      return summary;
    }
    return this.published()
      ? 'DeployAt looks in every hour and writes to you when something changes.'
      : 'Once your app is online, DeployAt looks in every hour and writes to you when something changes.';
  });

  readonly needsLook = computed(
    () => this.status() === ProjectHealthStatus.Degraded || this.status() === ProjectHealthStatus.Down
  );
}
