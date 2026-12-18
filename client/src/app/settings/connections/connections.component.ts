import { NgTemplateOutlet } from '@angular/common';
import { Component, OnInit, computed, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Observable } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import {
  CredentialSummary,
  DnsConnectionSummary,
  DnsZone,
  ProviderName,
  StorageConnectionSummary
} from '../../core/models/api.models';
import { ConnectionsStore } from '../../core/stores/connections.store';
import { LEGACY_PROVIDERS_ENABLED } from '../../core/feature-flags';
import { longDate, timeAgo } from '../../core/utils/publish-state';
import { DnsConnectComponent } from '../../shared/dns-connect/dns-connect.component';
import { DnsZoneListComponent } from '../../shared/dns-connect/dns-zone-list.component';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { InputComponent } from '../../shared/ui/input/input.component';
import { SectionComponent } from '../../shared/ui/section/section.component';
import { ToastService } from '../../shared/ui/toast/toast.service';

/** Which form is open. One at a time, so a message under a form can only be about that form. */
export enum ConnectionForm {
  Server = 'server',
  Storage = 'storage',
  StorageCopy = 'storage-copy',
  Domains = 'domains',
  Vercel = 'vercel',
  Railway = 'railway'
}

/** Whether we know what is connected. "Could not look" must never read as "nothing there". */
export enum ReadState {
  Reading = 'reading',
  Read = 'read',
  Failed = 'failed'
}

type LinkedProvider = ProviderName.Vercel | ProviderName.Railway;
type Refusal = { error?: { error?: { message?: string } } };

/** Vercel and Railway: the older way to publish, shown to someone who already connected one. */
const LINKED_ACCOUNTS = [
  {
    provider: ProviderName.Vercel as LinkedProvider,
    form: ConnectionForm.Vercel,
    name: 'Vercel',
    hint: 'Runs websites.',
    tokenPage: 'https://vercel.com/account/tokens'
  },
  {
    provider: ProviderName.Railway as LinkedProvider,
    form: ConnectionForm.Railway,
    name: 'Railway',
    hint: 'Runs servers and databases.',
    tokenPage: 'https://railway.com/account/tokens'
  }
];

/** What the server calls a connection nobody named. Shown, it read as a setting: "Porkbun · Default". */
const UNNAMED = 'Default';
const STORAGE_NAME = 'My file storage';

@Component({
  selector: 'app-connections',
  standalone: true,
  imports: [
    FormsModule,
    NgTemplateOutlet,
    RouterLink,
    ButtonComponent,
    InputComponent,
    SectionComponent,
    DnsConnectComponent,
    DnsZoneListComponent
  ],
  templateUrl: './connections.component.html',
  styleUrl: './connections.component.scss'
})
export class ConnectionsComponent implements OnInit {
  readonly Form = ConnectionForm;
  readonly ReadState = ReadState;
  readonly timeAgo = timeAgo;
  readonly longDate = longDate;

  readonly openForm = signal<ConnectionForm | null>(null);
  /** Waiting for an answer about what the open form holds. */
  readonly saving = signal(false);
  /** Why the open form was refused. Kept beside it: a message that fades takes the reason with it. */
  readonly problem = signal<string | null>(null);
  /** Why something was not removed, under the thing itself. */
  readonly removalProblem = signal<{ id: string; text: string } | null>(null);
  /** A sign-in at Vercel or Railway that did not work out. */
  readonly signInProblem = signal<string | null>(null);

  readonly storageConnections = signal<StorageConnectionSummary[]>([]);
  readonly storageRead = signal(ReadState.Reading);
  readonly dnsConnections = signal<DnsConnectionSummary[]>([]);
  readonly dnsRead = signal(ReadState.Reading);
  readonly dnsZones = signal<Record<string, DnsZone[]>>({});
  /** What the provider answered about each account, shown where its list of domains is empty. */
  readonly dnsMessages = signal<Record<string, string>>({});
  readonly loadingDnsZones = signal(false);
  /** The company to open the domain form on, when an account there has to be connected again. */
  readonly domainCompany = signal<string | null>(null);

  readonly appsToCopyFrom = signal<{ id: string; name: string }[]>([]);
  readonly loadingApps = signal(false);
  readonly copyingFrom = signal<string | null>(null);
  readonly providerHealth = signal<{ name: string; status: string; message?: string | null }[]>([]);

  /** The server or storage whose token or keys are being changed; null when a new one is being connected. */
  readonly changingServer = signal<CredentialSummary | null>(null);
  readonly changingStorage = signal<StorageConnectionSummary | null>(null);

