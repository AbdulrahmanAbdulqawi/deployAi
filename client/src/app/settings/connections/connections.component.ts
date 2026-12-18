import { Component, OnInit, computed, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import {
  CredentialSummary,
  DnsConnectionSummary,
  DnsZone,
  ProviderName,
  StorageConnectionSummary
} from '../../core/models/api.models';
import { DnsConnectComponent } from '../../shared/dns-connect/dns-connect.component';
import { DnsZoneListComponent } from '../../shared/dns-connect/dns-zone-list.component';
import { DatePipe } from '@angular/common';
import { ConnectionsStore } from '../../core/stores/connections.store';
import { LEGACY_PROVIDERS_ENABLED } from '../../core/feature-flags';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { InputComponent } from '../../shared/ui/input/input.component';
import { SectionComponent } from '../../shared/ui/section/section.component';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { StatusBadgeComponent } from '../../shared/status-badge/status-badge.component';

type ProviderKey = ProviderName.Vercel | ProviderName.Railway | ProviderName.Coolify;

@Component({
  selector: 'app-connections',
  standalone: true,
  imports: [
    FormsModule,
    ButtonComponent,
    InputComponent,
    SectionComponent,
    StatusBadgeComponent,
    DnsConnectComponent,
    DnsZoneListComponent,
    DatePipe
  ],
  templateUrl: './connections.component.html',
  styleUrl: './connections.component.scss'
})
export class ConnectionsComponent implements OnInit {
  readonly ProviderName = ProviderName;
  readonly saving = signal(false);
  readonly connectingOAuth = signal(false);
  readonly connectingRailwayOAuth = signal(false);
  readonly showAdvanced = signal(false);
  readonly showAdvancedRailway = signal(false);
  readonly showAdvancedCoolify = signal(false);
  readonly savingRailway = signal(false);
  readonly savingCoolify = signal(false);
  readonly showAdvancedStorage = signal(false);
  readonly savingStorage = signal(false);
  /** Could not be read, which is not the same as not connected. */
  readonly storageUnread = signal(false);
  readonly dnsUnread = signal(false);
  readonly storageConnections = signal<StorageConnectionSummary[]>([]);
  readonly dnsConnections = signal<DnsConnectionSummary[]>([]);
  readonly dnsZones = signal<Record<string, DnsZone[]>>({});
  /** What the provider answered about each account, shown where its list of domains is empty. */
  readonly dnsMessages = signal<Record<string, string>>({});
  readonly loadingDnsZones = signal(false);
  readonly showDnsForm = signal(false);
  readonly showImportPanel = signal(false);
  readonly importCandidates = signal<{ id: string; name: string }[]>([]);
  readonly loadingImportCandidates = signal(false);
  readonly importingFrom = signal<string | null>(null);
  /** Vercel and Railway are the legacy path now — kept, but folded away by default. */
  readonly showLegacyProviders = signal(false);
  /** Hidden while DeployAt is Coolify-only, except to someone who already connected one. */
  readonly offerLegacyProviders = computed(() =>
    LEGACY_PROVIDERS_ENABLED || !!this.vercelCredential() || !!this.railwayCredential());
  readonly providerHealth = signal<{ name: string; status: string; message?: string | null }[]>([]);

  readonly healthAlert = computed(() =>
    this.providerHealth().find(p => p.status === 'degraded' || p.status === 'incident')
  );

  readonly vercelCredential = computed(() => this.store.credentialFor(ProviderName.Vercel));
  readonly railwayCredential = computed(() => this.store.credentialFor(ProviderName.Railway));
  readonly coolifyCredentials = computed(() =>
    this.store.credentials().filter(c => c.providerName === ProviderName.Coolify)
  );
  readonly vercelConnected = computed(() => this.store.isConnected(ProviderName.Vercel));
  readonly railwayConnected = computed(() => this.store.isConnected(ProviderName.Railway));
  readonly coolifyConnected = computed(() => this.store.isConnected(ProviderName.Coolify));

  token = '';
  label = 'Personal';
  railwayToken = '';
  railwayLabel = 'Personal';
  coolifyInstanceUrl = '';
  coolifyToken = '';
  coolifyLabel = 'Homelab';
  storageEndpoint = '';
  storageRegion = '';
  storageAccessKey = '';
  storageSecretKey = '';
  storageLabel = 'Hetzner';
  private returnUrl: string | null = null;

  constructor(
    readonly store: ConnectionsStore,
    private readonly api: ApiService,
    private readonly router: Router,
    private readonly route: ActivatedRoute,
    private readonly toast: ToastService,
    private readonly confirm: ConfirmService
  ) {}

  ngOnInit(): void {
    this.returnUrl = this.route.snapshot.queryParamMap.get('returnUrl');
    this.api.getProviderHealth().subscribe({
      next: (response) => this.providerHealth.set(response.providers),
      error: () => this.providerHealth.set([])
    });
    const vercelStatus = this.route.snapshot.queryParamMap.get('vercel');
    if (vercelStatus === 'connected') {
      this.toast.success('Connected to Vercel');
      this.navigateBackIfNeeded();
    } else if (vercelStatus === 'error' || vercelStatus === 'invalid_state') {
      this.toast.error('Vercel connection did not go through. Try again.');
    }

    const railwayStatus = this.route.snapshot.queryParamMap.get('railway');
    if (railwayStatus === 'connected') {
      this.toast.success('Connected to Railway');
      this.navigateBackIfNeeded();
    } else if (railwayStatus === 'error' || railwayStatus === 'invalid_state') {
      this.toast.error('Railway connection did not go through. Try again.');
    }

    this.loadAll();
  }

  loadAll(): void {
    this.store.load();
    this.loadStorageConnections();
    this.loadDnsConnections();
  }

  anythingUnread(): boolean {
    return !!this.store.error() || this.storageUnread() || this.dnsUnread();
  }

  loadStorageConnections(): void {
    this.api.listStorageConnections().subscribe({
      next: (response) => {
        this.storageConnections.set(response.connections);
        this.storageUnread.set(false);
      },
      error: () => this.storageUnread.set(true)
    });
  }

  loadDnsConnections(): void {
    this.api.listDnsConnections().subscribe({
      next: (response) => {
        this.dnsConnections.set(response.connections);
        this.dnsUnread.set(false);
        this.loadDnsZones();
      },
      error: () => this.dnsUnread.set(true)
    });
  }

  /**
   * Re-read from the provider rather than remembered from the moment of connecting. A domain whose
   * registrar had not delegated yet becomes usable an hour later, and a remembered list would go
   * on saying it is not ready long after it is.
   *
   * Keyed by connection: reading only the first one meant a second account's domains were simply
   * invisible, with nothing saying so.
   */
  loadDnsZones(): void {
    const connections = this.dnsConnections();
    if (!connections.length) {
      this.dnsZones.set({});
      return;
    }

    this.loadingDnsZones.set(true);
    let outstanding = connections.length;

    for (const connection of connections) {
      this.api.listDnsZones(connection.id).subscribe({
        next: (response) => {
          this.dnsZones.update(current => ({ ...current, [connection.id]: response.zones }));
          this.dnsMessages.update(current => ({ ...current, [connection.id]: response.message }));
          // A stored connection's validity may have changed since it was last looked at.
          this.dnsConnections.update(all =>
            all.map(c => (c.id === response.connection.id ? response.connection : c))
          );
          if (--outstanding === 0) this.loadingDnsZones.set(false);
        },
        error: () => {
          this.dnsZones.update(current => ({ ...current, [connection.id]: [] }));
          // Not the same as an empty account, so it must not look like one.
          this.dnsMessages.update(current => ({
            ...current,
            [connection.id]: "We couldn't check which domains this account has. Reload the page to try again."
          }));
          if (--outstanding === 0) this.loadingDnsZones.set(false);
        }
      });
    }
  }

  zonesFor(connectionId: string): DnsZone[] {
    return this.dnsZones()[connectionId] ?? [];
  }

  /**
   * Why a connected account lists no domains. Left blank, an empty account looked like a connection
   * that had not worked. One that stopped working already says so, with what to do about it.
   */
  noDomainsReason(connection: DnsConnectionSummary): string | null {
    if (!connection.isValid || this.zonesFor(connection.id).length) return null;
    return this.dnsMessages()[connection.id] || null;
  }

  toggleStorageForm(): void {
    this.showAdvancedStorage.update(open => !open);
  }

  toggleDnsForm(): void {
    this.showDnsForm.update(open => !open);
  }

  onDnsConnected(): void {
    this.showDnsForm.set(false);
    this.loadDnsConnections();
    this.toast.success('DNS account connected.');
  }

  /**
   * Asks before removing, and says what will happen to each domain first — some keep working with
   * their DNS handed back to the user, others have the record DeployAI added tidied up. Guessing
   * which is which is exactly what the confirmation exists to avoid.
   */
  async removeDns(connection: DnsConnectionSummary): Promise<void> {
    const impact = await new Promise<string>((resolve) => {
      this.api.getDnsDisconnectImpact(connection.id).subscribe({
        next: (result) => resolve(result.summary),
        error: () => resolve('')
      });
    });

    const confirmed = await this.confirm.ask({
      title: `Remove ${connection.label}?`,
      message: impact || 'DeployAt will stop managing DNS for this account.',
      confirmLabel: 'Remove',
      destructive: true
    });

    if (!confirmed) {
      return;
    }

    this.api.deleteDnsConnection(connection.id).subscribe({
      next: () => {
        this.toast.success(`${connection.displayName} disconnected.`);
        this.loadDnsConnections();
      },
      error: (err) =>
        this.toast.error(err?.error?.error?.message ?? 'Could not remove that connection.')
    });
  }

  /**
   * Hetzner issues S3 credentials only through their Console, so a connection can't be created
   * from nothing. It can be copied out of an app that is already using one — which spares
   * retyping a secret key, and keeps it server-side rather than routing it through a form.
   */
  toggleImportPanel(): void {
    const opening = !this.showImportPanel();
    this.showImportPanel.set(opening);

    if (opening && this.importCandidates().length === 0) {
      this.loadImportCandidates();
    }
  }

  loadImportCandidates(): void {
    const coolify = this.coolifyCredentials()[0];
    if (!coolify) {
      this.toast.error('Connect Coolify first: that is where we read the settings from.');
      return;
    }

    this.loadingImportCandidates.set(true);
    this.api.listProviderProjects(coolify.id).subscribe({
      next: (response) => {
        this.importCandidates.set(response.projects.map(p => ({ id: p.id, name: p.name })));
        this.loadingImportCandidates.set(false);
      },
      error: (err) => {
        this.loadingImportCandidates.set(false);
        this.toast.error(err?.error?.error?.message ?? 'Could not list your apps.');
      }
    });
  }

  importFrom(app: { id: string; name: string }): void {
    const coolify = this.coolifyCredentials()[0];
    if (!coolify) {
      return;
    }

    this.importingFrom.set(app.id);
    this.api.importStorageConnection({
      credentialId: coolify.id,
      providerProjectId: app.id,
      label: 'Hetzner'
    }).subscribe({
      next: (response) => {
        this.importingFrom.set(null);
        this.showImportPanel.set(false);
        this.toast.success(`Storage connected. Found bucket "${response.bucket}"`);
        this.loadStorageConnections();
      },
      error: (err) => {
        this.importingFrom.set(null);
        this.toast.error(err?.error?.error?.message ?? 'Could not read storage settings from that app.');
      }
    });
  }

  toggleLegacyProviders(): void {
    this.showLegacyProviders.update(open => !open);
  }

  connectStorage(): void {
    this.savingStorage.set(true);
    this.api.createStorageConnection({
      endpoint: this.storageEndpoint,
      region: this.storageRegion,
      accessKey: this.storageAccessKey,
      secretKey: this.storageSecretKey,
      label: this.storageLabel
    }).subscribe({
      next: () => {
        this.savingStorage.set(false);
        this.showAdvancedStorage.set(false);
        // Never keep the secret in memory after it has been persisted.
        this.storageAccessKey = '';
        this.storageSecretKey = '';
        this.toast.success('Object storage connected');
        this.loadStorageConnections();
      },
      error: (err) => {
        this.savingStorage.set(false);
        this.toast.error(err?.error?.error?.message ?? 'Could not connect that storage account.');
      }
    });
  }

  async removeStorage(id: string): Promise<void> {
    const confirmed = await this.confirm.ask({
      title: 'Remove storage connection?',
      message: 'Apps wired to this connection will fall back to local disk on their next deploy.',
      confirmLabel: 'Remove'
    });

    if (!confirmed) {
      return;
    }

    this.api.deleteStorageConnection(id).subscribe({
      next: () => {
        this.toast.success('Storage connection removed');
        this.loadStorageConnections();
      },
      error: (err) => this.toast.error(err?.error?.error?.message ?? 'Could not remove that connection.')
    });
  }

  introMessage(): string {
    // Coolify first: it is the default deploy target, so the copy should not open by
    // offering the platforms we now treat as the legacy path.
    const connected = [
      this.coolifyConnected() ? 'Coolify' : null,
      this.storageConnections().length > 0 ? 'file storage' : null,
      this.vercelConnected() ? 'Vercel' : null,
      this.railwayConnected() ? 'Railway' : null
    ].filter((name): name is string => name !== null);

    if (connected.length === 0 && this.anythingUnread()) {
      return 'The accounts your apps use: your server, your file storage and your domains.';
    }

    if (connected.length === 0) {
      return 'Connect your Coolify server to publish apps, and file storage if your app keeps uploads.';
    }

    return `${connected.join(', ').replace(/, ([^,]*)$/, ' and $1')} connected.`;
  }

  statusFor(credential: CredentialSummary | undefined): { status: string; label: string } {
    if (!credential) {
      return this.notConnected(!!this.store.error());
    }
    if (credential.isValid) {
      return { status: 'success', label: 'Connected' };
    }
    return { status: 'failed', label: 'Needs reconnecting' };
  }

  storageBadge(): { status: string; label: string } {
    return this.storageConnections().length > 0
      ? { status: 'success', label: 'Connected' }
      : this.notConnected(this.storageUnread());
  }

  private notConnected(unread: boolean): { status: string; label: string } {
    return unread ? { status: 'unknown', label: 'Could not check' } : { status: 'idle', label: 'Not connected' };
  }

  oauthLabel(hasCredential: boolean, connected: boolean): string {
    return connected || hasCredential ? 'Reconnect' : 'Connect';
  }

  oauthIcon(hasCredential: boolean, connected: boolean): 'refresh' | 'link' {
    return connected || hasCredential ? 'refresh' : 'link';
  }

  tokenToggleLabel(hasCredential: boolean, open: boolean): string {
    if (open) {
      return 'Hide token';
    }
    return hasCredential ? 'Update its token' : 'Use a token instead';
  }

  tokenSaveLabel(hasCredential: boolean): string {
    return hasCredential ? 'Update' : 'Save';
  }

  formatValidated(at?: string): string | null {
    if (!at) {
      return null;
    }
    return new Intl.DateTimeFormat(undefined, {
      dateStyle: 'medium',
      timeStyle: 'short'
    }).format(new Date(at));
  }

  connectWithVercel(): void {
    this.connectingOAuth.set(true);
    const returnPath = this.returnUrl ?? '/settings/connections';
    const step = this.route.snapshot.queryParamMap.get('step');
    const returnUrl = step ? `${returnPath}?step=${step}` : returnPath;

    this.api.getVercelLoginUrl(returnUrl).subscribe({
      next: (response) => {
        window.location.href = response.url;
      },
      error: (err) => {
        this.toast.error(err?.error?.error?.message ?? 'Could not start Vercel connection.');
        this.connectingOAuth.set(false);
      }
    });
  }

  connectWithToken(): void {
    const updating = !!this.vercelCredential();
    this.saving.set(true);
    this.store.addCredential(ProviderName.Vercel, this.token, this.label).subscribe({
      next: () => {
        this.token = '';
        this.toast.success(updating ? 'Vercel token updated' : 'Connected to Vercel');
        this.saving.set(false);
        this.showAdvanced.set(false);
        this.store.load();
        this.navigateBackIfNeeded();
      },
      error: (err) => {
        this.toast.error(err?.error?.error?.message ?? 'Connection did not go through.');
        this.saving.set(false);
      }
    });
  }

  connectWithRailway(): void {
    this.connectingRailwayOAuth.set(true);
    const returnPath = this.returnUrl ?? '/settings/connections';
    const step = this.route.snapshot.queryParamMap.get('step');
    const returnUrl = step ? `${returnPath}?step=${step}` : returnPath;

    this.api.getRailwayLoginUrl(returnUrl).subscribe({
      next: (response) => {
        window.location.href = response.url;
      },
      error: (err) => {
        this.toast.error(err?.error?.error?.message ?? 'Could not start Railway connection.');
        this.connectingRailwayOAuth.set(false);
      }
    });
  }

  connectRailwayWithToken(): void {
    const updating = !!this.railwayCredential();
    this.savingRailway.set(true);
    this.store.addCredential(ProviderName.Railway, this.railwayToken, this.railwayLabel).subscribe({
      next: () => {
        this.railwayToken = '';
        this.toast.success(updating ? 'Railway token updated' : 'Connected to Railway');
        this.savingRailway.set(false);
        this.showAdvancedRailway.set(false);
        this.store.load();
        this.navigateBackIfNeeded();
      },
      error: (err) => {
        this.toast.error(err?.error?.error?.message ?? 'Connection did not go through.');
        this.savingRailway.set(false);
      }
    });
  }

  connectCoolify(): void {
    this.savingCoolify.set(true);
    this.store
      .addCredential(ProviderName.Coolify, this.coolifyToken, this.coolifyLabel, this.coolifyInstanceUrl)
      .subscribe({
        next: () => {
          this.coolifyToken = '';
          this.toast.success('Connected to Coolify');
          this.savingCoolify.set(false);
          this.showAdvancedCoolify.set(false);
          this.store.load();
          this.navigateBackIfNeeded();
        },
        error: (err) => {
          this.toast.error(err?.error?.error?.message ?? 'Connection did not go through.');
          this.savingCoolify.set(false);
        }
      });
  }

  toggleToken(provider: ProviderKey): void {
    if (provider === ProviderName.Vercel) {
      this.showAdvanced.update(open => !open);
      return;
    }
    if (provider === ProviderName.Railway) {
      this.showAdvancedRailway.update(open => !open);
      return;
    }

    this.showAdvancedCoolify.update(open => {
      const next = !open;
      if (next) {
        const cred = this.coolifyCredentials()[0];
        if (cred?.instanceUrl) {
          this.coolifyInstanceUrl = cred.instanceUrl;
        }
        if (cred?.label) {
          this.coolifyLabel = cred.label;
        }
      }
      return next;
    });
  }

  private navigateBackIfNeeded(): void {
    if (this.returnUrl) {
      const step = this.route.snapshot.queryParamMap.get('step');
      void this.router.navigate([this.returnUrl], {
        queryParams: step ? { step } : undefined
      });
    }
  }

  async askRemove(id: string): Promise<void> {
    const confirmed = await this.confirm.ask({
      title: 'Remove connection?',
      message: 'DeployAt will stop using this connection.',
      confirmLabel: 'Remove',
      destructive: true
    });
    if (!confirmed) {
      return;
    }

    this.store.remove(id).subscribe({
      next: () => {
        this.toast.success('Connection removed');
        this.store.load();
      },
      error: (err) => {
        this.toast.error(err?.error?.error?.message ?? 'Could not remove that connection.');
      }
    });
  }
}
