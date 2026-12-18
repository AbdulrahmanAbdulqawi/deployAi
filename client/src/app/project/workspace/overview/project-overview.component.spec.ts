import { CUSTOM_ELEMENTS_SCHEMA, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { RouterLink, provideRouter } from '@angular/router';
import { PublishState } from '../../../core/utils/publish-state';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { IconComponent } from '../../../shared/ui/icon/icon.component';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ProjectOverviewComponent } from './project-overview.component';
import { ShopFrontComponent } from './shop-front/shop-front.component';

describe('ProjectOverviewComponent', () => {
  interface Page {
    url?: string;
    published?: boolean;
    state?: PublishState;
    deployments?: LoadState;
    services?: LoadState;
    health?: string;
  }

  function render(page: Page) {
    TestBed.configureTestingModule({
      imports: [ProjectOverviewComponent],
      providers: [
        provideRouter([]),
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['success', 'error']) },
        {
          provide: ProjectWorkspaceContext,
          useValue: {
            project: signal({ id: 'p1', name: 'breeze', health: page.health ? { status: page.health } : null }),
            projectId: signal('p1'),
            hasSplitOrigin: signal(false),
            deploymentReadiness: signal(null),
            liveUrls: signal(page.url ? [{ label: 'Website', url: page.url }] : []),
            published: signal(page.published ?? !!page.url),
            publishState: signal(page.state ?? PublishState.Live),
            deploymentsState: signal(page.deployments ?? LoadState.Ready),
            servicesState: signal(page.services ?? LoadState.Ready),
            services: signal({
              applicationServices: [
                { id: 'w', providerName: 'coolify', role: 'website', displayName: 'breeze-web' },
                { id: 's', providerName: 'coolify', role: 'server', displayName: 'breeze-api' }
              ],
              dataServices: [{ id: 'd', providerName: 'coolify', databaseEngine: 'postgres', displayName: 'breeze-db' }]
            })
          }
        }
      ]
    })
      // The notices and the hourly check are tested on their own.
      .overrideComponent(ProjectOverviewComponent, {
        set: { imports: [RouterLink, IconComponent, ButtonComponent, ShopFrontComponent], schemas: [CUSTOM_ELEMENTS_SCHEMA] }
      });
    const fixture = TestBed.createComponent(ProjectOverviewComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    return {
      root,
      sign: root.querySelector('app-shop-front .word')!.textContent!.trim(),
      front: root.querySelector('.front')!.textContent!,
      ownAddress: root.querySelector('[data-test="own-address"]')!.textContent!,
      parts: Array.from(root.querySelectorAll('.parts li')).map((li) => li.textContent!.trim())
    };
  }

  it('opens the shop and gives the address of an app that is online', () => {
    const { root, sign, front } = render({ url: 'https://breeze.deployat.com/' });

    expect(sign).toBe('OPEN');
    expect(front).toContain('Your app is online.');
    const link = root.querySelector<HTMLAnchorElement>('.front__address')!;
    expect(link.textContent).toBe('breeze.deployat.com');
    expect(link.getAttribute('href')).toBe('https://breeze.deployat.com/');
  });

  it('says an app that never went online is not, and that it gets an address', () => {
    const { sign, front, ownAddress } = render({ state: PublishState.New });

    expect(sign).toBe('CLOSED');
    expect(front).toContain('Not online yet.');
    expect(ownAddress).toContain('with its first publish');
  });

  it('says SOON while the first publish runs', () => {
    expect(render({ state: PublishState.Working }).sign).toBe('SOON');
  });

  it('closes the shop when the hourly check found it down', () => {
    const { sign, front } = render({ url: 'https://breeze.deployat.com', health: 'down' });

    expect(sign).toBe('CLOSED');
    expect(front).toContain('may be down');
    expect(front).toContain('Find out why');
  });

  it('says neither open nor closed when nobody could look', () => {
    const { sign, front, ownAddress } = render({ state: PublishState.New, deployments: LoadState.Failed });

    expect(sign).toBe('?');
    expect(front).toContain('We could not see if it is online.');
    expect(ownAddress).not.toContain('first publish');
  });

  it('does not say an online app has no address when its address could not be read', () => {
    const { front } = render({ published: true, deployments: LoadState.Failed });

    expect(front).toContain('We could not read its address.');
    expect(front).not.toContain('It has no address');
  });

  it('names the parts by what they are, not by a status nobody checked', () => {
    const { parts } = render({});

    expect(parts).toEqual(['Websiteon Coolify', 'Serveron Coolify', 'PostgreSQL databaseon Coolify']);
  });

  // Plan item 4.25: "Connect your own" must not read as a step the app still needs.
  it('offers an own address as an extra while the free one works', () => {
    expect(render({ url: 'https://breeze.203.0.113.7.sslip.io/' }).ownAddress).toContain('The free address keeps working.');
  });

  it('does not offer an own address to an app that has one', () => {
    const { ownAddress } = render({ url: 'https://breeze.example' });

    expect(ownAddress).toContain('People can reach it at breeze.example');
    expect(ownAddress).not.toContain('Connect your own');
  });
});
