import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { EMPTY, of, throwError } from 'rxjs';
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
    api = jasmine.createSpyObj('ApiService', [
      'getProject',
      'listBranches',
      'updateProject',
      'listRepoContents',
      'detectBuildProfile',
      'detectServerBuildProfile'
    ]);
    api.getProject.and.returnValue(of(project) as any);
    api.listBranches.and.returnValue(of({ branches: [{ name: 'main' }] }) as any);
    api.listRepoContents.and.returnValue(of({ directories: [] }) as any);
    // Detection answers nothing unless a test says otherwise, so a folder pick keeps what was picked.
    api.detectBuildProfile.and.returnValue(EMPTY as any);
    api.detectServerBuildProfile.and.returnValue(EMPTY as any);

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

  // Plan item 1.38. Coolify targets had no folder picker, only a note, and re-detect existed for
  // Vercel and Railway alone and chose its endpoint by provider name — so a Coolify server could
  // not be pointed at a new folder from here, and a website and server on one Coolify instance
  // could never be told apart. The endpoint is chosen by role now, and the answer says why.
  describe('Coolify folders and role-keyed re-detect', () => {
    const coolifyTarget = (id: string, config: Record<string, unknown>) => ({
      id,
      providerName: 'coolify',
      credentialId: 'cred-1',
      providerProjectId: `${id}-uuid`,
      config: JSON.stringify(config)
    });

    const load = (targets: ReturnType<typeof coolifyTarget>[]) => {
      api.getProject.and.returnValue(of({ ...project, targets }) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
    };

    const text = (): string =>
      ((fixture.nativeElement as HTMLElement).textContent ?? '').replace(/\s+/g, ' ');

    const pickers = (): number =>
      (fixture.nativeElement as HTMLElement).querySelectorAll('app-repo-folder-picker').length;

    const target = (id: string) => component.editableTargets().find(t => t.id === id)!;

    const serverProfile = {
      rootDirectory: 'backend/src/Api',
      serviceDirectory: 'backend/src/Api',
      framework: 'dotnet',
      buildCommand: 'dotnet publish',
      evidence: { framework: ['backend/src/Api/Api.csproj'] },
      unitPath: 'backend/src/Api',
      detection: { source: 'detection', unitPath: 'backend/src/Api', reason: null }
    };

    it('renders the folder picker for a Coolify website target', () => {
      load([coolifyTarget('website-id', { role: 'website', rootDirectory: 'web' })]);

      expect(pickers()).toBe(1);
    });

    it('keeps a read-only note instead of a picker for a compose target', () => {
      load([
        coolifyTarget('compose-id', { role: 'website', composeFileLocation: '/docker-compose.yml' }),
        coolifyTarget('pack-id', { role: 'website', coolifyBuildPack: 'dockercompose' })
      ]);

      expect(pickers()).toBe(0);
      expect(text()).toContain('This app deploys from a compose file; its folders are set in the compose file.');
    });

    it('re-detects a Coolify server through the server endpoint, chosen by role', () => {
      load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'backend', serviceDirectory: 'backend' })]);
      api.detectServerBuildProfile.and.returnValue(of(serverProfile) as any);

      component.redetectBuildSettings(target('server-id'));

      expect(api.detectServerBuildProfile).toHaveBeenCalledWith('acme', 'demo', 'backend', 'main');
      expect(api.detectBuildProfile).not.toHaveBeenCalled();
      expect(target('server-id').serviceDirectory).toBe('backend/src/Api');
    });

    it('re-detects a Coolify website through the website endpoint, chosen by role', () => {
      load([coolifyTarget('website-id', { role: 'website', rootDirectory: 'web' })]);

      component.redetectBuildSettings(target('website-id'));

      expect(api.detectBuildProfile).toHaveBeenCalledWith('acme', 'demo', 'web', 'main');
      expect(api.detectServerBuildProfile).not.toHaveBeenCalled();
    });

    it('a folder pick on one of two Coolify targets changes only that target', () => {
      load([
        coolifyTarget('website-id', { role: 'website', rootDirectory: 'client', framework: 'angular' }),
        coolifyTarget('server-id', { role: 'server', rootDirectory: 'server', serviceDirectory: 'server' })
      ]);
      api.detectServerBuildProfile.and.returnValue(of(serverProfile) as any);

      component.onFolderSelected(target('server-id'), 'backend');

      expect(api.detectServerBuildProfile).toHaveBeenCalledWith('acme', 'demo', 'backend', 'main');
      expect(target('server-id').serviceDirectory).toBe('backend/src/Api');
      expect(target('website-id').rootDirectory).toBe('client');
      expect(target('website-id').framework).toBe('angular');
      expect(target('website-id').detectionUnitPath).toBeUndefined();
    });

    it('saves the unit detection bound, so the next deploy builds that unit instead of clearing it', () => {
      load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'server', detectionUnitPath: 'server' })]);
      api.detectServerBuildProfile.and.returnValue(of(serverProfile) as any);
      api.updateProject.and.returnValue(of({ ...project }) as any);

      component.onFolderSelected(target('server-id'), 'backend');
      component.save();

      const sent = JSON.parse(api.updateProject.calls.mostRecent().args[1].targets![0].config!);
      expect(sent.detectionUnitPath).toBe('backend/src/Api');
    });

    it('says why, with the file each value was read from', () => {
      load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'backend' })]);
      api.detectServerBuildProfile.and.returnValue(of(serverProfile) as any);

      component.redetectBuildSettings(target('server-id'));
      fixture.detectChanges();

      expect(text()).toContain('.NET');
      expect(text()).toContain('because backend/src/Api/Api.csproj');
    });

    it('shows why detection could not answer, and keeps the settings it had', () => {
      load([coolifyTarget('website-id', { role: 'website', rootDirectory: 'web', buildCommand: 'npm run build', detectionUnitPath: 'web' })]);
      api.detectBuildProfile.and.returnValue(of({
        rootDirectory: null,
        buildCommand: null,
        installCommand: null,
        outputDirectory: null,
        framework: null,
        evidence: null,
        unitPath: null,
        detection: { source: 'unread', unitPath: null, reason: 'more than one app at web' }
      }) as any);

      component.redetectBuildSettings(target('website-id'));
      fixture.detectChanges();

      expect(text()).toContain('DeployAt could not detect this folder: more than one app at web');
      expect(target('website-id').detectionUnitPath).toBe('web');
      // An answer with no unit carries no values; it must not blank the ones the target has.
      expect(target('website-id').rootDirectory).toBe('web');
      expect(target('website-id').buildCommand).toBe('npm run build');
    });
  });
});
