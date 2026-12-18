import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { ConnectionsComponent, ReadState } from './connections.component';

/** A failed read showed "Not connected", which sends someone to connect a server they already have. */
describe('ConnectionsComponent when its accounts cannot be read', () => {
  let api: jasmine.SpyObj<ApiService>;
  let fixture: ComponentFixture<ConnectionsComponent>;
  const text = () => (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');

  beforeEach(() => {
    api = jasmine.createSpyObj<ApiService>('ApiService', [
      'getProviderHealth', 'getCredentials', 'getProviders', 'listStorageConnections', 'listDnsConnections'
    ]);
    api.getProviderHealth.and.returnValue(of({ providers: [] }) as never);
    api.getProviders.and.returnValue(of({ providers: [] }) as never);
    api.getCredentials.and.returnValue(of({ credentials: [] }) as never);
    api.listStorageConnections.and.returnValue(of({ connections: [] }) as never);
    api.listDnsConnections.and.returnValue(of({ connections: [] }) as never);
    TestBed.configureTestingModule({
      imports: [ConnectionsComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } }
      ]
    });
    fixture = TestBed.createComponent(ConnectionsComponent);
  });

  it('says not connected when it looked and found none', () => {
    fixture.detectChanges();
    expect(text()).toContain('Not connected');
    expect(text()).not.toContain('Could not check');
  });

  it('says could not check when it could not look', () => {
    const down = () => throwError(() => ({ status: 500 }));
    api.getCredentials.and.returnValue(down());
    api.listStorageConnections.and.returnValue(down());
    api.listDnsConnections.and.returnValue(down());
    fixture.detectChanges();

    expect(text()).not.toContain('Not connected');
    expect(text().match(/Could not check/g)!.length).toBe(3);
    expect(text()).toContain('Nothing was disconnected');
  });

  it('keeps one unread account from being counted as missing', () => {
    api.listStorageConnections.and.returnValue(throwError(() => ({ status: 500 })));
    fixture.detectChanges();
    expect(text().match(/Could not check/g)!.length).toBe(1);
    expect(text().match(/Not connected/g)!.length).toBe(2);
  });
});

/** A connected Porkbun account holding no domains showed blank space, which read as a connection that had failed. */
describe('ConnectionsComponent when a domains account lists nothing', () => {
  const connection = {
    id: 'dns-1', providerName: 'porkbun', displayName: 'Porkbun', label: 'Default',
    isValid: true, lastValidatedAt: null, expiresAt: null
  };
  const emptyMessage = 'These keys work, but there are no domains in this Porkbun account yet.';
  const note = (fixture: ComponentFixture<ConnectionsComponent>) =>
    (fixture.nativeElement as HTMLElement).querySelector('[data-testid="dns-empty"]')?.textContent?.trim();

  const render = (zones: unknown) => {
    const api = jasmine.createSpyObj<ApiService>('ApiService', [
      'getProviderHealth', 'getCredentials', 'getProviders', 'listStorageConnections', 'listDnsConnections', 'listDnsZones'
    ]);
    api.getProviderHealth.and.returnValue(of({ providers: [] }) as never);
    api.getProviders.and.returnValue(of({ providers: [] }) as never);
    api.getCredentials.and.returnValue(of({ credentials: [] }) as never);
    api.listStorageConnections.and.returnValue(of({ connections: [] }) as never);
    api.listDnsConnections.and.returnValue(of({ connections: [connection] }) as never);
    api.listDnsZones.and.returnValue(zones as never);
    TestBed.configureTestingModule({
      imports: [ConnectionsComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } }
      ]
    });
    const fixture = TestBed.createComponent(ConnectionsComponent);
    fixture.detectChanges();
    return fixture;
  };

  it('gives the reason the account is empty', () => {
    expect(note(render(of({ zones: [], connection, message: emptyMessage })))).toBe(emptyMessage);
  });

  it('says it could not look when the domains could not be read', () => {
    expect(note(render(throwError(() => ({ status: 500 }))))).toContain("couldn't check");
  });

  it('leaves the reconnect note to speak for a connection that stopped working', () => {
    const fixture = render(of({ zones: [], connection: { ...connection, isValid: false }, message: 'Rejected.' }));
    expect(note(fixture)).toBeUndefined();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('This connection stopped working');
  });

  it('adds nothing when there are domains to list', () => {
    const zone = { id: 'z', name: 'example.com', usability: 'ready', usabilityMessage: '', accountName: null };
    const fixture = render(of({ zones: [zone], connection, message: 'Connected. 1 of 1 domains are ready to use.' }));
    expect(note(fixture)).toBeUndefined();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('example.com');
  });
});

