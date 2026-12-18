import { Component, OnInit, inject, input, output, signal } from '@angular/core';
import { ApiService } from '../../../../core/services/api.service';
import {
  ReleaseRestoreKind,
  ReleaseSummary,
  ServiceReleases
} from '../../../../core/models/api.models';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { changeTitle } from '../../../../core/utils/change-title';
import { partName } from '../../../../core/utils/part-name';
import { timeAgo } from '../../../../core/utils/publish-state';
import { GO_BACK_CAVEATS, GO_BACK_SETTINGS_UNDONE } from '../../../../core/utils/go-back-warning';

/** How many releases per service the list can show; doc 14's "one click returns to any of the last N". */
const RELEASES_SHOWN = 10;

/** Shown until asked for more: ten each for a website and a server pushed the history off the screen. */
const RELEASES_AT_FIRST = 3;

/**
 * Each service's recent releases, with one click back to any of them (plan 4.8 over 4.7's API).
 * Going back holds automatic deploys and never undoes a migration, so the confirmation says both
 * every time; and it says how the return happens only as far as DeployAt knows — an `unknown`
 * restore kind is named as "could not check", never presented as instant or as a rebuild.
 */
@Component({
  selector: 'app-release-history',
  standalone: true,
  imports: [ButtonComponent, SectionComponent],
  templateUrl: './release-history.component.html',
  styleUrl: './release-history.component.scss'
})
export class ReleaseHistoryComponent implements OnInit {
  readonly projectId = input.required<string>();
  /** The publish a going back started, so the parent can show it. */
  readonly rolledBack = output<string>();

  readonly services = signal<ServiceReleases[]>([]);
  readonly loading = signal(true);
  readonly failedToLoad = signal(false);
  readonly expanded = signal<ReadonlySet<string>>(new Set());
  readonly rollingBackId = signal<string | null>(null);

  private readonly api = inject(ApiService);
  private readonly confirm = inject(ConfirmService);
  private readonly toast = inject(ToastService);

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.api.getReleases(this.projectId()).subscribe({
      next: (response) => {
        this.services.set(response.services ?? []);
        this.failedToLoad.set(false);
        this.loading.set(false);
      },
      error: () => {
        // Kept apart from an empty list: "could not load" is not "no releases yet".
        this.failedToLoad.set(true);
        this.loading.set(false);
      }
    });
  }

  shown(service: ServiceReleases): ReleaseSummary[] {
    return service.releases.slice(0, this.expanded().has(service.deployTargetId) ? RELEASES_SHOWN : RELEASES_AT_FIRST);
  }

  hiddenCount(service: ServiceReleases): number {
    return Math.min(service.releases.length, RELEASES_SHOWN) - this.shown(service).length;
  }

  showAll(service: ServiceReleases): void {
    this.expanded.update(ids => new Set(ids).add(service.deployTargetId));
  }

  hasEarlier(service: ServiceReleases): boolean {
    return service.releases.some(release => !release.isCurrent);
  }

  /** Why an earlier version has no button; it used to have none and say nothing. */
  whyNot(release: ReleaseSummary): string | null {
    return !release.isCurrent && !this.canGoBack(release)
      ? release.restoreReason ?? 'We cannot go back to this one.'
      : null;
  }

  title(release: ReleaseSummary): string {
    return changeTitle(release.commitMessage) ?? (release.commitSha ? `Version ${this.shortSha(release)}` : 'A version without a name');
  }

  serviceLabel(service: ServiceReleases): string {
    return partName(service.role, service.providerName ?? '', 'App');
  }

  shortSha(release: ReleaseSummary): string {
    return release.commitSha?.slice(0, 7) ?? '';
  }

  canGoBack(release: ReleaseSummary): boolean {
    return !release.isCurrent && release.restoreKind !== ReleaseRestoreKind.Unavailable;
  }

  isRollingBack(release: ReleaseSummary): boolean {
    return this.rollingBackId() === release.deploymentTargetId;
  }

  confirmationMessage(service: ServiceReleases, release: ReleaseSummary): string {
    const part = this.serviceLabel(service).toLowerCase();
    return [
      `The ${part} goes back to “${this.title(release)}”, published ${this.relativeTime(release.createdAt)}.`,
      // Each part goes back by itself, and two parts of different ages can stop understanding each other.
      this.services().length > 1 ? 'The other parts stay on the version they have now.' : null,
      release.hasEnvSnapshot ? GO_BACK_SETTINGS_UNDONE : null,
      GO_BACK_CAVEATS,
      this.restoreSentence(release.restoreKind)
    ].filter(Boolean).join('\n');
  }

  async goBack(service: ServiceReleases, release: ReleaseSummary): Promise<void> {
    if (this.rollingBackId() || !this.canGoBack(release)) {
      return;
    }
    const confirmed = await this.confirm.ask({
      title: 'Go back to this version?',
      message: this.confirmationMessage(service, release),
      confirmLabel: 'Go back'
    });
    if (!confirmed) {
      return;
    }

    this.rollingBackId.set(release.deploymentTargetId);
    this.api.rollbackRelease(release.deploymentTargetId).subscribe({
      next: (response) => {
        this.rollingBackId.set(null);
        this.toast.success(`Going back to “${this.title(release)}”.`);
        this.rolledBack.emit(response.deploymentId);
      },
      error: (err) => {
        this.rollingBackId.set(null);
        this.toast.error(err?.error?.error?.message ?? 'Could not go back to that version.');
      }
    });
  }

  relativeTime(value?: string | null): string {
    return timeAgo(value) ?? 'just now';
  }

  formatWhen(value?: string | null): string {
    return value ? new Date(value).toLocaleString() : '';
  }

  private restoreSentence(kind: ReleaseRestoreKind): string {
    switch (kind) {
      case ReleaseRestoreKind.Instant:
        return 'We still have this version, so it only takes a moment.';
      case ReleaseRestoreKind.Rebuild:
        return 'This version has to be built again, so it takes as long as a publish.';
      default:
        return 'We could not check whether this version was kept, so it may have to be built again.';
    }
  }
}
