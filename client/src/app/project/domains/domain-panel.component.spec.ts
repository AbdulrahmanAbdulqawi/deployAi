import { TestBed, discardPeriodicTasks, fakeAsync, flush, tick } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { DomainPanelComponent } from './domain-panel.component';
import { DomainSource, DomainStatus, ProjectDomain } from '../../core/models/api.models';

describe('DomainPanelComponent', () => {
  let fixture: ReturnType<typeof TestBed.createComponent<DomainPanelComponent>>;
  let component: DomainPanelComponent;
  let http: HttpTestingController;

  const domain = (overrides: Partial<ProjectDomain> = {}): ProjectDomain => ({
    id: 'domain-1',
    deployTargetId: 'target-1',
    hostname: 'app.example.com',
    displayHostname: 'app.example.com',
    source: DomainSource.UserProvided,
    status: DomainStatus.DnsPending,
    isPrimary: true,
    statusMessage: 'Waiting.',
    expectedAddress: '46.225.80.188',
    instruction: {
      type: 'A',
      name: 'app.example.com',
      value: '46.225.80.188',
      hint: 'Leave any proxy toggle off.',
    },
    certificateIssuer: null,
    certificateNotAfter: null,
    lastCheckedAt: null,
    ...overrides,
  });

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [DomainPanelComponent],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });

    fixture = TestBed.createComponent(DomainPanelComponent);
    component = fixture.componentInstance;
    component.projectId = 'project-1';
    component.deployTargetId = 'target-1';
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    fixture.destroy();
    http.verify();
  });

  function flushInitialRequests(domains: ProjectDomain[] = []): void {
    fixture.detectChanges();
    http.expectOne('/api/projects/project-1/domains').flush(domains);
    http
      .expectOne('/api/projects/project-1/domains/options')
      .flush({ suggestedSubdomain: null, zones: [] });
    fixture.detectChanges();

    // With no writable zone the panel offers the inline connect form, whose component asks the
    // server which providers exist and what each one needs.
    const providers = http.match('/api/dns/providers');
    providers.forEach((r) => r.flush({ providers: [] }));
    fixture.detectChanges();
  }

  // The distinction the whole feature rests on, carried all the way to the pixel: a check that
  // could not run must never read as the user's DNS being wrong.
  it('separates "we could not check" from a real failure', () => {
    expect(component.presentation(DomainStatus.DnsUnverifiable).tone).toBe('unknown');
    expect(component.presentation(DomainStatus.CertificateUnverifiable).tone).toBe('unknown');
    expect(component.presentation(DomainStatus.DnsFailed).tone).toBe('attention');
    expect(component.presentation(DomainStatus.CertificateFailed).tone).toBe('attention');
  });

  it('shows issuance as in progress rather than broken', () => {
    expect(component.presentation(DomainStatus.CertificatePending).tone).toBe('working');
    expect(component.presentation(DomainStatus.Assigned).tone).toBe('working');
    expect(component.presentation(DomainStatus.Active).tone).toBe('live');
  });

  it('shows the exact record to create when nothing can write it for the user', () => {
    flushInitialRequests([domain()]);

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).toContain('46.225.80.188');
    expect(text).toContain('add this record');
  });

  // A name under DeployAI's own zone is already covered by a wildcard record, so asking the user
  // to create one would be asking for work that is already done.
  it('hides the record instructions for a domain the platform already controls', () => {
    flushInitialRequests([domain({ source: DomainSource.PlatformSubdomain })]);

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).not.toContain('add this record');
  });

  it('hides the record instructions once the domain is live', () => {
    flushInitialRequests([domain({ status: DomainStatus.Active })]);

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).not.toContain('add this record');
  });

  it('offers a check-again button only once a domain has stopped moving', () => {
    expect(component.isSettled(domain({ status: DomainStatus.DnsUnverifiable }))).toBe(true);
    expect(component.isSettled(domain({ status: DomainStatus.DnsPending }))).toBe(false);
  });

  it('posts the typed domain against the browser-facing target', () => {
    flushInitialRequests();

    component.typedDomain = 'shop.example.com';
    component.add();

    const request = http.expectOne('/api/projects/project-1/domains');
    expect(request.request.body).toEqual({
      deployTargetId: 'target-1',
      domain: 'shop.example.com',
    });
    request.flush(domain({ hostname: 'shop.example.com' }));
  });

  // Behind a disclosure it was a footnote next to the work it removes: anyone who did not think to
  // open it went and edited DNS by hand, which is the outcome the whole feature exists to prevent.
  it('offers to connect DNS without anything needing to be opened first', () => {
    flushInitialRequests();

    const offer = fixture.nativeElement.querySelector('.domains__connect-offer');
    expect(offer).toBeTruthy();
    expect(offer.closest('details')).toBeNull();
    expect(offer.querySelector('app-dns-connect')).toBeTruthy();
  });

  // Nothing to offer once DeployAI can already write the record.
  it('drops the offer once a writable zone is connected', () => {
    fixture.detectChanges();
    http.expectOne('/api/projects/project-1/domains').flush([]);
    http.expectOne('/api/projects/project-1/domains/options').flush({
      suggestedSubdomain: null,
      zones: [
        {
          id: 'example.com',
          name: 'example.com',
          canWrite: true,
          usability: 'Ready',
          usabilityMessage: 'Ready.',
          accountName: null,
        },
      ],
    });
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('.domains__connect-offer')).toBeNull();
    expect(fixture.nativeElement.textContent).toContain('We can do everything for addresses that end in example.com');
  });

  it('surfaces the reason a domain was rejected', () => {
    flushInitialRequests();

    component.typedDomain = '*.example.com';
    component.add();

    http.expectOne('/api/projects/project-1/domains').flush(
      { error: { code: 'domain_invalid', message: 'Wildcard domains need a different check.' } },
      { status: 400, statusText: 'Bad Request' }
    );

    expect(component.error()).toContain('Wildcard');
  });

  const text = () => (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');
  const press = (label: string) => {
    const buttons = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('button'));
    buttons.find((b) => b.textContent!.trim() === label)!.click();
    fixture.detectChanges();
  };

  // It stayed on the first step until the page was reloaded by hand.
  it('keeps looking while an address is being set up, and stops when it is done', fakeAsync(() => {
    flushInitialRequests([domain({ source: DomainSource.ManagedZone })]);
    expect(text()).toContain('Step 1 of 3.');

    tick(DomainPanelComponent.LookAgainMs);
    http.expectOne('/api/projects/project-1/domains').flush([domain({ status: DomainStatus.CertificatePending })]);
    fixture.detectChanges();
    expect(text()).toContain('Step 3 of 3.');

    tick(DomainPanelComponent.LookAgainMs);
    http.expectOne('/api/projects/project-1/domains').flush([domain({ status: DomainStatus.Active })]);
    fixture.detectChanges();
    expect(text()).toContain('People can open your app here.');

    tick(DomainPanelComponent.LookAgainMs * 3);
    http.expectNone('/api/projects/project-1/domains');
  }));

  it('keeps what it knew when one look fails, and looks again', fakeAsync(() => {
    flushInitialRequests([domain()]);

    tick(DomainPanelComponent.LookAgainMs);
    http.expectOne('/api/projects/project-1/domains').flush(null, { status: 502, statusText: 'Bad Gateway' });
    fixture.detectChanges();
    expect(text()).toContain('app.example.com');
    expect(text()).not.toContain('could not load');

    tick(DomainPanelComponent.LookAgainMs);
    http.expectOne('/api/projects/project-1/domains').flush([domain({ status: DomainStatus.Active })]);
  }));

  it('stops looking when the page is left', fakeAsync(() => {
    flushInitialRequests([domain()]);
    fixture.destroy();
    tick(DomainPanelComponent.LookAgainMs * 2);
    http.expectNone('/api/projects/project-1/domains');
  }));

  // An empty list and a list that did not load both said "No domain yet".
  it('tells no address yet from addresses that could not be loaded', () => {
    fixture.detectChanges();
    expect(text()).not.toContain('You have not added one yet.');
    http.expectOne('/api/projects/project-1/domains').flush(null, { status: 500, statusText: 'Error' });
    http.expectOne('/api/projects/project-1/domains/options').flush({ suggestedSubdomain: null, zones: [] });
    fixture.detectChanges();
    http.match('/api/dns/providers').forEach((r) => r.flush({ providers: [] }));
    expect(text()).toContain('We could not load your addresses.');
    expect(text()).not.toContain('You have not added one yet.');

    press('Try again');
    http.expectOne('/api/projects/project-1/domains').flush([]);
    fixture.detectChanges();
    expect(text()).toContain('You have not added one yet.');
  });

  // One press took the address away.
  it('asks before it removes an address, and says what that means', fakeAsync(() => {
    flushInitialRequests([domain({ status: DomainStatus.Active })]);
    const ask = spyOn(TestBed.inject(ConfirmService), 'ask').and.resolveTo(false);

    press('Remove');
    flush();
    expect(ask.calls.mostRecent().args[0].message).toContain('take away the record you added');
    http.expectNone((request) => request.method === 'DELETE');

    ask.and.resolveTo(true);
    press('Remove');
    tick();
    http.expectOne((request) => request.method === 'DELETE').flush(null);
    fixture.detectChanges();
    expect(text()).toContain('You have not added one yet.');
    discardPeriodicTasks();
  }));

  it('says why an address cannot be removed', fakeAsync(() => {
    flushInitialRequests([domain({ status: DomainStatus.Active, source: DomainSource.PlatformSubdomain })]);
    spyOn(TestBed.inject(ConfirmService), 'ask').and.resolveTo(true);

    press('Remove');
    tick();
    http
      .expectOne((request) => request.method === 'DELETE')
      .flush({ error: { message: 'This address comes with every app.' } }, { status: 400, statusText: 'Bad Request' });
    fixture.detectChanges();
    expect(text()).toContain('This address comes with every app.');
  }));

  // The server answers with the one that is there; the page listed it twice.
  it('lists an address once when it is added again', () => {
    flushInitialRequests([domain({ status: DomainStatus.Active })]);
    component.typedDomain = 'app.example.com';
    component.add();
    http.expectOne('/api/projects/project-1/domains').flush(domain({ status: DomainStatus.Active }));

    expect(component.domains().length).toBe(1);
  });

  it('stops asking for the record once the address leads here', () => {
    expect(component.showsInstruction(domain({ status: DomainStatus.DnsFailed }))).toBeTrue();
    expect(component.showsInstruction(domain({ status: DomainStatus.CertificatePending }))).toBeFalse();
    expect(component.showsInstruction(domain({ status: DomainStatus.CertificateFailed }))).toBeFalse();
  });

  it('links an address only when it works', () => {
    flushInitialRequests([domain({ status: DomainStatus.Active })]);
    expect(fixture.nativeElement.querySelector('a[href="https://app.example.com"]')).not.toBeNull();

    component.domains.set([domain({ status: DomainStatus.CertificateFailed })]);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('a[href="https://app.example.com"]')).toBeNull();
  });

  // The server can only do this on Coolify; elsewhere the address ended in "could not check".
  it('says so when the app runs where an own address cannot be set up', () => {
    component.providerName = 'vercel';
    fixture.detectChanges();
    http.expectOne('/api/projects/project-1/domains').flush([]);
    fixture.detectChanges();

    expect(text()).toContain('This app runs on Vercel');
    expect(fixture.nativeElement.querySelector('input')).toBeNull();
  });
});
