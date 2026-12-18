import { DatePipe } from '@angular/common';
import { Component, Input, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/services/api.service';
import {
  DnsZoneUsability,
  DomainOptions,
  DomainSource,
  DomainStatus,
  ProjectDomain,
  ProviderName,
} from '../../core/models/api.models';
import { providerLabel } from '../../core/utils/target-config';
import { DnsConnectComponent } from '../../shared/dns-connect/dns-connect.component';
import { DnsZoneListComponent } from '../../shared/dns-connect/dns-zone-list.component';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { SectionComponent } from '../../shared/ui/section/section.component';
import { LoadState } from '../workspace/project-workspace-context.service';
import { DomainBuyComponent } from './domain-buy.component';

/** How a status should read to someone who has never set up an address. */
interface StatusPresentation {
  label: string;
  tone: 'working' | 'live' | 'attention' | 'unknown';
}

/** The record is ours to ask for only while the address does not lead here yet. */
const NEEDS_RECORD = [DomainStatus.DnsPending, DomainStatus.DnsFailed, DomainStatus.DnsUnverifiable];

@Component({
  selector: 'app-domain-panel',
  standalone: true,
  imports: [
    DatePipe,
    FormsModule,
    ButtonComponent,
    SectionComponent,
    DnsConnectComponent,
    DnsZoneListComponent,
    DomainBuyComponent,
  ],
  templateUrl: './domain-panel.component.html',
  styleUrl: './domain-panel.component.scss',
})
export class DomainPanelComponent implements OnInit, OnDestroy {
  /** The server's own steps are ten seconds apart at their fastest. */
  static readonly LookAgainMs = 10_000;

  @Input({ required: true }) projectId!: string;

  /** The part of the project a new domain attaches to — one deployed application. */
  @Input({ required: true }) deployTargetId!: string;

  /** Where that part runs. Only Coolify can be given an address of one's own (IApplicationDomainAssignment). */
  @Input() providerName: string = ProviderName.Coolify;

  private readonly api = inject(ApiService);
  private readonly confirm = inject(ConfirmService);

  readonly LoadState = LoadState;

  readonly domains = signal<ProjectDomain[]>([]);
  readonly state = signal(LoadState.Loading);
  readonly options = signal<DomainOptions | null>(null);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly copied = signal<string | null>(null);
  /** The address whose own button is working. */
  readonly busyId = signal<string | null>(null);

  typedDomain = '';

  private lookAgain: ReturnType<typeof setTimeout> | null = null;
  private gone = false;

  /**
   * Keyed on real usability, not on a writable flag. The previous `canWrite` came from a field
   * Cloudflare does not populate for API tokens and defaulted to true when absent, so a zone whose
   * registrar had not delegated yet made this panel promise DeployAI would handle the DNS — and
   * then silently not.
   */
  readonly readyZones = computed(() =>
    (this.options()?.zones ?? []).filter((zone) => zone.usability === DnsZoneUsability.Ready)
  );
  readonly canWriteRecords = computed(() => this.readyZones().length > 0);

  /** Connected, but nothing in it can be used yet. Each says what is in the way. */
  readonly stuckZones = computed(() =>
    (this.options()?.zones ?? []).filter((zone) => zone.usability !== DnsZoneUsability.Ready)
  );

  /** Named, because "we'll point the domain for you" is true for these and for no other name. */
  readonly readyNames = computed(() => {
    const names = this.readyZones().map((zone) => zone.name);
    return names.length > 1 ? `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}` : (names[0] ?? '');
  });

  /**
   * Whether the answer about zones has arrived — either a list, or a failure to fetch one.
   *
   * Not the same question as "are there no zones", and the offer below depends on the difference:
   * until this is true the panel has simply not heard yet, and treating that as "no DNS account"
   * flashes the whole connect offer at someone who already has one before snatching it away.
   * A failed lookup counts as heard, because the alternative — hiding the offer whenever that call
   * fails — sends a user with no DNS account off to edit records by hand, which is worse than
   * offering a connection to someone who already has one.
   */
  readonly zonesAreKnown = signal(false);

  get canHaveOwnAddress(): boolean {
    return this.providerName === ProviderName.Coolify;
  }

  get host(): string {
    return providerLabel(this.providerName);
  }

  ngOnInit(): void {
    this.refresh();
    if (!this.canHaveOwnAddress) {
      return;
    }
    this.api.getDomainOptions(this.projectId).subscribe({
      next: (options) => {
        this.options.set(options);
        this.zonesAreKnown.set(true);
      },
      // Suggestions are a convenience; failing to load them must not block adding a domain.
      error: () => {
        this.options.set(null);
        this.zonesAreKnown.set(true);
      },
    });
  }

  ngOnDestroy(): void {
    this.gone = true;
    this.stopLooking();
  }

  /** Re-read the options so the panel switches from "add this record yourself" to automatic. */
  onDnsConnected(): void {
    this.api.getDomainOptions(this.projectId).subscribe({
      next: (options) => this.options.set(options),
      error: () => undefined,
    });
  }

  /** A bought domain is already attached server-side; reload so it appears moving through setup. */
  onDomainBought(): void {
    this.refresh();
    this.onDnsConnected();
  }

  refresh(): void {
    if (this.state() === LoadState.Failed) {
      this.state.set(LoadState.Loading);
    }
    this.read();
  }

  private read(): void {
    this.stopLooking();
    this.api.getDomains(this.projectId).subscribe({
      next: (domains) => {
        this.domains.set(domains);
        this.state.set(LoadState.Ready);
        this.keepLooking();
      },
      error: () => {
        // One missed look leaves the list as it was; only a first load has nothing to show.
        if (this.state() === LoadState.Ready) {
          this.keepLooking();
        } else {
          this.state.set(LoadState.Failed);
        }
      },
    });
  }

  /**
   * Setting an address up takes minutes and happens on the server. The page used to show the first
   * step until it was reloaded by hand, so "Getting ready" looked like something that had got stuck.
   */
  private keepLooking(): void {
    this.stopLooking();
    if (!this.gone && this.domains().some((domain) => this.presentation(domain.status).tone === 'working')) {
      this.lookAgain = setTimeout(() => this.read(), DomainPanelComponent.LookAgainMs);
    }
  }

  private stopLooking(): void {
    if (this.lookAgain !== null) {
      clearTimeout(this.lookAgain);
      this.lookAgain = null;
    }
  }

  useSuggested(): void {
    const suggested = this.options()?.suggestedSubdomain;
    if (suggested) {
      this.typedDomain = suggested;
      this.add();
    }
  }

  add(): void {
    const domain = this.typedDomain.trim();
    if (!domain || this.busy()) {
      return;
    }

    this.busy.set(true);
    this.error.set(null);
    this.api
      .attachDomain(this.projectId, { deployTargetId: this.deployTargetId, domain })
      .subscribe({
        next: (added) => {
          // Adding one that is already there answers with that one, which must not be listed twice.
          this.domains.update((current) =>
            current.some((existing) => existing.id === added.id)
              ? current.map((existing) => (existing.id === added.id ? added : existing))
              : [...current, added]
          );
          this.state.set(LoadState.Ready);
          this.typedDomain = '';
          this.busy.set(false);
          this.keepLooking();
        },
        error: (response) => {
          this.error.set(this.reason(response, 'We could not add that address. Try again in a moment.'));
          this.busy.set(false);
        },
      });
  }

  recheck(domain: ProjectDomain): void {
    if (this.busyId()) {
      return;
    }
    this.busyId.set(domain.id);
    this.error.set(null);
    this.api.recheckDomain(this.projectId, domain.id).subscribe({
      next: (updated) => {
        this.busyId.set(null);
        this.domains.update((current) =>
          current.map((existing) => (existing.id === updated.id ? updated : existing))
        );
        this.keepLooking();
      },
      error: (response) => {
        this.busyId.set(null);
        this.error.set(this.reason(response, `We could not start checking ${domain.hostname} again.`));
      },
    });
  }

  /** One press used to take the address off the app, with nothing asked and no way back. */
  async remove(domain: ProjectDomain): Promise<void> {
    if (this.busyId()) {
      return;
    }
    const sure = await this.confirm.ask({
      title: `Remove ${domain.hostname}?`,
      message: this.removalMeans(domain),
      confirmLabel: 'Remove it',
      cancelLabel: 'Keep it',
      destructive: true,
    });
    if (!sure) {
      return;
    }

    this.busyId.set(domain.id);
    this.error.set(null);
    this.api.removeDomain(this.projectId, domain.id).subscribe({
      next: () => {
        this.busyId.set(null);
        this.domains.update((current) => current.filter((existing) => existing.id !== domain.id));
      },
      // The server refuses for some addresses and says why; a general sentence hid the reason.
      error: (response) => {
        this.busyId.set(null);
        this.error.set(this.reason(response, `We could not remove ${domain.hostname}.`));
      },
    });
  }

  private removalMeans(domain: ProjectDomain): string {
    const still = 'Your app stays online, and you still own the domain.';
    switch (domain.source) {
      case DomainSource.UserProvided:
        return `DeployAt stops looking after this address. ${still} To switch the address off completely, also take away the record you added at your domain company.`;
      case DomainSource.PlatformSubdomain:
        return 'DeployAt stops looking after this address. Your app stays online.';
      default:
        return `We take away the record we added, so this address stops opening your app. ${still}`;
    }
  }

  private reason(response: { error?: { error?: { message?: string } } }, otherwise: string): string {
    return response?.error?.error?.message ?? otherwise;
  }

  copy(value: string): void {
    void navigator.clipboard?.writeText(value);
    this.copied.set(value);
    setTimeout(() => this.copied.set(null), 2000);
  }

  /**
   * Deliberately never says "failed" for the two unverifiable states. Those mean nothing could be
   * checked, which is not evidence the user did anything wrong — and a red cross would send them
   * to change a record that may well be correct.
   */
  presentation(status: DomainStatus): StatusPresentation {
    switch (status) {
      case DomainStatus.Active:
        return { label: 'Working', tone: 'live' };
      case DomainStatus.Pending:
      case DomainStatus.DnsPending:
      case DomainStatus.DnsVerified:
      case DomainStatus.Assigned:
      case DomainStatus.CertificatePending:
        return { label: 'Setting it up', tone: 'working' };
      case DomainStatus.DnsFailed:
      case DomainStatus.CertificateFailed:
      case DomainStatus.Conflicted:
        return { label: 'Needs fixing', tone: 'attention' };
      case DomainStatus.DnsUnverifiable:
      case DomainStatus.CertificateUnverifiable:
        return { label: 'Could not check', tone: 'unknown' };
      default:
        return { label: 'Removed', tone: 'unknown' };
    }
  }

  /** Where it stands. While it is moving we say which step; once it has stopped the server knows why. */
  words(domain: ProjectDomain): string {
    switch (domain.status) {
      case DomainStatus.Active:
        return 'People can open your app here.';
      case DomainStatus.Pending:
        return 'Step 1 of 3. We are working out where this address has to lead.';
      case DomainStatus.DnsPending:
        return domain.source === DomainSource.UserProvided
          ? 'Step 1 of 3. This address does not lead to your app yet. Add the record below and we notice by ourselves, usually within the hour.'
          : 'Step 1 of 3. We pointed this address at your app. It takes a few minutes before everyone can see that.';
      case DomainStatus.DnsVerified:
        return 'Step 2 of 3. The address leads here. We are connecting it to your app.';
      case DomainStatus.Assigned:
        return 'Step 2 of 3. We are publishing your app once more, so it answers at this address.';
      case DomainStatus.CertificatePending:
        return 'Step 3 of 3. We are getting its certificate, so browsers show it as safe. This takes a few minutes.';
      default:
        return domain.statusMessage;
    }
  }

  /** Instructions are pointless for a name DeployAI already controls, already wrote, or already found. */
  showsInstruction(domain: ProjectDomain): boolean {
    return (
      !!domain.instruction &&
      domain.source === DomainSource.UserProvided &&
      NEEDS_RECORD.includes(domain.status)
    );
  }

  isSettled(domain: ProjectDomain): boolean {
    return this.presentation(domain.status).tone !== 'working';
  }

  isLive(domain: ProjectDomain): boolean {
    return domain.status === DomainStatus.Active;
  }
}
