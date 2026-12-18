import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { ApiService } from '../../../../core/services/api.service';
import {
  DeploymentPartRole,
  DeploymentStatus,
  FleetCheckState,
  FleetProjectHealth,
  VerificationSuggestedAction
} from '../../../../core/models/api.models';
import { CheckWords, checkKind, checkSince, checkWords } from '../../../../core/utils/check-words';
import { partName } from '../../../../core/utils/part-name';
import { timeAgo } from '../../../../core/utils/publish-state';
import { parseTargetConfig } from '../../../../core/utils/target-config';
import { DeploymentRepoChangesFlowComponent } from '../../../../shared/deployment-repo-changes-flow/deployment-repo-changes-flow.component';
import { ActivityLine } from '../../../../shared/live-log-panel/live-log-panel.component';
import { OperationProgressComponent } from '../../../../shared/operation-progress/operation-progress.component';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from '../../project-workspace-context.service';

/** What the user can do about one finding. */
export enum CheckRemedy {
  /** Tell the website and the server again where the other one is. */
  Connect = 'connect',
  /** Publish the one part it is about. */
  PublishPart = 'publish-part',
  PublishAll = 'publish-all',
  Settings = 'settings',
  Connections = 'connections',
  Domains = 'domains'
}

interface Finding {
  check: FleetCheckState;
  words: CheckWords;
  /** "We first saw this 2 days ago." */
  since: string | null;
  remedy: CheckRemedy | null;
  /** The project's part a `PublishPart` remedy publishes. */
  partId: string | null;
  partName: string;
  canAskClaude: boolean;
}

type Verdict = 'bad' | 'waiting' | 'good' | 'unknown' | 'none';

/** The checks that open the live app; only those know which files a fix would be in. */
const CLAUDE_CAN_READ = new Set(['website', 'server', 'connection']);

/**
 * What is wrong with the app right now, in the order a worried person wants it: the verdict, what is
 * broken and what to press, what we could not look at, and the rest folded away.
 *
 * It starts from what the hourly look already found. The page used to open on "Not checked yet on this
 * visit" for someone who had just pressed "See what is wrong", and its own button ran only the checks
 * that open the app, so a missing setting or a crash in the log never showed here at all.
 */
@Component({
  selector: 'app-checks',
  standalone: true,
  imports: [RouterLink, ButtonComponent, DeploymentRepoChangesFlowComponent, OperationProgressComponent, SectionComponent],
  templateUrl: './app-checks.component.html',
  styleUrl: './app-checks.component.scss'
})
export class AppChecksComponent {
  readonly context = inject(ProjectWorkspaceContext);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly toast = inject(ToastService);

  readonly LoadState = LoadState;
  readonly CheckRemedy = CheckRemedy;

  readonly state = signal(LoadState.Loading);
  readonly health = signal<FleetProjectHealth | null>(null);
  readonly checking = signal(false);
  readonly checkFailed = signal(false);
  /** The finding whose button is working. */
  readonly busy = signal<string | null>(null);

  private readonly findings = computed(() => (this.health()?.checks ?? []).map((check) => this.toFinding(check)));

  readonly broken = computed(() => this.findings().filter((f) => f.check.status === 'failed'));
  readonly worthALook = computed(() => this.findings().filter((f) => f.check.status === 'warning'));
  readonly unchecked = computed(() => this.findings().filter((f) => f.check.status === 'inconclusive'));
  readonly fine = computed(() => this.findings().filter((f) => f.check.status === 'passed'));
  readonly problems = computed(() => [...this.broken(), ...this.worthALook()]);

  /** An app that never went online has nothing to open; its unanswered checks are not news. */
  readonly neverOnline = computed(
    () => !this.context.published() && this.context.deploymentsState() === LoadState.Ready
  );

  readonly verdict = computed((): Verdict => {
    if (this.findings().length === 0 || (this.neverOnline() && this.problems().length === 0)) {
      return 'none';
    }
    if (this.broken().length > 0) {
      return 'bad';
    }
    if (this.worthALook().length > 0) {
      return 'waiting';
    }
    return this.unchecked().length > 0 ? 'unknown' : 'good';
  });

  readonly headline = computed(() => {
    const broken = this.broken().length;
    const worthALook = this.worthALook().length;
    switch (this.verdict()) {
      case 'bad':
        return broken === 1 ? 'One thing needs fixing.' : `${broken} things need fixing.`;
      case 'waiting':
        return `Nothing is broken. ${worthALook === 1 ? 'One thing is' : `${worthALook} things are`} worth a look.`;
      case 'unknown':
        return this.fine().length > 0
          ? 'What we could check is fine. We could not check everything.'
          : 'We could not check your app this time. That says nothing about the app itself.';
      case 'good':
        return 'We found nothing wrong.';
      default:
        return this.neverOnline()
          ? 'Your app is not online yet, so there is nothing to look at. Publish it first.'
          : 'We have not looked at this app yet. Press “Check it now”.';
    }
  });

