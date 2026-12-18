import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ProjectHealthStatus } from '../../core/models/api.models';
import { ProjectHealthBannerComponent } from './project-health-banner.component';

describe('ProjectHealthBannerComponent', () => {
  function render(status: ProjectHealthStatus | null, summary?: string) {
    TestBed.configureTestingModule({ providers: [provideRouter([])] });
    const fixture = TestBed.createComponent(ProjectHealthBannerComponent);
    fixture.componentRef.setInput('projectId', 'p1');
    fixture.componentRef.setInput(
      'health',
      status && { status, summary, passedChecks: 9, totalChecks: 12, lastCheckedAt: new Date(Date.now() - 1_200_000).toISOString() }
    );
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('tells "could not check" apart from "not checked yet"', () => {
    expect(render(ProjectHealthStatus.Inconclusive).textContent).toContain('Could not check');
    TestBed.resetTestingModule();
    expect(render(null).textContent).toContain('Not checked yet');
  });

  // "All 9 checks passed" stood above "9 of 12 checks passed": the second number counted the skipped ones.
  it('gives one count, the one in the summary', () => {
    const text = render(ProjectHealthStatus.Healthy, 'All 9 checks passed.').textContent!;

    expect(text).toContain('All 9 checks passed.');
    expect(text).not.toContain('of 12');
    expect(text).toContain('Last looked 20 minutes ago.');
  });

  it('leads to the problem only when there is one', () => {
    expect(render(ProjectHealthStatus.Degraded).querySelector('a')?.getAttribute('href')).toBe('/projects/p1/troubleshoot');
    TestBed.resetTestingModule();
    expect(render(ProjectHealthStatus.Healthy).querySelector('a')).toBeNull();
  });
});