  readonly servers = computed(() =>
    this.store.credentials().filter(c => c.providerName === ProviderName.Coolify));
  readonly serversRead = computed(() => {
    if (this.store.error()) {
      return ReadState.Failed;
    }
    return this.store.loading() && this.store.credentials().length === 0 ? ReadState.Reading : ReadState.Read;
  });

  readonly linkedAccounts = computed(() => LINKED_ACCOUNTS
    .map(account => ({
      ...account,
      credential: this.store.credentialFor(account.provider),
      trouble: this.providerHealth().find(p =>
        p.name === account.provider && (p.status === 'degraded' || p.status === 'incident'))
    }))
    .filter(account => LEGACY_PROVIDERS_ENABLED || account.credential));

  readonly anythingUnread = computed(() =>
    [this.serversRead(), this.storageRead(), this.dnsRead()].includes(ReadState.Failed));

  readonly intro = computed(() => {
    if (this.serversRead() !== ReadState.Read) {
      return 'The accounts your apps use: your server, your file storage and your domains.';
    }
    if (this.servers().length > 0 || this.linkedAccounts().length > 0) {
      return 'The accounts your apps use. Connect file storage or your domains when an app asks for them.';
    }
    return this.store.platformServers()
      ? 'Your apps run on DeployAt’s servers, so there is nothing you have to connect here.'
      : 'Start with your server: DeployAt needs one to put your apps on. The rest can wait until an app asks for it.';
  });

  serverAddress = '';
  serverToken = '';
  serverName = '';
  storageAddress = '';
  storageRegion = '';
  storageAccessKey = '';
  storageSecretKey = '';
  accountToken = '';

  /** Where the person was when they were sent here, such as halfway through a new app. */
  returnUrl: string | null = null;
  returnStep: string | null = null;

  constructor(
    readonly store: ConnectionsStore,
    private readonly api: ApiService,
    private readonly router: Router,
    private readonly route: ActivatedRoute,
    private readonly toast: ToastService,
    private readonly confirm: ConfirmService
  ) {}

  ngOnInit(): void {
    const params = this.route.snapshot.queryParamMap;
    this.returnUrl = params.get('returnUrl');
    this.returnStep = params.get('step');
    this.api.getProviderHealth().subscribe({
      next: (response) => this.providerHealth.set(response.providers),
      error: () => this.providerHealth.set([])
    });

    for (const account of LINKED_ACCOUNTS) {
      const outcome = params.get(account.provider);
      if (outcome === 'connected') {
        this.toast.success(`${account.name} connected`);
        this.goBackIfSent();
      } else if (outcome === 'error' || outcome === 'invalid_state') {
        this.signInProblem.set(`${account.name} was not connected, and nothing changed. Try again.`);
      }
    }

    this.loadAll();
  }

  loadAll(): void {
    this.store.load();
    this.loadStorage();
    this.loadDnsConnections();
  }

  loadStorage(): void {
    this.api.listStorageConnections().subscribe({
      next: (response) => {
        this.storageConnections.set(response.connections);
        this.storageRead.set(ReadState.Read);
      },
      error: () => this.storageRead.set(ReadState.Failed)
    });
  }

