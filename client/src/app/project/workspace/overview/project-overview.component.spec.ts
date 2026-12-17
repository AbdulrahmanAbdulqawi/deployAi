import { CUSTOM_ELEMENTS_SCHEMA, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { RouterLink, provideRouter } from '@angular/router';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { IconComponent } from '../../../shared/ui/icon/icon.component';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ProjectOverviewComponent } from './project-overview.component';

/**
 * Plan item 4.25: the wizard no longer asks for a domain, so the overview is where a deployed app is
 * offered one. It has to say the app is already live on its free address -- otherwise "Connect
 * domain" reads as a step the app still needs before anyone can reach it.
 */
describe('ProjectOverviewComponent domain offer', () => {
  let fixture: ComponentFixture<ProjectOverviewComponent>;
  const liveUrls = signal<{ label: string; url: string }[]>([]);

  beforeEach(async () => {
    liveUrls.set([]);
    await TestBed.configureTestingModule({
      imports: [ProjectOverviewComponent],
      providers: [
        provideRouter([]),
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['success', 'error']) },
        {
          provide: ProjectWorkspaceContext,
          useValue: {
            project: signal({ id: 'p1', name: 'breeze' }),
            projectId: signal('p1'),
            hasSplitOrigin: signal(false),
            deploymentReadiness: signal(null),
            loadingDeploymentReadiness: signal(false),
            lastDeployedLabel: signal(null),
            liveUrls,
            services: signal(null)
          }
        }
      ]
    })
      // The banners and status strip load their own data; this spec is about the domain card only.
      .overrideComponent(ProjectOverviewComponent, {
        set: { imports: [RouterLink, IconComponent, ButtonComponent], schemas: [CUSTOM_ELEMENTS_SCHEMA] }
      })
      .compileComponents();

    fixture = TestBed.createComponent(ProjectOverviewComponent);
  });

  const domainCard = (): HTMLElement =>
    [...fixture.nativeElement.querySelectorAll('section')]
      .find((section: HTMLElement) => section.textContent?.includes('Connect domain')) as HTMLElement;

  it('says the deployed app is live on its free address, and offers to connect a domain', () => {
    liveUrls.set([{ label: 'Live site', url: 'https://breeze.203.0.113.7.sslip.io/' }]);
    fixture.detectChanges();

    const card = domainCard();
    expect(card).toBeTruthy();
    expect(card.textContent).toContain('free address');
    expect(card.textContent).toContain('breeze.203.0.113.7.sslip.io');
    expect(card.querySelector('a[href$="/domains"]')).not.toBeNull();
  });

  it('before the first deploy, says the domain comes after it', () => {
    fixture.detectChanges();

    expect(domainCard().textContent).toContain('after the first deploy');
  });
});
