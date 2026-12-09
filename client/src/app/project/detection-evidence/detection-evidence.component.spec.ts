import { ComponentFixture, TestBed } from '@angular/core/testing';
import { DeploymentPlanPart, ProviderName } from '../../core/models/api.models';
import { DetectionEvidenceComponent } from './detection-evidence.component';

/**
 * The plan review used to state what it chose and never why, so a wrong guess looked exactly as
 * authoritative as a right one. Evidence is the file each answer was read from; a field with none
 * says so rather than inheriting the confidence of its neighbours.
 */
describe('DetectionEvidenceComponent', () => {
  let fixture: ComponentFixture<DetectionEvidenceComponent>;

  const render = (part: Partial<DeploymentPlanPart>): string => {
    fixture.componentRef.setInput('part', { role: 'website', providerName: ProviderName.Coolify, ...part });
    fixture.detectChanges();
    return ((fixture.nativeElement as HTMLElement).textContent ?? '').replace(/\s+/g, ' ').trim();
  };

  beforeEach(async () => {
    await TestBed.configureTestingModule({ imports: [DetectionEvidenceComponent] }).compileComponents();
    fixture = TestBed.createComponent(DetectionEvidenceComponent);
  });

  it('names the file each detected value was read from', () => {
    const text = render({
      framework: 'angular',
      rootDirectory: 'web',
      evidence: { framework: ['angular.json'], buildContext: ['web/package.json'] }
    });

    expect(text).toContain('Angular');
    expect(text).toContain('because angular.json');
    expect(text).toContain('because web/package.json');
    const code = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('code')).map(c => c.textContent);
    expect(code).toContain('angular.json');
  });

  it('says it could not tell for a field with no evidence', () => {
    const text = render({ framework: 'angular', evidence: { framework: ['angular.json'] } });

    expect(text).toContain('could not tell');
  });

  it('renders nothing for a part from the legacy classifier', () => {
    const text = render({ framework: 'angular', rootDirectory: 'web' });

    expect(text).toBe('');
    expect((fixture.nativeElement as HTMLElement).querySelector('ul, li, code')).toBeNull();
  });
});
