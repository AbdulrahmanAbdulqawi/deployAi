import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DeploymentStatusStripComponent } from './deployment-status-strip.component';

describe('DeploymentStatusStripComponent', () => {
  function text(readiness: object | null): string {
    TestBed.configureTestingModule({ providers: [provideRouter([])] });
    const fixture = TestBed.createComponent(DeploymentStatusStripComponent);
    fixture.componentRef.setInput('projectId', 'p1');
    fixture.componentRef.setInput('readiness', readiness);
    fixture.detectChanges();
    return (fixture.nativeElement as HTMLElement).textContent!.trim();
  }
  const file = (severity: string) => ({ path: 'web/Dockerfile', reason: '', severity });

  it('says nothing when there is nothing to add', () => {
    expect(text({ isReady: true, usesSplitOrigin: true, missingFiles: [], warnings: [] })).toBe('');
  });

  // It said "Setup required before publish", though Publish is what adds the files.
  it('points to Publish for missing files, without the jargon', () => {
    const shown = text({ isReady: false, usesSplitOrigin: true, missingFiles: [file('blocking')], warnings: [] });

    expect(shown).toContain('When you press Publish');
    expect(shown.toLowerCase()).not.toContain('split-origin');
  });

  it('says optional improvements are not a fault', () => {
    expect(text({ isReady: true, usesSplitOrigin: true, missingFiles: [file('recommended')], warnings: [] })).toContain(
      'Nothing is broken.'
    );
  });
});
