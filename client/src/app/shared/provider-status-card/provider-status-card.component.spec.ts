import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ProviderStatusCardComponent } from './provider-status-card.component';

describe('ProviderStatusCardComponent', () => {
  let fixture: ComponentFixture<ProviderStatusCardComponent>;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ProviderStatusCardComponent],
      providers: [provideRouter([])]
    }).compileComponents();

    fixture = TestBed.createComponent(ProviderStatusCardComponent);
    fixture.componentRef.setInput('roleLabel', 'Your site');
    fixture.componentRef.setInput('providerName', 'vercel');
    fixture.componentRef.setInput('status', 'success');
    fixture.componentRef.setInput('deployUrl', 'https://example.com');
    fixture.detectChanges();
  });

  it('shows live link on success', () => {
    const link = fixture.nativeElement.querySelector('.live-link');
    expect(link).toBeTruthy();
    expect(link.getAttribute('href')).toBe('https://example.com');
  });

  it('emits expanded state when header is clicked', () => {
    let expanded: boolean | undefined;
    fixture.componentInstance.expandedChange.subscribe(value => {
      expanded = value;
    });

    fixture.nativeElement.querySelector('.provider-card__toggle').click();
    expect(expanded).toBe(true);
  });

  // Plan item 4.30 (D-C): a worker waiting on the pull request that adds its Dockerfile stage. The card
  // showed it as a failure before; the user needs the words and the link to the pull request.
  it('shows a target waiting on the user with a link to what it waits on, and no failure', () => {
    fixture.componentRef.setInput('status', 'waiting_for_you');
    fixture.componentRef.setInput('actionUrl', 'https://github.com/acme/demo/pull/42');
    fixture.detectChanges();

    const element: HTMLElement = fixture.nativeElement;
    const link = element.querySelector<HTMLAnchorElement>('.provider-card__action-link');
    expect(link).withContext('the pull request link').toBeTruthy();
    expect(link!.getAttribute('href')).toBe('https://github.com/acme/demo/pull/42');
    expect(element.querySelector('.provider-card__waiting')?.textContent).toContain('Waiting for you');
    expect(element.querySelector('.failure')).toBeNull();
  });

  // A Go app that would not start without ADMIN_EMAIL and ADMIN_PASSWORD showed "Failed" and "Needs attention",
  // its reason nine lines down the log. The card names the settings and leads to where they are added.
  it('shows a target that needs settings with the settings it named and a way to add them, and no failure', () => {
    fixture.componentRef.setInput('status', 'needs_settings');
    fixture.componentRef.setInput('settingsLink', '/projects/p1/settings');
    fixture.componentRef.setInput('lines', [
      { providerName: 'coolify', sequence: 1, line: 'Crash loop: the app crashed and restarted 7 times.' },
      { providerName: 'coolify', sequence: 2, line: 'Needs settings: the app built and started, then stopped because it is missing ADMIN_EMAIL and ADMIN_PASSWORD. Nothing in the code needs to change.' }
    ]);
    fixture.detectChanges();

    const element: HTMLElement = fixture.nativeElement;
    const block = element.querySelector('.provider-card__needs-settings');
    expect(block).withContext('the needs-settings block').toBeTruthy();
    expect(block!.textContent).toContain('ADMIN_EMAIL and ADMIN_PASSWORD');
    const link = block!.querySelector<HTMLAnchorElement>('a');
    expect(link?.getAttribute('href')).toBe('/projects/p1/settings#needed-settings');
    expect(link?.textContent).toContain('Add settings');
    expect(element.textContent).not.toContain('Needs attention');
    expect(element.querySelector('.failure')).toBeNull();
  });

  // Plan item 4.30 (D-B): a push that skipped this service still says why, on the card, not only in its log.
  it('shows why a skipped target was not rebuilt', () => {
    fixture.componentRef.setInput('status', 'skipped');
    fixture.componentRef.setInput('skipReason', 'nothing under api/ changed');
    fixture.detectChanges();

    const element: HTMLElement = fixture.nativeElement;
    expect(element.querySelector('.provider-card__note')?.textContent).toContain('nothing under api/ changed');
    expect(element.querySelector('.failure')).toBeNull();
  });
});
