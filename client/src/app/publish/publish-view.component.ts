import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { Component, DestroyRef, OnDestroy, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { DeploymentStore } from '../core/stores/deployment.store';
import { ProjectsStore } from '../core/stores/projects.store';
import { ApiService } from '../core/services/api.service';
import { ElapsedTimerService } from '../core/services/elapsed-timer.service';
import {
  DeploymentDetail,
  DeploymentFailureAnalysis,
  DeploymentStatus,
  DeploymentSummary,
  EnvironmentSyncState,
  ReleaseFailureReason,
  ServiceReleaseStage
} from '../core/models/api.models';
import { isFreeAddress } from '../core/utils/domain-target';
import { durationMsFromTimestamps } from '../core/utils/duration';
import { canSyncEnvironmentUrls } from '../core/utils/environment-sync-eligibility';
import { failureWords, leavesOldVersionUp } from '../core/utils/failure-words';
import { changeTitle } from '../core/utils/change-title';
import { partName } from '../core/utils/part-name';
import { PublishState, publishState, timeAgo } from '../core/utils/publish-state';
import { ShopFrontComponent, ShopSign } from '../project/workspace/overview/shop-front/shop-front.component';
import { DeploymentFixPanelComponent } from '../shared/deployment-fix-panel/deployment-fix-panel.component';
import { ActivityLine, LiveLogPanelComponent } from '../shared/live-log-panel/live-log-panel.component';
import { StatusBadgeComponent } from '../shared/status-badge/status-badge.component';
import { ButtonComponent } from '../shared/ui/button/button.component';
import { IconComponent } from '../shared/ui/icon/icon.component';
import { NoticeComponent } from '../shared/ui/notice/notice.component';
import { ToastService } from '../shared/ui/toast/toast.service';
import { uploadIdOf } from '../core/utils/uploaded-project';

type Target = DeploymentDetail['targets'][number];

/** One part of the app in this publish, in the words the page uses for it. */
interface PublishPart {
  id: string;
  target: Target;
  name: string;
  label: string;
  /** Why it stands where it stands; null when the label says enough. */
  detail: string | null;
  /** Which of `steps` it is on while it is being put online, -1 before the first; null once it is over. */
  step: number | null;
  lines: ActivityLine[];
}

const NEEDS_SETTINGS_MARKER = 'Needs settings:';

@Component({
  selector: 'app-publish-view',
  standalone: true,
  imports: [
    DatePipe,
    NgTemplateOutlet,
    RouterLink,
    ShopFrontComponent,
    StatusBadgeComponent,
    IconComponent,
    ButtonComponent,
    NoticeComponent,
    LiveLogPanelComponent,
    DeploymentFixPanelComponent
  ],
  templateUrl: './publish-view.component.html',
  styleUrl: './publish-view.component.scss'
})
export class PublishViewComponent implements OnInit, OnDestroy {
  readonly store = inject(DeploymentStore);
  private readonly projectsStore = inject(ProjectsStore);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly timer = inject(ElapsedTimerService).create();

  readonly PublishState = PublishState;
  readonly steps = ['Getting ready', 'Building it', 'Online'];

  readonly deploymentId = signal('');
  readonly projectName = signal<string | null>(null);
  readonly githubRepoFullName = signal<string | null>(null);
  /** The app's files were uploaded, so there is no GitHub page to send anyone to. */
  readonly isUpload = computed(() => uploadIdOf(this.githubRepoFullName()) !== null);
  readonly environmentSync = signal<EnvironmentSyncState | null>(null);
  readonly syncing = signal(false);
  /** Something that publishes again was pressed and has not answered yet. */
  readonly starting = signal(false);
  /** Publishes before this one, newest first. Null until read, and when it could not be read. */
  private readonly earlier = signal<DeploymentSummary[] | null>(null);
  /** False while a publish that worked may still be on a page of the history we did not read. */
  private readonly earlierComplete = signal(false);

  readonly deployment = this.store.deployment;
  readonly appName = computed(() => this.projectName() ?? 'Your app');
  readonly state = computed(() => publishState(this.deployment()?.status));
  readonly busy = computed(
    () => this.starting() || this.projectsStore.deployingProjectId() === this.deployment()?.projectId
  );

  readonly parts = computed<PublishPart[]>(() =>
    (this.deployment()?.targets ?? []).map((target) => this.toPart(target))
  );
  readonly failedParts = computed(() => this.parts().filter((p) => p.target.status === DeploymentStatus.Failed));
  readonly waitingParts = computed(() =>
    this.parts().filter((p) => p.target.status === DeploymentStatus.WaitingForYou && p.target.actionUrl)
  );

  /** The address to share: the website's, or the first there is. */
  readonly address = computed(() => {
    const online = this.parts().filter((p) => p.target.status === DeploymentStatus.Success && p.target.deployUrl);
    return (online.find((p) => p.name === 'Website') ?? online[0])?.target.deployUrl ?? null;
  });
  readonly onFreeAddress = computed(() => !!this.address() && isFreeAddress(this.address()!));

  private readonly lastGood = computed(
    () =>
      this.earlier()?.find(
        (d) => d.status === DeploymentStatus.Success || d.targets.some((t) => t.isCurrent && !t.removed)
      ) ?? null
  );
  /** Published again since: what this one left online is no longer what is online. */
  private readonly superseded = signal(false);
  private readonly neverWorked = computed(() => this.earlier() !== null && this.earlierComplete() && !this.lastGood());
  /** Whether every part that failed stopped before it could replace what was online. */
  private readonly oldVersionUp = computed(
    () => !this.superseded() && !!this.lastGood() && this.failedParts().every((p) => leavesOldVersionUp(p.target.failureAnalysis))
  );
  /** Going back undoes settings and holds new changes, so it is not offered while the old version is still up. */
  readonly canGoBack = computed(() => this.store.canRestore() && !this.superseded() && !this.neverWorked() && !this.oldVersionUp());

  readonly sign = computed(() => {
    switch (this.state()) {
      case PublishState.Live:
        return ShopSign.Open;
      case PublishState.Working:
      case PublishState.New:
        return ShopSign.Soon;
      case PublishState.Failed:
        return this.oldVersionUp() ? ShopSign.Open : this.closedOrUnknown();
      default:
        if (this.address()) {
          return ShopSign.Open;
        }
        // It started and stopped, so it may have taken the old version's place before it did.
        return this.lastGood() && this.deployment()?.status !== DeploymentStatus.NeedsSettings
          ? ShopSign.Open
          : this.closedOrUnknown();
    }
  });

  readonly preflightBlocked = computed(() =>
    this.failedParts().some((p) => p.target.failureAnalysis?.reason === ReleaseFailureReason.PreflightBlocked)
  );

  readonly headline = computed(() => {
    switch (this.deployment()?.status) {
      case DeploymentStatus.Success:
        return `${this.appName()} is online.`;
      case DeploymentStatus.Failed:
        return this.preflightBlocked() ? 'We stopped this publish.' : 'This publish did not work.';
      case DeploymentStatus.Partial:
        return 'Part of it is online.';
      case DeploymentStatus.NeedsSettings:
        return 'It needs a setting from you.';
      case DeploymentStatus.WaitingForYou:
        return 'It is waiting for you.';
      case DeploymentStatus.Skipped:
        return 'There was nothing new to publish.';
      case DeploymentStatus.Cancelled:
        return 'This publish was stopped.';
      default:
        return this.projectName() ? `Putting ${this.projectName()} online.` : 'Putting your app online.';
    }
  });

  readonly explanation = computed(() => {
    switch (this.deployment()?.status) {
      case DeploymentStatus.Success:
        return this.address()
          ? 'This is the address to share.'
          : 'It has no address to open. That is normal for an app that only works in the background.';
      case DeploymentStatus.Failed:
        return this.whatVisitorsSee();
      case DeploymentStatus.Partial:
        return this.whatIsMissing();
      case DeploymentStatus.NeedsSettings:
        return (
          this.parts().find((p) => p.target.status === DeploymentStatus.NeedsSettings)?.detail ??
          'The app started, then stopped because a setting it needs is missing.'
        );
      case DeploymentStatus.WaitingForYou:
        return this.isUpload()
          ? 'DeployAt prepared a change that only you can approve. Add it to your files, then publish again.'
          : 'DeployAt prepared a change that only you can approve. Approve it on GitHub, then publish again.';
      case DeploymentStatus.Skipped:
        return 'Your app was left as it was.';
      case DeploymentStatus.Cancelled:
        return 'It did not finish. Publish again if you still want your latest version online.';
      default:
        return 'This usually takes a few minutes. You can leave this page; it carries on without you.';
    }
  });

  /** "Took 2 minutes", or how long it has been going. */
  readonly timing = computed(() => {
    const deployment = this.deployment();
    if (!deployment) {
      return null;
    }
    if (this.store.isComplete()) {
      const ms =
        deployment.durationSeconds != null
          ? deployment.durationSeconds * 1000
          : durationMsFromTimestamps(deployment.startedAt, deployment.completedAt);
      return ms ? `Took ${this.spell(ms)}` : null;
    }
    return deployment.startedAt ? `${this.spell(this.timer.elapsedMs())} so far` : null;
  });

  readonly canReconnect = computed(() => canSyncEnvironmentUrls(this.deployment(), this.store.isComplete()));
  readonly disconnected = computed(() => !!this.environmentSync()?.driftDetected);

  readonly commitUrl = computed(() => {
    const repo = this.githubRepoFullName();
    const sha = this.deployment()?.gitCommitSha;
    return repo && !this.isUpload() && sha ? `https://github.com/${repo}/commit/${sha}` : null;
  });
  readonly commitTitle = computed(() => changeTitle(this.deployment()?.gitCommitMessage));
  readonly repoOwner = computed(() => this.githubRepoFullName()?.split('/')[0] ?? null);
  readonly repoName = computed(() => this.githubRepoFullName()?.split('/')[1] ?? null);

  private projectRead: string | null = null;
  private finishedRead: string | null = null;

  constructor() {
    this.destroyRef.onDestroy(() => this.timer.destroy());

    effect(
      () => {
        const deployment = this.deployment();
        const complete = this.store.isComplete();
        untracked(() => this.follow(deployment, complete));
      },
      { allowSignalWrites: true }
    );
  }

  ngOnInit(): void {
    // Followed, not read once: trying again goes to this same page with another id, and a page that read
    // the id once kept showing the publish that failed.
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((params) => {
      const id = params.get('deploymentId') ?? params.get('id') ?? '';
      this.deploymentId.set(id);
      this.earlier.set(null);
      this.superseded.set(false);
      this.environmentSync.set(null);
      this.finishedRead = null;
      this.starting.set(false);
      void this.store.load(id);
    });
  }

  ngOnDestroy(): void {
    void this.store.unload();
  }

  openAgain(): void {
    void this.store.load(this.deploymentId());
  }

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

  canFix(part: PublishPart): boolean {
    return !!part.target.failureAnalysis?.canRequestClaudeFix && !!this.repoOwner() && !!this.repoName();
  }

  /** Trying the same code again fails the same way, so the fix is the main button where there is one. */
  readonly againIsMain = computed(() => {
    const status = this.deployment()?.status;
    return (
      (status === DeploymentStatus.Failed || status === DeploymentStatus.Partial) &&
      !this.failedParts().some((p) => this.canFix(p))
    );
  });

  whatWentWrong(part: PublishPart): string {
    return failureWords(part.target.failureAnalysis);
  }

  /** The server's own words, for folding away under ours. Leaves out what is already on the page. */
  exactMessage(analysis: DeploymentFailureAnalysis | null | undefined, shown: string): string[] {
    return [analysis?.summary, analysis?.errorExcerpt].filter((text): text is string => !!text && text !== shown);
  }

  /** Publishes again: only the part that failed when the rest is fine, otherwise the whole app. */
  tryAgain(): void {
    const deployment = this.deployment();
    if (!deployment || this.busy()) {
      return;
    }
    const failed = this.failedParts();
    if (deployment.status !== DeploymentStatus.Partial || failed.length !== 1 || !failed[0].target.deployTargetId) {
      void this.projectsStore.triggerDeploy(deployment.projectId);
      return;
    }
    this.start(this.api.redeployDeployTarget(deployment.projectId, failed[0].target.deployTargetId, deployment.branch));
  }

  /** Publishes past the check that stopped it (owner decision D-I); the finding is logged, not enforced. */
  publishAnyway(): void {
    const deployment = this.deployment();
    if (!deployment || this.busy()) {
      return;
    }
    this.start(this.api.triggerDeployment(deployment.projectId, deployment.branch, true));
  }

  async goBackAVersion(): Promise<void> {
    const projectId = this.deployment()?.projectId;
    const outcome = await this.store.restore();
    if (!outcome) {
      return;
    }
    if (!outcome.worked) {
      this.toast.error(outcome.message);
      return;
    }
    this.toast.success(outcome.message);
    if (projectId) {
      void this.router.navigate(['/projects', projectId]);
    }
  }

  reconnect(): void {
    const projectId = this.deployment()?.projectId;
    if (!projectId || this.syncing()) {
      return;
    }
    this.syncing.set(true);
    this.api.syncEnvironmentUrls(projectId).subscribe({
      next: (result) => {
        this.syncing.set(false);
        if (result.skipped) {
          this.toast.show(result.skipReason ?? 'There was nothing to reconnect.', 'info');
          return;
        }
        this.toast.success('Your website and server are connected again.');
        this.readConnection(projectId);
      },
      error: (err) => {
        this.syncing.set(false);
        this.toast.error(err?.error?.error?.message ?? 'We could not reconnect them. Try again.');
      }
    });
  }

  private start(request: ReturnType<ApiService['triggerDeployment']>): void {
    const projectId = this.deployment()?.projectId;
    this.starting.set(true);
    request.subscribe({
      next: (response) => void this.router.navigate(['/projects', projectId, 'deploy', response.deploymentId]),
      error: (err) => {
        this.starting.set(false);
        this.toast.error(err?.error?.error?.message ?? 'Publishing did not start. Try again.');
      }
    });
  }

  private follow(deployment: DeploymentDetail | null, complete: boolean): void {
    if (!deployment) {
      this.timer.reset();
      return;
    }
    this.readProject(deployment.projectId);
    if (!complete) {
      if (deployment.startedAt) {
        this.timer.start(deployment.startedAt);
      }
      return;
    }
    this.timer.stop();
    if (this.finishedRead !== deployment.id) {
      this.finishedRead = deployment.id;
      this.readConnection(deployment.projectId);
      this.readEarlier(deployment);
    }
  }

  private readProject(projectId: string): void {
    if (this.projectRead === projectId) {
      return;
    }
    this.projectRead = projectId;
    this.api.getProject(projectId).subscribe({
      next: (project) => {
        this.githubRepoFullName.set(project.githubRepoFullName);
        this.projectName.set(project.name);
      },
      error: () => (this.projectRead = null)
    });
  }

  private readEarlier(deployment: DeploymentDetail): void {
    if (deployment.status === DeploymentStatus.Success) {
      return;
    }
    this.api.listDeployments(deployment.projectId).subscribe({
      next: ({ deployments, hasMore }) => {
        const here = deployments.findIndex((d) => d.id === deployment.id);
        if (this.deployment()?.id !== deployment.id) {
          return;
        }
        // Off the first page means many have been published since. A push with nothing new changed nothing.
        this.superseded.set(here < 0 || deployments.slice(0, here).some((d) => d.status !== DeploymentStatus.Skipped));
        if (here < 0) {
          return;
        }
        this.earlierComplete.set(!hasMore);
        this.earlier.set(deployments.slice(here + 1));
      },
      // Not known, which is not the same as none: the page then says nothing about an earlier version.
      error: () => this.earlier.set(null)
    });
  }

  private readConnection(projectId: string): void {
    this.api.getEnvironmentSyncStatus(projectId).subscribe({
      next: (status) =>
        this.environmentSync.set(
          status.synced && status.lastSyncedAt
            ? {
                lastSyncedAt: status.lastSyncedAt,
                source: status.source ?? 'manual',
                success: status.success ?? false,
                driftDetected: status.driftDetected ?? false,
                resolvedWebsiteUrl: status.resolvedWebsiteUrl,
                resolvedApiUrl: status.resolvedApiUrl,
                verificationMessages: status.verificationMessages ?? [],
                driftDetails: status.driftDetails ?? []
              }
            : null
        ),
      error: () => this.environmentSync.set(null)
    });
  }

  private closedOrUnknown(): ShopSign {
    return this.neverWorked() && !this.superseded() ? ShopSign.Closed : ShopSign.Unknown;
  }

  private whatVisitorsSee(): string {
    if (this.superseded()) {
      return 'You have published again since then. This one is kept as a record.';
    }
    const good = this.lastGood();
    if (good) {
      const when = timeAgo(good.completedAt)?.replace(/^on /, '');
      const version = when ? `the version from ${when}` : 'the version before this one';
      return this.oldVersionUp()
        ? `Your visitors still get ${version}.`
        : `The last one that worked is ${version}. You can go back to it.`;
    }
    return this.neverWorked() ? 'Your app is not online yet.' : 'Here is what got in the way.';
  }

  private whatIsMissing(): string {
    const failed = this.failedParts().map((p) => `the ${p.name.toLowerCase()}`);
    if (failed.length === 0) {
      return 'The parts that are not online yet are marked below.';
    }
    const names = failed.length === 1 ? failed[0] : `${failed.slice(0, -1).join(', ')} and ${failed[failed.length - 1]}`;
    return `${names.charAt(0).toUpperCase()}${names.slice(1)} did not work.`;
  }

  private toPart(target: Target): PublishPart {
    const lines = this.store
      .activity()
      .filter((line) => (line.targetId ? line.targetId === target.id : line.providerName === target.providerName));
    return {
      id: target.id,
      target,
      name: partName(target.role, target.providerName),
      label: this.label(target),
      detail: this.detail(target, lines),
      step: this.step(target),
      lines
    };
  }

  private label(target: Target): string {
    switch (target.status) {
      case DeploymentStatus.Success:
        return 'Online';
      case DeploymentStatus.InProgress:
        return 'Working on it';
      case DeploymentStatus.Failed:
        return 'Did not work';
      case DeploymentStatus.NeedsSettings:
        return 'Needs a setting';
      case DeploymentStatus.WaitingForYou:
        return 'Waiting for you';
      case DeploymentStatus.Skipped:
        return 'Left as it was';
      case DeploymentStatus.Cancelled:
        return 'Stopped';
      default:
        return 'Waiting its turn';
    }
  }

  private detail(target: Target, lines: ActivityLine[]): string | null {
    switch (target.status) {
      case DeploymentStatus.Skipped:
        return target.skipReason ? this.sentence(target.skipReason) : null;
      case DeploymentStatus.WaitingForYou:
        return 'It needs a change to your project that only you can approve.';
      case DeploymentStatus.NeedsSettings: {
        // Only the log names the settings the app asked for.
        const line = [...lines].reverse().find((l) => l.line.startsWith(NEEDS_SETTINGS_MARKER));
        return line ? this.sentence(line.line.slice(NEEDS_SETTINGS_MARKER.length)) : null;
      }
      default:
        return null;
    }
  }

  private step(target: Target): number | null {
    if (target.status === DeploymentStatus.Pending) {
      return -1;
    }
    if (target.status !== DeploymentStatus.InProgress) {
      return null;
    }
    return target.stage === ServiceReleaseStage.Building || target.stage === ServiceReleaseStage.HealthChecking ? 1 : 0;
  }

  private sentence(text: string): string {
    const trimmed = text.trim();
    const capital = trimmed.charAt(0).toUpperCase() + trimmed.slice(1);
    return /[.!?]$/.test(capital) ? capital : `${capital}.`;
  }

  private spell(ms: number): string {
    const seconds = Math.max(0, Math.round(ms / 1000));
    if (seconds < 60) {
      return `${seconds} second${seconds === 1 ? '' : 's'}`;
    }
    const minutes = Math.round(seconds / 60);
    return `${minutes} minute${minutes === 1 ? '' : 's'}`;
  }
}
