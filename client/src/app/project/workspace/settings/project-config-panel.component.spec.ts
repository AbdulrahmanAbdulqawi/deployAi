import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { ProjectConfigPanelComponent } from './project-config-panel.component';

describe('ProjectConfigPanelComponent', () => {
  let fixture: ComponentFixture<ProjectConfigPanelComponent>;
  let component: ProjectConfigPanelComponent;
  let api: jasmine.SpyObj<ApiService>;

  const project = {
    id: 'proj-1',
    name: 'Demo App',
    defaultBranch: 'main',
    githubRepoFullName: 'acme/demo',
    targets: []
  };

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', ['getProject', 'listBranches', 'updateProject']);
    api.getProject.and.returnValue(of(project) as any);
    api.listBranches.and.returnValue(of({ branches: [{ name: 'main' }] }) as any);

    await TestBed.configureTestingModule({
      imports: [ProjectConfigPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } }
        }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectConfigPanelComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  });

  it('clears page loading after the project loads', () => {
    expect(component.pageLoading()).toBeFalse();
    expect(component.project()?.name).toBe('Demo App');
    expect(component.name).toBe('Demo App');
  });

  it('shows a load error when the project fetch fails', () => {
    api.getProject.and.returnValue(throwError(() => ({ error: { error: { message: 'Not found' } } })));

    fixture = TestBed.createComponent(ProjectConfigPanelComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    expect(component.pageLoading()).toBeFalse();
    expect(component.loadError()).toBe('Not found');
  });

  it('saves without navigating away, showing a success message', () => {
    api.updateProject.and.returnValue(of({ ...project }) as any);

    component.save();

    expect(api.updateProject).toHaveBeenCalled();
    expect(component.saving()).toBeFalse();
    expect(component.isError()).toBeFalse();
    expect(component.message()).toBe('Changes saved.');
  });

  it('shows an error message when saving fails', () => {
    api.updateProject.and.returnValue(throwError(() => ({ error: { error: { message: 'Nope' } } })));

    component.save();

    expect(component.saving()).toBeFalse();
    expect(component.isError()).toBeTrue();
    expect(component.message()).toBe('Nope');
  });

  // A coolify-fullstack app is two targets on the same provider. The folder pick used to match
  // on provider name alone, so choosing the server's folder moved the website there too, and it
  // set serviceDirectory = rootDirectory, collapsing a root-context build's split.
  describe('with a website and a server on the same Coolify instance', () => {
    const websiteConfig = {
      role: 'website',
      rootDirectory: 'client',
      outputDirectory: 'dist/client',
      framework: 'angular'
    };
    const serverConfig = {
      role: 'server',
      rootDirectory: '.',
      serviceDirectory: 'server/Api',
      dockerUsesRepositoryRoot: true,
      framework: 'dotnet'
    };
    const fullStack = {
      ...project,
      targets: [
        {
          id: 'website-id',
          providerName: 'coolify',
          credentialId: 'cred-1',
          providerProjectId: 'website-uuid',
          config: JSON.stringify(websiteConfig)
        },
        {
          id: 'server-id',
          providerName: 'coolify',
          credentialId: 'cred-1',
          providerProjectId: 'server-uuid',
          config: JSON.stringify(serverConfig)
        }
      ]
    };

    beforeEach(() => {
      api.getProject.and.returnValue(of(fullStack) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
    });

    function target(id: string) {
      return component.editableTargets().find(t => t.id === id)!;
    }

    it('selecting a folder on the server leaves the website unchanged', () => {
      component.onFolderSelected(target('server-id'), 'backend');

      expect(target('website-id').rootDirectory).toBe('client');
      expect(target('website-id').serviceDirectory).toBeUndefined();
      expect(target('server-id').rootDirectory).toBe('backend');
    });

    it('moves only the build root when the service directory was a different folder', () => {
      component.onFolderSelected(target('server-id'), 'backend');

      expect(target('server-id').rootDirectory).toBe('backend');
      expect(target('server-id').serviceDirectory).toBe('server/Api');
    });

    it('moves the service directory with the root when the two were the same folder', () => {
      component.editableTargets.update(targets =>
        targets.map(t => t.id === 'server-id' ? { ...t, rootDirectory: 'api', serviceDirectory: 'api' } : t));

      component.onFolderSelected(target('server-id'), 'backend');

      expect(target('server-id').rootDirectory).toBe('backend');
      expect(target('server-id').serviceDirectory).toBe('backend');
    });

    it('sends each target with its id, so the server matches it without guessing from provider and role', () => {
      api.updateProject.and.returnValue(of({ ...fullStack }) as any);

      component.save();

      const sent = api.updateProject.calls.mostRecent().args[1].targets!;
      expect(sent.map(t => t.id)).toEqual(['website-id', 'server-id']);
    });

    it('sends null for a field the user emptied, which is how the server clears it', () => {
      api.updateProject.and.returnValue(of({ ...fullStack }) as any);
      component.editableTargets.update(targets =>
        targets.map(t => t.id === 'website-id' ? { ...t, outputDirectory: undefined } : t));

      component.save();

      const sent = api.updateProject.calls.mostRecent().args[1].targets!;
      const website = JSON.parse(sent.find(t => t.id === 'website-id')!.config!);
      expect(website).toEqual({ role: 'website', outputDirectory: null });
    });

    it('saving after a folder pick on the server sends only that change', () => {
      api.updateProject.and.returnValue(of({ ...fullStack }) as any);

      component.onFolderSelected(target('server-id'), 'backend');
      component.save();

      const sent = api.updateProject.calls.mostRecent().args[1].targets!;
      const website = JSON.parse(sent.find(t => t.providerProjectId === 'website-uuid')!.config!);
      const server = JSON.parse(sent.find(t => t.providerProjectId === 'server-uuid')!.config!);
      // The server merges what it is sent into what it has stored, so anything sent is a change.
      expect(website).toEqual({ role: 'website' });
      expect(server).toEqual({ role: 'server', rootDirectory: 'backend' });
    });

    it('never sends an empty value for a field the user did not touch, since the server treats it as a clear', () => {
      const repoRootCompose = {
        ...project,
        targets: [{
          id: 'compose-id',
          providerName: 'coolify',
          credentialId: 'cred-1',
          providerProjectId: 'compose-uuid',
          config: JSON.stringify({
            role: 'website',
            composeFileLocation: '/docker-compose.yml',
            customDomain: 'app.example.com'
          })
        }]
      };
      api.getProject.and.returnValue(of(repoRootCompose) as any);
      api.updateProject.and.returnValue(of(repoRootCompose) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();

      component.save();

      const config = JSON.parse(api.updateProject.calls.mostRecent().args[1].targets![0].config!);
      for (const [key, value] of Object.entries(config)) {
        expect(value === '' || value === null).withContext(key).toBeFalse();
      }
    });
  });
});
