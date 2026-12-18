import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import { ProjectDetail } from '../../../../core/models/api.models';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';
import { ProjectDeletePanelComponent } from './project-delete-panel.component';

describe('ProjectDeletePanelComponent', () => {
  let fixture: ComponentFixture<ProjectDeletePanelComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let router: jasmine.SpyObj<Router>;
  const project = signal<ProjectDetail | null>(null);

  const app = (repo = 'acme/flowers') =>
    ({ id: 'p1', name: 'Flowers', githubRepoFullName: repo, defaultBranch: 'main', targets: [{ providerName: 'coolify' }] }) as unknown as ProjectDetail;
  const text = () => (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');
  const press = async () => {
    (fixture.nativeElement as HTMLElement).querySelector('button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
  };

  beforeEach(async () => {
    project.set(app());
    api = jasmine.createSpyObj('ApiService', ['deleteProject']);
    api.deleteProject.and.returnValue(of(undefined) as never);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.resolveTo(true);
    router = jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) });
    await TestBed.configureTestingModule({
      imports: [ProjectDeletePanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: Router, useValue: router },
        { provide: ProjectWorkspaceContext, useValue: { project } }
      ]
    }).compileComponents();
    fixture = TestBed.createComponent(ProjectDeletePanelComponent);
    fixture.detectChanges();
  });

  // It said it "unlinks its connected services", while the server deletes the databases with their data.
  it('says the databases and what is in them go too, on the page and in the question', async () => {
    expect(text()).toContain('with its databases and everything in them');
    expect(text()).not.toContain('unlink');

    await press();
    const question = confirm.ask.calls.mostRecent().args[0];
    expect(question.title).toBe('Delete Flowers?');
    expect(question.message).toContain('its databases and everything stored in them');
    expect(question.message).toContain('Your code on GitHub stays.');
  });

  it('does not promise that uploaded code stays', () => {
    project.set(app('_uploads/0f8fad5b-d9cb-469f-a165-70867728950e'));
    fixture.detectChanges();

    expect(text()).toContain('Keep your own copy of the code');
    expect(text()).not.toContain('GitHub');
  });

  it('deletes nothing on no', async () => {
    confirm.ask.and.resolveTo(false);
    await press();
    expect(api.deleteProject).not.toHaveBeenCalled();
  });

  it('goes back to the list of apps once it is deleted', async () => {
    await press();
    expect(api.deleteProject).toHaveBeenCalledWith('p1');
    expect(router.navigate).toHaveBeenCalledWith(['/dashboard']);
  });

  // The server names what is still standing; a toast took that away after a few seconds.
  it('keeps the reason on the page when something could not be deleted', async () => {
    const reason = 'These still exist on your server and were not removed: the database flowers-db.';
    api.deleteProject.and.returnValue(throwError(() => ({ error: { error: { message: reason } } })));
    await press();

    expect(text()).toContain(reason);
    expect(router.navigate).not.toHaveBeenCalled();
    expect((fixture.nativeElement as HTMLElement).querySelector('button')!.disabled).toBeFalse();
  });
});
