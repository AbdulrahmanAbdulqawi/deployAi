import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { catchError, forkJoin, map, of } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import { DeploymentDetail, DeploymentLogLine, DeploymentStatus } from '../../../../core/models/api.models';
import { failureWords } from '../../../../core/utils/failure-words';
import { partName } from '../../../../core/utils/part-name';
import { lastPublishLabel, publishState, publishStory, publishWord } from '../../../../core/utils/publish-state';
import { LiveLogPanelComponent } from '../../../../shared/live-log-panel/live-log-panel.component';
import { StatusBadgeComponent } from '../../../../shared/status-badge/status-badge.component';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { LoadState, ProjectWorkspaceContext } from '../../project-workspace-context.service';

/**
 * What the newest publish said, part by part. It used to show the newest one that had *worked*, so
 * somebody whose publish had just failed was shown the log of an older one that had not.
 */
@Component({
  selector: 'app-last-publish',
  standalone: true,
  imports: [RouterLink, ButtonComponent, LiveLogPanelComponent, SectionComponent, StatusBadgeComponent],
  templateUrl: './last-publish.component.html',
  styleUrl: './last-publish.component.scss'
})
export class LastPublishComponent {
  /** The publish the user came from; the newest one when they did not come from one. */
  readonly deploymentId = input<string | null>(null);

  readonly context = inject(ProjectWorkspaceContext);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);

  readonly LoadState = LoadState;

  readonly run = signal<DeploymentDetail | null>(null);
  readonly logs = signal<DeploymentLogLine[]>([]);
  readonly logsFailed = signal(false);
  private readonly detailState = signal(LoadState.Loading);

  private readonly shownId = computed(() => this.deploymentId() ?? this.context.latestDeployment()?.id ?? null);
  readonly isNewest = computed(() => {
    const newest = this.context.latestDeployment()?.id;
    return !newest || newest === this.shownId();
  });

  readonly state = computed(() => (this.shownId() ? this.detailState() : this.context.deploymentsState()));

  readonly story = computed(() => {
    const run = this.run();
    if (!run) {
      return null;
    }
    const story = publishStory(run.status, run.completedAt);
    return this.isNewest() ? story : 'This is an earlier publish, not the newest one.';
  });

  readonly openLabel = computed(
    () =>
      lastPublishLabel(
        publishState(this.run()?.status),
        this.run()?.targets.some((t) => t.failureAnalysis?.canRequestClaudeFix) ?? false
      ) ?? 'Open this publish'
  );
  readonly needsYou = computed(() => this.openLabel() !== 'Open this publish');

  readonly parts = computed(() =>
    (this.run()?.targets ?? []).map((target) => ({
      id: target.id,
      name: partName(target.role, target.providerName),
      status: target.status,
      label: publishWord(target.status) ?? 'Waiting',
      // By part: a website and a server on one Coolify used to show each other's lines.
      lines: this.logs().filter((line) =>
        line.targetId ? line.targetId === target.id : line.providerName === target.providerName
      ),
      words:
        target.status === DeploymentStatus.Failed
          ? failureWords(target.failureAnalysis)
          : (target.skipReason ?? null)
    }))
  );

  constructor() {
    effect(() => {
      const id = this.shownId();
      untracked(() => {
        if (id && this.run()?.id !== id) {
          this.load();
        }
      });
    });
  }

  open(run: DeploymentDetail): void {
    void this.router.navigate(['/projects', run.projectId, 'deploy', run.id]);
  }

  load(): void {
    const id = this.shownId();
    if (!id) {
      this.context.reload();
      return;
    }
    this.detailState.set(LoadState.Loading);
    forkJoin({
      run: this.api.getDeployment(id),
      logs: this.api.getDeploymentLogs(id).pipe(
        map((response) => response.logs as DeploymentLogLine[] | null),
        catchError(() => of(null))
      )
    }).subscribe({
      next: ({ run, logs }) => {
        if (this.shownId() !== id) {
          return;
        }
        this.run.set(run);
        this.logs.set(logs ?? []);
        this.logsFailed.set(logs === null);
        this.detailState.set(LoadState.Ready);
      },
      error: () => this.shownId() === id && this.detailState.set(LoadState.Failed)
    });
  }
}