/** Everything around the reads: what a person can do here, and what they are told when it does not work. */
describe('ConnectionsComponent connecting and removing', () => {
  const server = {
    id: 'srv', providerName: 'coolify', label: 'Homelab', isValid: true,
    lastValidatedAt: new Date(Date.now() - 2 * 3600_000).toISOString(), instanceUrl: 'https://coolify.example.com'
  };
  const platform = { id: 'pf', providerName: 'coolify', label: 'DeployAt’s servers', isValid: true, isPlatform: true };
  const vercel = { id: 'v', providerName: 'vercel', label: 'Personal', isValid: false };
  const storage = {
    id: 'st', providerName: 'hetzner', label: 'Media', isValid: true, lastValidatedAt: null,
    endpoint: 'https://fsn1.your-objectstorage.com', region: 'fsn1'
  };
  const porkbun = {
    id: 'dns', providerName: 'porkbun', displayName: 'Porkbun', label: 'Default', isValid: true,
    lastValidatedAt: null, expiresAt: null
  };
  const refusal = (message: string) => throwError(() => ({ status: 400, error: { error: { message } } }));

  let api: jasmine.SpyObj<ApiService>;
  let ask: jasmine.Spy;
  let toasts: jasmine.Spy;
  let fixture: ComponentFixture<ConnectionsComponent>;
  const page = () => fixture.nativeElement as HTMLElement;
  const text = () => page().textContent!.replace(/\s+/g, ' ');
  const button = (name: string) => Array.from(page().querySelectorAll('button'))
    .find(b => (b.getAttribute('aria-label') ?? b.textContent!).replace(/\s+/g, ' ').trim() === name);
  const press = (name: string) => { button(name)!.click(); fixture.detectChanges(); };
  const settle = async () => { await fixture.whenStable(); fixture.detectChanges(); };

  function render(
    has: { credentials?: unknown[]; storage?: unknown[]; dns?: unknown[]; health?: unknown[] } = {},
    query: Record<string, string> = {}
  ): void {
    api = jasmine.createSpyObj<ApiService>('ApiService', [
      'getProviderHealth', 'getCredentials', 'getProviders', 'addCredential', 'deleteCredential', 'listProviderProjects',
      'listStorageConnections', 'createStorageConnection', 'deleteStorageConnection', 'importStorageConnection',
      'listDnsConnections', 'listDnsZones', 'listDnsProviders', 'getDnsDisconnectImpact', 'deleteDnsConnection'
    ]);
    api.getProviderHealth.and.returnValue(of({ providers: has.health ?? [] }) as never);
    api.getProviders.and.returnValue(of({ providers: [] }) as never);
    api.getCredentials.and.returnValue(of({ credentials: has.credentials ?? [] }) as never);
    api.listStorageConnections.and.returnValue(of({ connections: has.storage ?? [] }) as never);
    api.listDnsConnections.and.returnValue(of({ connections: has.dns ?? [] }) as never);
    api.listDnsZones.and.callFake(id => of({
      zones: [], connection: (has.dns as { id: string }[]).find(c => c.id === id), message: 'No domains in it yet.'
    }) as never);
    api.listDnsProviders.and.returnValue(of({ providers: [
      { name: 'cloudflare', displayName: 'Cloudflare', supportsApproval: false, fields: [] },
      { name: 'porkbun', displayName: 'Porkbun', supportsApproval: true, fields: [] }
    ] }) as never);
    TestBed.configureTestingModule({
      imports: [ConnectionsComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query) } } }
      ]
    });
    ask = spyOn(TestBed.inject(ConfirmService), 'ask').and.resolveTo(true);
    toasts = spyOn(TestBed.inject(ToastService), 'error');
    fixture = TestBed.createComponent(ConnectionsComponent);
    fixture.detectChanges();
  }

  it('tells someone on DeployAt’s servers that there is nothing to connect', () => {
    render({ credentials: [platform] });
    expect(text()).toContain('nothing you have to connect here');
    expect(text()).toContain('Not needed');
    expect(text()).not.toContain('Start with your server');
  });

  it('starts someone without either on their server', () => {
    render();
    expect(text()).toContain('Start with your server');
  });

  it('shows no “Not connected” while it is still looking', () => {
    render();
    const component = fixture.componentInstance;
    component.storageRead.set(ReadState.Reading);
    component.dnsRead.set(ReadState.Reading);
    component.store.loading.set(true);
    fixture.detectChanges();
    expect(text()).not.toContain('Not connected');
    expect(button('Connect your server')).toBeUndefined();
    expect(button('Connect file storage')).toBeUndefined();
  });

  it('lists every server, and says how long ago each was checked', () => {
    render({ credentials: [server, { ...server, id: 'two', label: 'Office' }] });
    expect(text()).toContain('Homelab');
    expect(text()).toContain('Office');
    expect(text()).toContain('Last checked 2 hours ago');
  });

  it('keeps the reason beside the form when a server does not answer', () => {
    render();
    press('Connect your server');
    const component = fixture.componentInstance;
    component.serverAddress = 'https://coolfy.example.com';
    component.serverToken = 'token';
    api.addCredential.and.returnValue(refusal('Nothing answered at https://coolfy.example.com.'));
    component.saveServer();
    fixture.detectChanges();

    expect(page().querySelector('form [role="alert"]')!.textContent).toContain('Nothing answered at https://coolfy.example.com.');
    expect(component.serverToken).toBe('token');
    expect(toasts).not.toHaveBeenCalled();
  });

  // The server updates by name, so an edited name left the broken connection in place and added a second.
  it('changes the token of the server it was asked to, under the name it has', () => {
    render({ credentials: [{ ...server, isValid: false }] });
    expect(text()).toContain('Coolify no longer accepts our token');
    press('Enter a new token for Homelab');
    const component = fixture.componentInstance;
    expect(page().querySelector('form')!.textContent).not.toContain('It tells your servers apart');
    component.serverToken = 'fresh';
    api.addCredential.and.returnValue(of({}) as never);
    component.saveServer();

    expect(api.addCredential).toHaveBeenCalledOnceWith('coolify', 'fresh', 'Homelab', 'https://coolify.example.com');
    expect(component.serverToken).toBe('');
    expect(component.openForm()).toBeNull();
  });

  it('does not let a new server take over the name, and the apps, of another', async () => {
    render({ credentials: [server] });
    press('Connect another server');
    const component = fixture.componentInstance;
    component.serverAddress = 'https://second.example.com';
    component.serverToken = 'token';
    component.serverName = ' homelab ';
    fixture.detectChanges();
    await settle();
    expect(text()).toContain('You already have a server with this name');
    component.saveServer();
    expect(api.addCredential).not.toHaveBeenCalled();
  });

  it('forgets what was typed when a form is closed, and opens one at a time', () => {
    render({ credentials: [server] });
    press('Connect another server');
    fixture.componentInstance.serverToken = 'secret';
    press('Connect file storage');
    expect(fixture.componentInstance.serverToken).toBe('');
    expect(page().querySelectorAll('form').length).toBe(1);
    expect(button('Connect file storage')!.getAttribute('aria-expanded')).toBe('true');
    press('Cancel');
    expect(page().querySelector('form')).toBeNull();
  });

  it('keeps the names of the apps that stop a server from being removed', async () => {
    render({ credentials: [server] });
    api.deleteCredential.and.returnValue(refusal('Bakery and Flowers still use this connection, so it was not removed.'));
    press('Remove Homelab');
    await settle();
    expect(ask.calls.mostRecent().args[0].title).toBe('Remove Homelab?');
    expect(page().querySelector('.ui-row [role="alert"]')!.textContent).toContain('Bakery and Flowers');
    expect(toasts).not.toHaveBeenCalled();
  });

  it('reads Hetzner’s region out of the address', () => {
    render();
    press('Connect file storage');
    const component = fixture.componentInstance;
    Object.assign(component, { storageAddress: 'https://hel1.your-objectstorage.com', storageAccessKey: 'a', storageSecretKey: 's' });
    api.createStorageConnection.and.returnValue(of({}) as never);
    component.saveStorage();
    expect(api.createStorageConnection.calls.mostRecent().args[0].region).toBe('hel1');
  });

  // With two, setting storage up for a new app stops to ask which one, and nothing can answer.
  it('changes the keys of the storage there is instead of offering a second', () => {
    render({ storage: [storage] });
    expect(button('Connect file storage')).toBeUndefined();
    press('Change keys for Media');
    expect(text()).toContain('Use keys from the same storage account');
    const component = fixture.componentInstance;
    Object.assign(component, {
      storageAddress: 'https://nbg1.your-objectstorage.com', storageAccessKey: 'a', storageSecretKey: 's'
    });
    api.createStorageConnection.and.returnValue(of({}) as never);
    component.saveStorage();
    expect(api.createStorageConnection.calls.mostRecent().args[0]).toEqual(
      jasmine.objectContaining({ label: 'Media', region: 'nbg1' }));
  });

  it('says what removing storage really does', async () => {
    render({ storage: [storage] });
    api.deleteStorageConnection.and.returnValue(of({}) as never);
    press('Remove Media');
    await settle();
    const asked = ask.calls.mostRecent().args[0];
    expect(asked.destructive).toBeTrue();
    expect(asked.message).toContain('keep working');
    expect(asked.message).toContain('no longer show');
    expect(api.deleteStorageConnection).toHaveBeenCalledOnceWith('st');
  });

  it('copies storage from an app, and keeps the reason when that app has none', () => {
    render({ credentials: [{ ...server, id: 'old', isValid: false }, server] });
    api.listProviderProjects.and.returnValue(of({ projects: [{ id: 'app', name: 'flowers-api' }] }) as never);
    press('Copy it from one of my apps');
    expect(api.listProviderProjects).toHaveBeenCalledOnceWith('srv');
    api.importStorageConnection.and.returnValue(refusal("That app doesn't have a complete storage setup to copy."));
    press('flowers-api');
    expect(page().querySelector('.ui-form [role="alert"]')!.textContent).toContain('complete storage setup');
  });

  it('does not call a list of apps it could not read an empty server', () => {
    render({ credentials: [server] });
    api.listProviderProjects.and.returnValue(throwError(() => ({ status: 500 })));
    press('Copy it from one of my apps');
    expect(text()).toContain('We could not read the apps on your server');
    expect(text()).not.toContain('There are no apps on your server yet');
  });

  it('never shows the name nobody gave a domain account', async () => {
    render({ dns: [porkbun] });
    expect(text()).not.toContain('Default');
    api.getDnsDisconnectImpact.and.returnValue(throwError(() => ({ status: 500 })));
    api.deleteDnsConnection.and.returnValue(of({}) as never);
    press('Remove Porkbun');
    await settle();
    const asked = ask.calls.mostRecent().args[0];
    expect(asked.title).toBe('Remove Porkbun?');
    expect(asked.message).toContain('We could not check which of your domains use this account');
  });

  it('opens on the company whose account stopped working', () => {
    render({ dns: [{ ...porkbun, id: 'cf', providerName: 'cloudflare', displayName: 'Cloudflare', isValid: false }] });
    press('Connect again: Cloudflare');
    const picked = page().querySelector('app-dns-connect [aria-pressed="true"]');
    expect(picked!.textContent).toContain('Cloudflare');
  });

  it('shows a Vercel account that stopped working without having to open anything, and no Railway', () => {
    render({
      credentials: [server, vercel],
      health: [{ name: 'vercel', status: 'degraded', message: 'Slow builds' }, { name: 'railway', status: 'incident' }]
    });
    expect(text()).toContain('Vercel no longer lets us in');
    expect(text()).toContain('Vercel says it has a problem right now (Slow builds)');
    expect(text()).not.toContain('Railway');
  });

  it('says nothing about a company the person does not use', () => {
    render({ credentials: [server], health: [{ name: 'vercel', status: 'incident' }] });
    expect(text()).not.toContain('Vercel');
  });

  it('gives someone sent here from a new app a way back', () => {
    render({}, { returnUrl: '/projects/new', step: '3' });
    const link = Array.from(page().querySelectorAll('a')).find(a => a.textContent === 'go back to it');
    expect(link!.getAttribute('href')).toBe('/projects/new?step=3');
  });

  it('keeps a sign-in that came back without an answer on the page', () => {
    render({ credentials: [vercel] }, { vercel: 'error' });
    expect(text()).toContain('Vercel was not connected, and nothing changed');
    expect(toasts).not.toHaveBeenCalled();
  });
});
