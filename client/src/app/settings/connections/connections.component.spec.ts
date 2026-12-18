import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import { ConnectionsComponent } from './connections.component';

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
    expect(fixture.componentInstance.storageBadge().label).toBe('Could not check');
    expect(fixture.componentInstance.statusFor(undefined).label).toBe('Not connected');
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
