import { Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Router, RouterLink } from '@angular/router';
import { EMPTY, Subscription, catchError, exhaustMap, timer } from 'rxjs';
import { isAppLogoId } from '../core/constants/app-logos';
import { FleetCheckState, FleetHealthResponse, FleetProjectHealth } from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { checkKind, checkSince, checkWords } from '../core/utils/check-words';
import { timeAgo } from '../core/utils/publish-state';
import { AppLogoComponent } from '../shared/app-logo/app-logo.component';
import { EmptyStateComponent } from '../shared/empty-state/empty-state.component';
import { OperationProgressComponent } from '../shared/operation-progress/operation-progress.component';
import { ButtonComponent } from '../shared/ui/button/button.component';
import { SectionComponent } from '../shared/ui/section/section.component';

/** How one app is doing, worst first: the list is in this order. */
export enum AppHealth {
  Broken = 'broken',
  WorthALook = 'worth-a-look',
  CouldNotCheck = 'could-not-check',
  /** Something was looked at and fine, something could not be looked at. */
  PartlyChecked = 'partly-checked',
  Fine = 'fine',
  NotOnline = 'not-online',
  NotChecked = 'not-checked'
}

/** What the page is doing about "Check everything now". */
export enum SweepState {
  Idle = 'idle',
  Running = 'running',
  /** It did not finish while we watched. It goes on without this page. */
  Slow = 'slow',
  Failed = 'failed'
}

interface AppRow {
  id: string;
  name: string;
  logoKey: string | null;
  initial: string;
  health: AppHealth;
  /** What is wrong, one line each. */
  problems: string[];
  /** How many more problems there are than `problems` holds. */
  more: number;
  /** The sentence for an app without problems to list. */
  story: string | null;
  needsLook: boolean;
}

const ORDER = Object.values(AppHealth);
const PROBLEMS_SHOWN = 3;
const READ_EVERY_MS = 4_000;
const WATCH_FOR_MS = 180_000;
const LATE_AFTER_MS = 3 * 3_600_000;

/**
 * Every app on one page: which one needs somebody, and what is wrong with it. What to do about it lives on
 * the app's Troubleshoot page, so this page names the problem and leads there.
 *
 * A check that failed and a check that could not run are never the same answer here: the first is about the
 * app, the second about us.
 */
@Component({
  selector: 'app-fleet-health',
  standalone: true,
  imports: [RouterLink, AppLogoComponent, ButtonComponent, EmptyStateComponent, OperationProgressComponent, SectionComponent],
  templateUrl: './fleet-health.component.html',
  styleUrl: './fleet-health.component.scss'
})
export class FleetHealthComponent {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  readonly AppHealth = AppHealth;
  readonly SweepState = SweepState;

  readonly loading = signal(true);
  readonly loadFailed = signal(false);
  readonly sweep = signal(SweepState.Idle);
  readonly lastSweepAt = signal<string | null>(null);
  readonly projects = signal<FleetProjectHealth[]>([]);

  /** When each app was last checked as the sweep was asked for; an app is done once its time has moved. */
  private readonly before = signal<ReadonlyMap<string, string | null>>(new Map());
  private watching?: Subscription;

  readonly rows = computed(() =>
    this.projects()
      .map(toRow)
      .sort((a, b) => ORDER.indexOf(a.health) - ORDER.indexOf(b.health) || a.name.localeCompare(b.name))
  );

  readonly verdict = computed((): AppHealth => {
    const rows = this.rows();
    const has = (health: AppHealth) => rows.some((row) => row.health === health);
    if (has(AppHealth.Broken)) {
      return AppHealth.Broken;
    }
    if (has(AppHealth.WorthALook)) {
      return AppHealth.WorthALook;
    }
    if (has(AppHealth.Fine) || has(AppHealth.PartlyChecked)) {
      return has(AppHealth.CouldNotCheck) || has(AppHealth.PartlyChecked) ? AppHealth.PartlyChecked : AppHealth.Fine;
    }
    return rows[0]?.health ?? AppHealth.NotChecked;
  });

  readonly headline = computed(() => {
    const total = this.rows().length;
    const count = (health: AppHealth) => this.rows().filter((row) => row.health === health).length;
    switch (this.verdict()) {
      case AppHealth.Broken:
        return total === 1 ? 'Your app needs fixing.' : `${count(AppHealth.Broken)} of your ${total} apps ${count(AppHealth.Broken) === 1 ? 'needs' : 'need'} fixing.`;
      case AppHealth.WorthALook:
        return total === 1
          ? 'Nothing is broken, but your app is worth a look.'
          : `Nothing is broken. ${count(AppHealth.WorthALook)} of your ${total} apps ${count(AppHealth.WorthALook) === 1 ? 'is' : 'are'} worth a look.`;
      case AppHealth.PartlyChecked:
        return 'What we could check is fine. We could not check everything.';
      case AppHealth.CouldNotCheck:
        return total === 1
          ? 'We could not check your app this time. That says nothing about the app itself.'
          : 'We could not check your apps this time. That says nothing about the apps themselves.';
      case AppHealth.Fine:
        return 'We found nothing wrong.';
      case AppHealth.NotOnline:
        return 'Nothing is online yet, so there is nothing to look at.';
      default:
        return 'We have not looked yet. Press “Check everything now”.';
    }
  });

  /** Beside a broken app, an app we could not see is easy to miss and easy to mistake for a broken one. */
  readonly alsoUnchecked = computed(() => {
    const unseen = this.rows().filter((row) => row.health === AppHealth.CouldNotCheck).length;
    const told = this.verdict() === AppHealth.Broken || this.verdict() === AppHealth.WorthALook;
    return told && unseen > 0 ? `We could not check ${unseen === 1 ? 'one other' : `${unseen} others`}.` : null;
  });