  readonly lastLooked = computed(() => {
    const when = this.verdict() === 'none' ? null : timeAgo(this.health()?.lastCheckedAt);
    return when ? `We looked ${when}, and we look again every hour.` : null;
  });

  /** A publish that finished after the last look may already have fixed what is listed. */
  readonly outOfDate = computed(() => {
    const looked = this.health()?.lastCheckedAt;
    const published = this.context.latestDeployment()?.completedAt;
    return !!looked && !!published && new Date(published) > new Date(looked);
  });

  readonly owner = computed(() => this.context.project()?.githubRepoFullName.split('/')[0] ?? '');
  readonly repo = computed(() => this.context.project()?.githubRepoFullName.split('/')[1] ?? '');

  /** The publish a fix is written for: the one the look was about, else the newest that put something online. */
  private readonly deploymentId = computed(
    () =>
      this.context.project()?.health?.deploymentId ??
      this.context
        .deployments()
        .find((d) => d.status === DeploymentStatus.Success || d.status === DeploymentStatus.Partial)?.id ??
      null
  );

  private readonly parts = computed(() =>
    (this.context.project()?.targets ?? []).map((target) => {
      const role = parseTargetConfig(target.config).role ?? null;
      return { id: target.id ?? null, role, name: partName(role, target.providerName) };
    })
  );

  constructor() {
    effect(() => {
      const id = this.context.project()?.id;
      untracked(() => {
        if (id && this.health()?.projectId !== id) {
          this.load();
        }
      });
    });
  }

  load(): void {
    const id = this.context.projectId();
    if (!id) {
      return;
    }
    this.state.set(LoadState.Loading);
    this.read(id);
  }

  checkNow(): void {
    const id = this.context.projectId();
    if (!id || this.checking()) {
      return;
    }
    this.checking.set(true);
    this.checkFailed.set(false);
    this.api.verifyProjectNow(id).subscribe({
      next: () => this.read(id),
      error: () => {
        this.checking.set(false);
        this.checkFailed.set(true);
      }
    });
  }

  remedyLabel(finding: Finding): string {
    switch (finding.remedy) {
      case CheckRemedy.Connect:
        return 'Connect them again';
      case CheckRemedy.PublishPart:
        return `Publish the ${finding.partName.toLowerCase()} again`;
      default:
        return 'Publish again';
    }
  }

  /** Where a remedy that is a page of its own lives; null for the ones that are a button. */
  remedyLink(finding: Finding): { path: string[]; fragment?: string; label: string } | null {
    const id = this.context.projectId() ?? '';
    switch (finding.remedy) {
      case CheckRemedy.Settings:
        return { path: ['/projects', id, 'settings'], fragment: 'needed-settings', label: 'Add it in Settings' };
      case CheckRemedy.Connections:
        return { path: ['/settings/connections'], label: 'Connect it again' };
      case CheckRemedy.Domains:
        return { path: ['/projects', id, 'domains'], label: 'See your web addresses' };
      default:
        return null;
    }
  }

  apply(finding: Finding): void {
    const id = this.context.projectId();
    if (!id || this.busy()) {
      return;
    }
    switch (finding.remedy) {
      case CheckRemedy.Connect:
        this.connect(id, finding);
        break;
      case CheckRemedy.PublishPart:
        this.publishPart(id, finding);
        break;
      case CheckRemedy.PublishAll:
        this.context.publish();
        break;
    }
  }

  claudeLines(finding: Finding): ActivityLine[] {
    return [finding.check.label, finding.check.message, finding.check.url ?? '']
      .filter((line) => line.length > 0)
      .map((line, sequence) => ({ providerName: 'health', sequence, line }));
  }

  /** Kept per finding: a new function on every change detection would be a new input each time. */
  readonly claudeRunners = computed(() => {
    const deploymentId = this.deploymentId();
    return new Map(
      this.problems()
        .filter((f) => f.canAskClaude && deploymentId)
        .map((f) => [f.check.checkId, () => this.api.generateVerificationFix(deploymentId!, f.check.checkId)] as const)
    );
  });

  private read(id: string): void {
    this.api.getFleetHealth().subscribe({
      next: (response) => {
        if (this.context.projectId() !== id) {
          return;
        }
        const mine = response.projects.find((p) => p.projectId === id) ?? null;
        this.health.set(mine);
        this.state.set(LoadState.Ready);
        this.checking.set(false);
        this.shareWithOverview(mine);
      },
      error: () => {
        if (this.context.projectId() !== id) {
          return;
        }
        // A look that ran but could not be read back must not pass for the old one still being true.
        this.state.set(LoadState.Failed);
        this.checking.set(false);
      }
    });
  }

