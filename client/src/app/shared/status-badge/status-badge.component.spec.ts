import { ComponentFixture, TestBed } from '@angular/core/testing';
import { StatusBadgeComponent } from './status-badge.component';
import { DeploymentStatus } from '../../core/models/api.models';

describe('StatusBadgeComponent', () => {
  let fixture: ComponentFixture<StatusBadgeComponent>;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [StatusBadgeComponent]
    }).compileComponents();

    fixture = TestBed.createComponent(StatusBadgeComponent);
    fixture.componentRef.setInput('status', 'success');
    fixture.detectChanges();
  });

  // The badge renders as a bare dot unless a labelOverride is given, so the label lives in the
  // accessible name rather than the text. This spec asserted textContent and had been failing on
  // every CI run since the dot was introduced — a red build nobody could act on, which made the
  // whole pipeline useless as a signal.
  it('exposes the live label for success to assistive technology', () => {
    const badge = fixture.nativeElement.querySelector('.badge');

    expect(badge.getAttribute('title')).toBe('Live');
    expect(badge.getAttribute('aria-label')).toBe('Live');
  });

  it('renders the label as text when one is given to override the dot', () => {
    fixture.componentRef.setInput('labelOverride', 'Live');
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('Live');
  });

  it('maps failed status to plain language', () => {
    fixture.componentRef.setInput('status', 'failed');
    fixture.detectChanges();
    expect(fixture.componentInstance.label).toBe('Failed');
  });

  // Plan item 3.46: a push that changed nothing a service builds from is recorded as skipped. Before,
  // the badge fell through to 'Draft', which reads as a publish nobody started.
  it('says a publish with nothing to publish was nothing new, in a neutral colour', () => {
    fixture.componentRef.setInput('status', DeploymentStatus.Skipped);
    fixture.detectChanges();
    expect(fixture.componentInstance.label).toBe('Nothing new');
    expect(fixture.componentInstance.statusClass).toBe('idle');
  });

  // Plan item 4.30 (D-C): a worker waiting on its stage pull request waits on the user. It fell through to
  // 'Draft' here; it must read as something to do, never in the failure colour.
  it('shows a target waiting on the user as Waiting for you, not as a failure', () => {
    fixture.componentRef.setInput('status', DeploymentStatus.WaitingForYou);
    fixture.detectChanges();
    expect(fixture.componentInstance.label).toBe('Waiting for you');
    expect(fixture.componentInstance.statusClass).toBe('attention');
  });

  // Every button says Publish; a sign beside it saying Deploying reads as something else going on.
  it('calls a running publish Publishing, the word the buttons use', () => {
    fixture.componentRef.setInput('status', DeploymentStatus.InProgress);
    fixture.detectChanges();
    expect(fixture.componentInstance.label).toBe('Publishing');
  });

  // It read "…" and pulsed like something in progress, for a part nobody could ask about.
  it('says a part whose state is unknown could not be checked, in no colour of its own', () => {
    fixture.componentRef.setInput('kind', 'service');
    fixture.componentRef.setInput('status', 'unknown');
    fixture.detectChanges();
    expect(fixture.componentInstance.label).toBe('Could not check');
    expect(fixture.componentInstance.statusClass).toBe('unknown');
  });
});
