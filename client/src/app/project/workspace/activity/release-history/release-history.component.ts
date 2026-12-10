import { Component, OnInit, inject, input, output, signal } from '@angular/core';
import { ApiService } from '../../../../core/services/api.service';
import {
  DeploymentPartRole,
  ReleaseRestoreKind,
  ReleaseSummary,
  ServiceReleases
} from '../../../../core/models/api.models';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { GO_BACK_CAVEATS, GO_BACK_SETTINGS_UNDONE } from '../../../../core/utils/go-back-warning';

/** How many releases per service the list shows; doc 14's "one click returns to any of the last N". */
const RELEASES_SHOWN = 10;

/**
 * Each service's recent releases, with one click back to any of them (plan 4.8 over 4.7's API).
 * Going back holds automatic deploys and never undoes a migration, so the confirmation says both
 * every time; and it says how the return happens only as far as DeployAt knows — an `unknown`
 * restore kind is named as "could not check", never presented as instant or as a rebuild.
 */
@Component({
  selector: 'app-release-history',
  standalone: true,
  imports: [ButtonComponent],
  templateUrl: './release-history.component.html',
  styleUrl: './release-history.component.scss'
})
export class ReleaseHistoryComponent implements OnInit {
  readonly projectId = input.required<string>();
  /** Emitted after a rollback was accepted, so the parent can refresh what it shows. */
  readonly rolledBack = output<void>();

  readonly services = signal<ServiceReleases[]>([]);
  readonly loading = signal(true);
  readonly failedToLoad = signal(false);
  readonly rollingBackId = signal<string | null>(null);

  private readonly api = inject(ApiService);
  private readonly confirm = inject(ConfirmService);
  private readonly toast = inject(ToastService);

  ngOnInit(): void {
    this.load();
  }

  load(): void {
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
    return service.releases.slice(0, RELEASES_SHOWN);
  }

  serviceLabel(service: ServiceReleases): string {
    switch (service.role) {
      case DeploymentPartRole.Website:
        return 'Website';
      case DeploymentPartRole.Server:
        return 'Server';
      case DeploymentPartRole.Database:
        return 'Database';
      case DeploymentPartRole.Storage:
        return 'Storage';
      default:
        return 'Service';
    }
  }

  shortSha(release: ReleaseSummary): string {
    return release.commitSha ? release.commitSha.slice(0, 7) : 'unknown commit';
  }

  canGoBack(release: ReleaseSummary): boolean {
    return !release.isCurrent && release.restoreKind !== ReleaseRestoreKind.Unavailable;
  }

  isRollingBack(release: ReleaseSummary): boolean {
    return this.rollingBackId() === release.deploymentTargetId;
  }

  confirmationMessage(service: ServiceReleases, release: ReleaseSummary): string {
    const warning = `${this.serviceLabel(service)} goes back to ${this.shortSha(release)}. ${GO_BACK_CAVEATS}`;
    const settings = release.hasEnvSnapshot ? ` ${GO_BACK_SETTINGS_UNDONE}` : '';
    return `${warning}${settings} ${this.restoreSentence(release.restoreKind)}`;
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
      next: () => {
        this.rollingBackId.set(null);
        this.toast.success(`${this.serviceLabel(service)} is going back to ${this.shortSha(release)}.`);
        this.load();
        this.rolledBack.emit();
      },
      error: (err) => {
        this.rollingBackId.set(null);
        this.toast.error(err?.error?.error?.message ?? 'Could not go back to that version.');
      }
    });
  }

  relativeTime(value?: string | null): string {
    if (!value) {
      return 'just now';
    }
    const seconds = Math.round((Date.now() - new Date(value).getTime()) / 1000);
    if (seconds < 45) {
      return 'just now';
    }
    const minutes = Math.round(seconds / 60);
    if (minutes < 60) {
      return `${minutes}m ago`;
    }
    const hours = Math.round(minutes / 60);
    if (hours < 24) {
      return `${hours}h ago`;
    }
    const days = Math.round(hours / 24);
    if (days < 7) {
      return `${days}d ago`;
    }
    return new Date(value).toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' });
  }

  formatWhen(value?: string | null): string {
    return value ? new Date(value).toLocaleString() : '';
  }

  private restoreSentence(kind: ReleaseRestoreKind): string {
    switch (kind) {
      case ReleaseRestoreKind.Instant:
        return 'Coolify still has this version, so it is instant.';
      case ReleaseRestoreKind.Rebuild:
        return 'This version is rebuilt from its commit, which takes as long as a deploy.';
      default:
        return 'DeployAt could not check whether Coolify kept this version.';
    }
  }
}