  /** Overview shows the same look; without this it kept saying what was true when the page opened. */
  private shareWithOverview(mine: FleetProjectHealth | null): void {
    if (!mine?.lastCheckedAt) {
      return;
    }
    this.context.project.update(
      (project) =>
        project && {
          ...project,
          health: {
            ...project.health,
            lastCheckedAt: mine.lastCheckedAt!,
            status: mine.status,
            summary: mine.summary ?? undefined,
            passedChecks: mine.passed,
            totalChecks: mine.passed + mine.failed + mine.warning + mine.inconclusive
          }
        }
    );
  }

  private connect(id: string, finding: Finding): void {
    this.busy.set(finding.check.checkId);
    this.api.syncEnvironmentUrls(id).subscribe({
      next: (result) => {
        this.busy.set(null);
        if (result.skipped) {
          this.toast.show(result.skipReason ?? 'There was nothing to connect.');
          return;
        }
        this.toast.success('Your website and server are connected again. Check again in a minute or two.');
      },
      error: (err) => {
        this.busy.set(null);
        this.toast.error(err?.error?.error?.message ?? 'We could not connect your website and server.');
      }
    });
  }

  private publishPart(id: string, finding: Finding): void {
    if (!finding.partId) {
      return;
    }
    this.busy.set(finding.check.checkId);
    this.api.redeployDeployTarget(id, finding.partId, this.context.project()?.defaultBranch).subscribe({
      next: (response) => {
        this.busy.set(null);
        void this.router.navigate(['/projects', id, 'deploy', response.deploymentId]);
      },
      error: (err) => {
        this.busy.set(null);
        this.toast.error(err?.error?.error?.message ?? `We could not publish the ${finding.partName.toLowerCase()}.`);
      }
    });
  }

  private toFinding(check: FleetCheckState): Finding {
    const part = this.partOf(check);
    const remedy = this.remedyFor(check, part?.id ?? null);
    const problem = check.status === 'failed' || check.status === 'warning';
    return {
      check,
      words: checkWords(check, part?.name ?? 'app'),
      since: checkSince(check),
      remedy: problem ? remedy : null,
      partId: part?.id ?? null,
      partName: part?.name ?? 'App',
      // The server's own rule (DeploymentVerificationCheckMetadata): publishing again is not a code change.
      canAskClaude:
        problem &&
        CLAUDE_CAN_READ.has(check.target) &&
        check.suggestedAction !== VerificationSuggestedAction.RedeployWebsite &&
        check.suggestedAction !== VerificationSuggestedAction.RedeployServer
    };
  }

  private partOf(check: FleetCheckState) {
    const parts = this.parts();
    const named = [check.deployTargetId, check.checkId.split(':').pop()];
    const byId = parts.find((p) => !!p.id && named.includes(p.id));
    if (byId) {
      return byId;
    }
    const role =
      check.target === 'website' || check.suggestedAction === VerificationSuggestedAction.RedeployWebsite
        ? DeploymentPartRole.Website
        : check.target === 'server' || check.suggestedAction === VerificationSuggestedAction.RedeployServer
          ? DeploymentPartRole.Server
          : null;
    return role ? parts.find((p) => p.name === partName(role, '')) : undefined;
  }

  /**
   * By the kind of check first: a refused sign-in to Coolify and a server that turns the website away both
   * ask to "reconnect", and only one of them is fixed by telling the parts about each other.
   */
  private remedyFor(check: FleetCheckState, partId: string | null): CheckRemedy | null {
    switch (checkKind(check.checkId)) {
      case 'config.required':
        return CheckRemedy.Settings;
      case 'config.drift':
        return CheckRemedy.PublishAll;
      case 'provider.connection':
        return CheckRemedy.Connections;
      case 'domain.certificate':
      case 'domain.dns':
        return CheckRemedy.Domains;
    }
    switch (check.suggestedAction) {
      case VerificationSuggestedAction.Reconnect:
        return this.hasBothParts() ? CheckRemedy.Connect : null;
      case VerificationSuggestedAction.RedeployWebsite:
      case VerificationSuggestedAction.RedeployServer:
        return partId ? CheckRemedy.PublishPart : CheckRemedy.PublishAll;
      default:
        return null;
    }
  }

  private hasBothParts(): boolean {
    const names = this.parts().map((p) => p.name);
    return names.includes('Website') && names.includes('Server');
  }
}
