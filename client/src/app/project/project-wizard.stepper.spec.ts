import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * The progress bar and the "Step 1 of 3" caption above it must count the same steps. On 2026-12-11
 * the bar had four parts under "Step 1 of 3", and the third step filled all four: a fixed four-part
 * bar mapped onto a three- or five-step flow.
 */
describe('ProjectWizardComponent stepper', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        {
          provide: ApiService,
          useValue: {
            listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
            getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
            getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] }))
          }
        },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load') } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  });

  const segments = () =>
    Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('.wizard-stepper__segment'));
  const filled = () => segments().filter(s => s.classList.contains('wizard-stepper__segment--filled')).length;
  const caption = () =>
    (fixture.nativeElement as HTMLElement).querySelector('.wizard-stepper__caption')?.textContent ?? '';

  it('has as many parts as the caption has steps, and fills one per step reached', () => {
    expect(caption()).toContain('Step 1 of 3');
    expect(segments().length).toBe(3);
    expect(filled()).toBe(1);

    component.step.set(3);
    fixture.detectChanges();

    expect(caption()).toContain('Step 3 of 3');
    expect(segments().length).toBe(3);
    expect(filled()).toBe(3);
  });

  it('grows to five parts when the flow has five steps', () => {
    component.step.set(4);
    fixture.detectChanges();

    expect(caption()).toContain('Step 4 of 5');
    expect(segments().length).toBe(5);
    expect(filled()).toBe(4);
  });
});