  readonly lastLooked = computed(() => {
    const at = this.lastSweepAt();
    const when = timeAgo(at);
    if (!at || !when) {
      return null;
    }
    return Date.now() - new Date(at).getTime() > LATE_AFTER_MS
      ? `We last looked ${when}. It is normally every hour, so things may have changed since.`
      : `We last looked ${when}.`;
  });

  readonly sweepLabel = computed(() => {
    const before = this.before();
    const done = this.projects().filter((project) => this.isDone(project)).length;
    return before.size > 1 && done > 0
      ? `Checking your apps: ${done} of ${before.size} done.`
      : 'Checking your apps. This can take a few minutes.';
  });

  constructor() {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.loadFailed.set(false);
    this.api
      .getFleetHealth()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (response) => {
          this.show(response);
          this.loading.set(false);
          if (this.sweep() === SweepState.Slow) {
            this.sweep.set(SweepState.Idle);
          }
        },
        error: () => {
          this.loadFailed.set(true);
          this.loading.set(false);
        }
      });
  }

  /**
   * The server answers as soon as the work is queued. The page used to stop there, so pressing the button
   * changed nothing on it, and the only way to see an answer was to guess when to reload.
   */
  sweepNow(): void {
    if (this.sweep() === SweepState.Running) {
      return;
    }
    const checked = this.projects().filter((project) => project.lastCheckedAt);
    this.before.set(
      new Map((checked.length ? checked : this.projects()).map((project) => [project.projectId, project.lastCheckedAt ?? null]))
    );
    this.sweep.set(SweepState.Running);
    this.api
      .runFleetSweep()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({ next: () => this.watch(), error: () => this.sweep.set(SweepState.Failed) });
  }

  addApp(): void {
    void this.router.navigate(['/projects/new']);
  }

  private watch(): void {
    const started = Date.now();
    this.watching?.unsubscribe();
    this.watching = timer(READ_EVERY_MS, READ_EVERY_MS)
      .pipe(
        // One answer that did not arrive is not the end of it; the next one is four seconds away.
        exhaustMap(() => this.api.getFleetHealth().pipe(catchError(() => EMPTY))),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe((response) => {
        this.show(response);
        if (this.projects().filter((project) => this.isDone(project)).length >= this.before().size) {
          this.stop(SweepState.Idle);
        }
      });
    // Its own clock, so it also ends when every answer fails to arrive.
    this.watching.add(
      timer(WATCH_FOR_MS)
        .pipe(takeUntilDestroyed(this.destroyRef))
        .subscribe(() => this.stop(SweepState.Slow))
    );
  }

  private stop(state: SweepState): void {
    this.watching?.unsubscribe();
    this.sweep.set(state);
  }

  private isDone(project: FleetProjectHealth): boolean {
    const before = this.before();
    return before.has(project.projectId) && !!project.lastCheckedAt && project.lastCheckedAt !== before.get(project.projectId);
  }

  private show(response: FleetHealthResponse): void {
    this.projects.set(response.projects);
    this.lastSweepAt.set(response.lastSweepAt ?? null);
  }
}

function toRow(project: FleetProjectHealth): AppRow {
  const health = healthOf(project);
  const problems = [...withStatus(project, 'failed'), ...withStatus(project, 'warning')].map((check) => words(check).title);
  return {
    id: project.projectId,
    name: project.name,
    logoKey: isAppLogoId(project.logoKey) ? project.logoKey! : null,
    initial: project.name.trim().charAt(0).toUpperCase(),
    health,
    problems: problems.slice(0, PROBLEMS_SHOWN),
    more: Math.max(0, problems.length - PROBLEMS_SHOWN),
    story: storyOf(project, health),
    needsLook: health === AppHealth.Broken || health === AppHealth.WorthALook || health === AppHealth.CouldNotCheck || health === AppHealth.PartlyChecked
  };
}

function healthOf(project: FleetProjectHealth): AppHealth {
  if (project.failed > 0) {
    return AppHealth.Broken;
  }
  if (project.warning > 0) {
    return AppHealth.WorthALook;
  }
  if (project.checks.some((check) => checkKind(check.checkId) === 'deployment.never_succeeded' && check.status === 'inconclusive')) {
    return AppHealth.NotOnline;
  }
  if (project.inconclusive > 0) {
    return project.passed > 0 ? AppHealth.PartlyChecked : AppHealth.CouldNotCheck;
  }
  return project.passed > 0 ? AppHealth.Fine : AppHealth.NotChecked;
}

function storyOf(project: FleetProjectHealth, health: AppHealth): string | null {
  const unseen = withStatus(project, 'inconclusive');
  switch (health) {
    case AppHealth.Broken:
    case AppHealth.WorthALook:
      return null;
    case AppHealth.CouldNotCheck:
      return [words(unseen[0]).meaning, unseen.length === 1 ? checkSince(unseen[0]) : null].filter(Boolean).join(' ');
    case AppHealth.PartlyChecked:
      return `What we could check is fine. We could not check ${unseen.length === 1 ? 'one thing' : `${unseen.length} things`}.`;
    case AppHealth.Fine:
      return 'Nothing wrong.';
    case AppHealth.NotOnline:
      return 'Publish it, and we start looking after it.';
    default:
      return 'We have not looked at it yet.';
  }
}

function withStatus(project: FleetProjectHealth, status: FleetCheckState['status']): FleetCheckState[] {
  return project.checks.filter((check) => check.status === status);
}

function words(check: FleetCheckState) {
  return checkWords(check, check.target === 'website' || check.target === 'server' ? check.target : 'app');
}
