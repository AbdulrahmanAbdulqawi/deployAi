import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { DeploymentPlanAmbiguity, DetectionAnswer, SpecOverrideDeployValue, SpecOverrideField } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { RepoFolderPickerComponent } from '../../shared/repo-folder-picker/repo-folder-picker.component';
import { DetectionQuestionComponent } from './detection-question.component';

/**
 * Detection used to settle a tie by silently taking the first candidate, so two apps in one
 * repository deployed whichever sorted first. A tie is now a question with one choice per candidate,
 * plus a way out when none of them is right.
 */
describe('DetectionQuestionComponent', () => {
  let fixture: ComponentFixture<DetectionQuestionComponent>;
  let answers: DetectionAnswer[];
  let api: { listRepoContents: jasmine.Spy };

  const ambiguity: DeploymentPlanAmbiguity = {
    field: SpecOverrideField.BuildContext,
    unitPath: 'api',
    candidates: ['api', 'backend'],
    reason: 'two folders could hold the server'
  };

  const host = (): HTMLElement => fixture.nativeElement as HTMLElement;

  const render = (value: DeploymentPlanAmbiguity = ambiguity) => {
    fixture.componentRef.setInput('ambiguity', value);
    fixture.componentRef.setInput('owner', 'tester');
    fixture.componentRef.setInput('repo', 'shop');
    fixture.componentRef.setInput('gitRef', 'abc123');
    fixture.detectChanges();
  };

  const radio = (label: string): HTMLInputElement => {
    const labels = Array.from(host().querySelectorAll('label'));
    const match = labels.find(item => (item.textContent ?? '').includes(label));
    expect(match).withContext(`a choice labelled ${label}`).toBeDefined();
    return match!.querySelector('input[type="radio"]') as HTMLInputElement;
  };

  beforeEach(async () => {
    api = {
      listRepoContents: jasmine.createSpy('listRepoContents').and.returnValue(of({ path: '', directories: [] }))
    };
    await TestBed.configureTestingModule({
      imports: [DetectionQuestionComponent],
      providers: [{ provide: ApiService, useValue: api }]
    }).compileComponents();

    fixture = TestBed.createComponent(DetectionQuestionComponent);
    answers = [];
    fixture.componentInstance.answered.subscribe(answer => answers.push(answer));
  });

  it('offers one choice per candidate, with the reason as help text', () => {
    render();

    expect(radio('api')).toBeTruthy();
    expect(radio('backend')).toBeTruthy();
    expect(host().textContent).toContain('two folders could hold the server');
  });

  it('emits the chosen candidate for the unit and field asked about', () => {
    render();

    radio('backend').click();
    fixture.detectChanges();

    expect(answers).toEqual([{ unitPath: 'api', field: SpecOverrideField.BuildContext, value: 'backend' }]);
  });

  it("opens the folder picker at the scanned ref on 'Somewhere else…', and emits the folder picked", () => {
    render();
    expect(fixture.debugElement.query(el => el.componentInstance instanceof RepoFolderPickerComponent)).toBeNull();

    radio('Somewhere else').click();
    fixture.detectChanges();

    const picker = fixture.debugElement.query(el => el.componentInstance instanceof RepoFolderPickerComponent);
    expect(picker).withContext('the folder picker').not.toBeNull();
    expect(api.listRepoContents).toHaveBeenCalledWith('tester', 'shop', jasmine.any(String), 'abc123');
    expect(answers).toEqual([]);

    (picker.componentInstance as RepoFolderPickerComponent).pathSelected.emit('services/api');

    expect(answers).toEqual([{ unitPath: 'api', field: SpecOverrideField.BuildContext, value: 'services/api' }]);
  });

  it('opens the picker straight away when there are more candidates than choices fit', () => {
    render({ ...ambiguity, candidates: ['a', 'b', 'c', 'd', 'e', 'f', 'g'] });

    expect(fixture.debugElement.query(el => el.componentInstance instanceof RepoFolderPickerComponent)).not.toBeNull();
  });

  /**
   * Plan item 1.43: a server detection cannot read beside a website it can. The plan used to come
   * from the classifier instead; now it is the website, and this one question about the server.
   */
  describe('a server detection cannot read', () => {
    const deployAlone: DeploymentPlanAmbiguity = {
      field: SpecOverrideField.Deploy,
      unitPath: 'api',
      candidates: [SpecOverrideDeployValue.False],
      reason: "found a PHP app at api; DeployAt cannot detect PHP yet. Deploy the website alone, or pick the server's folder if it is somewhere else."
    };

    it("offers 'Deploy the website alone' and 'Somewhere else…', never a bare 'false'", () => {
      render(deployAlone);

      expect(radio('Deploy the website alone')).toBeTruthy();
      expect(radio('Somewhere else')).toBeTruthy();
      expect(host().querySelectorAll('input[type="radio"]').length).toBe(2);
      expect(Array.from(host().querySelectorAll('label')).map(label => (label.textContent ?? '').trim()))
        .not.toContain('false');
      expect(host().textContent).toContain('DeployAt cannot detect PHP yet');
    });

    it("answers 'Deploy the website alone' as deploy=false on the server's folder", () => {
      render(deployAlone);

      radio('Deploy the website alone').click();
      fixture.detectChanges();

      expect(answers).toEqual([{ unitPath: 'api', field: SpecOverrideField.Deploy, value: SpecOverrideDeployValue.False }]);
    });

    it("answers 'Somewhere else…' with the folder picked", () => {
      render(deployAlone);

      radio('Somewhere else').click();
      fixture.detectChanges();
      const picker = fixture.debugElement.query(el => el.componentInstance instanceof RepoFolderPickerComponent);
      expect(picker).withContext('the folder picker').not.toBeNull();
      (picker.componentInstance as RepoFolderPickerComponent).pathSelected.emit('services/api');

      expect(answers).toEqual([{ unitPath: 'api', field: SpecOverrideField.Deploy, value: 'services/api' }]);
    });

    it('says why the folder picked cannot be used, instead of claiming it was chosen', () => {
      render(deployAlone);
      radio('Somewhere else').click();
      fixture.detectChanges();
      const picker = fixture.debugElement.query(el => el.componentInstance instanceof RepoFolderPickerComponent);
      (picker.componentInstance as RepoFolderPickerComponent).pathSelected.emit('legacy');
      fixture.componentRef.setInput('problem', 'DeployAt cannot deploy legacy either: No server unit at legacy.');
      fixture.detectChanges();

      expect(host().textContent).toContain('DeployAt cannot deploy legacy either: No server unit at legacy.');
      expect(host().textContent).not.toContain('You chose');
    });
  });
});