  loadDnsConnections(): void {
    this.api.listDnsConnections().subscribe({
      next: (response) => {
        this.dnsConnections.set(response.connections);
        this.dnsRead.set(ReadState.Read);
        this.loadDnsZones();
      },
      error: () => this.dnsRead.set(ReadState.Failed)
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

  domainAccountName(connection: DnsConnectionSummary): string {
    return connection.label && connection.label !== UNNAMED
      ? `${connection.displayName} (${connection.label})`
      : connection.displayName;
  }

  toggle(form: ConnectionForm): void {
    if (this.openForm() === form) {
      this.close();
    } else {
      this.open(form);
    }
  }

  /** A secret is never kept once its form is closed or it is stored. */
  close(): void {
    this.serverToken = '';
    this.storageAccessKey = '';
    this.storageSecretKey = '';
    this.accountToken = '';
    this.problem.set(null);
    this.openForm.set(null);
    this.changingServer.set(null);
    this.changingStorage.set(null);
    this.domainCompany.set(null);
  }

  private open(form: ConnectionForm): void {
    this.close();
    this.openForm.set(form);
  }

  connectNewServer(): void {
    if (this.openForm() === ConnectionForm.Server && !this.changingServer()) {
      this.close();
      return;
    }
    this.open(ConnectionForm.Server);
    this.serverAddress = '';
    this.serverName = this.serverNameTaken('My server') ? '' : 'My server';
  }

  /**
   * The name is not offered for changing here. The server finds the connection to update by its name, so
   * an edited one stored the new token as a second connection and left the broken one in place.
   */
  changeToken(server: CredentialSummary): void {
    if (this.changingServer()?.id === server.id) {
      this.close();
      return;
    }
    this.open(ConnectionForm.Server);
    this.changingServer.set(server);
    this.serverAddress = server.instanceUrl ?? '';
  }

  connectNewStorage(): void {
    this.toggle(ConnectionForm.Storage);
    this.storageAddress = '';
    this.storageRegion = '';
  }

  changeKeys(storage: StorageConnectionSummary): void {
    if (this.changingStorage()?.id === storage.id) {
      this.close();
      return;
    }
    this.open(ConnectionForm.Storage);
    this.changingStorage.set(storage);
    this.storageAddress = storage.endpoint ?? '';
    this.storageRegion = storage.region ?? '';
  }

  connectDomainsAgain(connection: DnsConnectionSummary): void {
    this.open(ConnectionForm.Domains);
    this.domainCompany.set(connection.providerName);
  }

  /** Saving under a name that is in use would point that server's apps at this one. */
  serverNameTaken(name: string): boolean {
    const wanted = name.trim().toLowerCase();
    return this.servers().some(server => server.label.trim().toLowerCase() === wanted);
  }

  canSaveServer(): boolean {
    const named = !!this.changingServer() || (!!this.serverName.trim() && !this.serverNameTaken(this.serverName));
    return !!this.serverAddress.trim() && !!this.serverToken.trim() && named;
  }

  saveServer(): void {
    if (!this.canSaveServer() || this.saving()) {
      return;
    }
    const changing = this.changingServer();
    this.save(
      this.store.addCredential(
        ProviderName.Coolify, this.serverToken, changing?.label ?? this.serverName.trim(), this.serverAddress.trim()),
      changing ? `${changing.label} has its new token` : 'Your server is connected');
  }

  saveAccount(provider: LinkedProvider, name: string): void {
    if (!this.accountToken.trim() || this.saving()) {
      return;
    }
    this.save(
      this.store.addCredential(provider, this.accountToken, this.store.credentialFor(provider)?.label ?? 'Personal'),
      `${name} connected`);
  }

  private save(request: Observable<unknown>, done: string): void {
    this.saving.set(true);
    this.problem.set(null);
    request.subscribe({
      next: () => {
        this.saving.set(false);
        this.close();
        this.toast.success(done);
        this.store.load();
        this.goBackIfSent();
      },
      error: (err) => this.refuse(err, 'We could not connect it, and nothing was saved. Try again in a moment.')
    });
  }

  private refuse(err: Refusal, fallback: string): void {
    this.saving.set(false);
    this.problem.set(err?.error?.error?.message ?? fallback);
  }

  canSaveStorage(): boolean {
    return !!this.storageAddress.trim() && !!this.storageAccessKey.trim() && !!this.storageSecretKey.trim();
  }

  saveStorage(): void {
    if (!this.canSaveStorage() || this.saving()) {
      return;
    }
    this.saving.set(true);
    this.problem.set(null);
    this.api.createStorageConnection({
      endpoint: this.storageAddress.trim(),
      region: regionIn(this.storageAddress) || this.storageRegion.trim(),
      accessKey: this.storageAccessKey,
      secretKey: this.storageSecretKey,
      label: this.changingStorage()?.label ?? STORAGE_NAME
    }).subscribe({
      next: () => {
        this.saving.set(false);
        this.close();
        this.toast.success('File storage connected');
        this.loadStorage();
      },
      error: (err) => this.refuse(err, 'We could not connect that storage, and nothing was saved. Try again in a moment.')
    });
  }

  onDnsConnected(): void {
    this.close();
    this.loadDnsConnections();
    this.toast.success('Domain account connected');
  }

  /**
   * Hetzner issues S3 credentials only through their Console, so a connection can't be created
   * from nothing. It can be copied out of an app that is already using one — which spares
   * retyping a secret key, and keeps it server-side rather than routing it through a form.
   */
  toggleCopy(): void {
    this.toggle(ConnectionForm.StorageCopy);
    if (this.openForm() === ConnectionForm.StorageCopy) {
      this.loadAppsToCopyFrom();
    }
  }

  /** The first server we can still get into, or the first one, whose refusal then says why. */
  private serverToRead(): CredentialSummary | undefined {
    return this.servers().find(server => server.isValid) ?? this.servers()[0];
  }

  loadAppsToCopyFrom(): void {
    const server = this.serverToRead();
    if (!server) {
      return;
    }
    this.problem.set(null);
    this.loadingApps.set(true);
    this.api.listProviderProjects(server.id).subscribe({
      next: (response) => {
        this.appsToCopyFrom.set(response.projects.map(p => ({ id: p.id, name: p.name })));
        this.loadingApps.set(false);
      },
      error: (err) => {
        this.loadingApps.set(false);
        this.refuse(err, 'We could not read the apps on your server. Try again in a moment.');
      }
    });
  }

  copyFrom(app: { id: string; name: string }): void {
    const server = this.serverToRead();
    if (!server) {
      return;
    }
    this.copyingFrom.set(app.id);
    this.problem.set(null);
    this.api.importStorageConnection({
      credentialId: server.id,
      providerProjectId: app.id,
      label: STORAGE_NAME
    }).subscribe({
      next: () => {
        this.copyingFrom.set(null);
        this.close();
        this.toast.success(`File storage connected, copied from ${app.name}`);
        this.loadStorage();
      },
      error: (err) => {
        this.copyingFrom.set(null);
        this.refuse(err, 'We could not read the storage settings of that app. Try again in a moment.');
      }
    });
  }

  /** Sends the person to Vercel or Railway to say yes there; they come back to this page. */
  signIn(provider: LinkedProvider, name: string): void {
    this.saving.set(true);
    this.signInProblem.set(null);
    const path = this.returnUrl ?? '/settings/connections';
    const back = this.returnStep ? `${path}?step=${this.returnStep}` : path;
    const request = provider === ProviderName.Vercel
      ? this.api.getVercelLoginUrl(back)
      : this.api.getRailwayLoginUrl(back);
    request.subscribe({
      next: (response) => {
        window.location.href = response.url;
      },
      error: (err) => {
        this.saving.set(false);
        this.signInProblem.set(err?.error?.error?.message ?? `We could not open ${name}. Try again in a moment.`);
      }
    });
  }

  private goBackIfSent(): void {
    if (this.returnUrl) {
      void this.router.navigate([this.returnUrl], {
        queryParams: this.returnStep ? { step: this.returnStep } : undefined
      });
    }
  }

  removeServer(server: CredentialSummary): Promise<void> {
    return this.remove(server.id, server.label,
      'DeployAt forgets this server and its token. Nothing on the server is touched, and you can connect it again later.',
      () => this.store.remove(server.id), () => this.store.load());
  }

  removeAccount(credential: CredentialSummary, name: string): Promise<void> {
    return this.remove(credential.id, name,
      `DeployAt forgets your ${name} account. Nothing at ${name} is touched, and you can connect it again later.`,
      () => this.store.remove(credential.id), () => this.store.load());
  }

  /**
   * The old words said apps would "fall back to local disk on their next deploy". They do not: the keys
   * stay on the app. What does happen is that the next storage connected here becomes theirs, so files
   * saved in this one stop showing, and nothing warned of that.
   */
  removeStorage(storage: StorageConnectionSummary): Promise<void> {
    return this.remove(storage.id, storage.label,
      'No file is deleted, and apps that already save files there keep working. But if you connect another storage ' +
      'later, those apps move to it the next time you publish, and the files in this one no longer show in them.',
      () => this.api.deleteStorageConnection(storage.id), () => this.loadStorage());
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
    await this.remove(connection.id, this.domainAccountName(connection),
      impact || 'We could not check which of your domains use this account. A domain that already works keeps ' +
        'working. One that is still being set up loses the record we added for it.',
      () => this.api.deleteDnsConnection(connection.id), () => this.loadDnsConnections());
  }

  private async remove(
    id: string, name: string, message: string, request: () => Observable<unknown>, reload: () => void
  ): Promise<void> {
    this.removalProblem.set(null);
    const confirmed = await this.confirm.ask({
      title: `Remove ${name}?`, message, confirmLabel: 'Remove', destructive: true
    });
    if (!confirmed) {
      return;
    }
    request().subscribe({
      next: () => {
        this.close();
        this.toast.success(`${name} removed`);
        reload();
      },
      error: (err: Refusal) => this.removalProblem.set({
        id, text: err?.error?.error?.message ?? 'It was not removed. Try again in a moment.'
      })
    });
  }
}

/** Hetzner puts the region in the address, so nobody has to be asked for it twice. */
function regionIn(address: string): string {
  return /^https?:\/\/([a-z0-9-]+)\.your-objectstorage\.com/i.exec(address.trim())?.[1].toLowerCase() ?? '';
}
