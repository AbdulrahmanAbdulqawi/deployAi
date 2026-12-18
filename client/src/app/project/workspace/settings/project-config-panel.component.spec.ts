import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { EMPTY, of, throwError } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { ProjectConfigPanelComponent } from './project-config-panel.component';
import { DeploymentPlanKind } from '../../../core/models/api.models';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';

describe('ProjectConfigPanelComponent', () => {
  let fixture: ComponentFixture<ProjectConfigPanelComponent>;
  let component: ProjectConfigPanelComponent;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;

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
      'detectServerBuildProfile',
      'listSpecOverrides',
      'setSpecOverride',
      'deleteSpecOverride',
      'changeProjectShape'
    ]);
    api.getProject.and.returnValue(of(project) as any);
    api.listBranches.and.returnValue(of({ branches: [{ name: 'main' }] }) as any);
    api.listRepoContents.and.returnValue(of({ directories: [] }) as any);
    // Detection answers nothing unless a test says otherwise, so a folder pick keeps what was picked.
    api.detectBuildProfile.and.returnValue(EMPTY as any);
    api.detectServerBuildProfile.and.returnValue(EMPTY as any);
    api.listSpecOverrides.and.returnValue(of({ overrides: [] }) as any);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.returnValue(Promise.resolve(true));

    await TestBed.configureTestingModule({
      imports: [ProjectConfigPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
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

  describe('what is not saved yet', () => {
    const root = () => fixture.nativeElement as HTMLElement;
    const words = () => (root().textContent ?? '').replace(/\s+/g, ' ');
    const press = (label: string) => {
      Array.from(root().querySelectorAll('button')).find(b => b.textContent?.trim() === label)!.click();
      fixture.detectChanges();
    };

    it('offers to save only once something changed, and says so', () => {
      expect(words()).not.toContain('Not saved yet');
      expect(words()).not.toContain('Save changes');

      component.name = 'New name';
      fixture.detectChanges();

      expect(words()).toContain('Not saved yet');
      expect(words()).toContain('Save changes');
      // A name is not part of what runs, so nobody is told to publish for it.
      expect(words()).not.toContain('the next time you publish');
    });

    // The stored values were never updated after a save, so everything just saved still read as unsaved.
    it('has nothing left to save after a save', () => {
      api.updateProject.and.returnValue(of({ ...project, name: 'New name' }) as any);
      component.name = 'New name';
      fixture.detectChanges();
      press('Save changes');

      expect(component.hasUnsavedChanges()).toBeFalse();
      expect(words()).toContain('Changes saved.');
      expect(words()).not.toContain('Not saved yet');
    });

    it('puts back what was there on Undo, without sending anything', () => {
      component.name = 'New name';
      fixture.detectChanges();
      press('Undo');

      expect(component.name).toBe('Demo App');
      expect(words()).not.toContain('Not saved yet');
      expect(api.updateProject).not.toHaveBeenCalled();
    });

    it('can be loaded again after it failed to load', () => {
      api.getProject.and.returnValue(throwError(() => ({ status: 500 })));
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
      expect(words()).toContain('We could not load this part of the page');

      api.getProject.and.returnValue(of(project) as any);
      press('Try again');
      expect(component.name).toBe('Demo App');
    });
  });

  // Plan item 5.3: an opt-in, off unless the project says otherwise, saved with the rest of the page.
  describe('waiting for GitHub checks before deploying', () => {
    function checksToggle(): HTMLInputElement | null {
      const root = fixture.nativeElement as HTMLElement;
      const label = Array.from(root.querySelectorAll('label'))
        .find(l => l.textContent?.includes('Wait for my GitHub checks to pass first'));
      return label?.querySelector('input[type="checkbox"]') ?? null;
    }

    it('offers the toggle, off for a project that never turned it on', async () => {
      await fixture.whenStable();
      fixture.detectChanges();

      const toggle = checksToggle();
      expect(toggle).not.toBeNull();
      expect(toggle!.checked).toBeFalse();
    });

    it('shows it on for a project that turned it on', async () => {
      api.getProject.and.returnValue(of({ ...project, waitForChecksBeforeDeploy: true }) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();

      expect(checksToggle()!.checked).toBeTrue();
    });

    it('sends the choice when the page is saved', async () => {
      api.updateProject.and.returnValue(of({ ...project, waitForChecksBeforeDeploy: true }) as any);
      await fixture.whenStable();
      fixture.detectChanges();

      const toggle = checksToggle()!;
      toggle.click();
      fixture.detectChanges();
      component.save();

      expect(api.updateProject).toHaveBeenCalledWith('proj-1', jasmine.objectContaining({ waitForChecksBeforeDeploy: true }));
    });
  });

  // Plan item 5.4 (owner decision D-O): previews are opt-in per project, off by default.
  describe('previewing every pull request', () => {
    function previewsToggle(): HTMLInputElement | null {
      const root = fixture.nativeElement as HTMLElement;
      const label = Array.from(root.querySelectorAll('label'))
        .find(l => l.textContent?.includes('Preview every pull request'));
      return label?.querySelector('input[type="checkbox"]') ?? null;
    }

    it('offers the toggle, off for a project that never turned it on', async () => {
      await fixture.whenStable();
      fixture.detectChanges();

      const toggle = previewsToggle();
      expect(toggle).not.toBeNull();
      expect(toggle!.checked).toBeFalse();
    });

    it('shows it on for a project that turned it on', async () => {
      api.getProject.and.returnValue(of({ ...project, previewsEnabled: true }) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();

      expect(previewsToggle()!.checked).toBeTrue();
    });

    it('sends the choice when the page is saved', async () => {
      api.updateProject.and.returnValue(of({ ...project, previewsEnabled: true }) as any);
      await fixture.whenStable();
      fixture.detectChanges();

      previewsToggle()!.click();
      fixture.detectChanges();
      component.save();

      expect(api.updateProject).toHaveBeenCalledWith('proj-1', jasmine.objectContaining({ previewsEnabled: true }));
    });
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

    const press = (label: string): void => {
      Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('button'))
        .find(b => b.textContent?.includes(label))!.click();
      fixture.detectChanges();
    };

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

      // Every part's whole folder tree was open at once, on a page where hardly anybody changes a folder.
      expect(pickers()).toBe(0);
      expect(text()).toContain('Its folder: web');

      press('Change folder');
      expect(pickers()).toBe(1);
    });

    it('opens the folders by itself for a part that has none, since it cannot be published without', () => {
      load([{ ...coolifyTarget('site', { role: 'website' }), providerName: 'vercel' }]);

      expect(text()).toContain('No folder chosen');
      expect(pickers()).toBe(1);
    });

    it('keeps a read-only note instead of a picker for a compose target', () => {
      load([
        coolifyTarget('compose-id', { role: 'website', composeFileLocation: '/docker-compose.yml' }),
        coolifyTarget('pack-id', { role: 'website', coolifyBuildPack: 'dockercompose' })
      ]);

      expect(pickers()).toBe(0);
      expect(text()).toContain('Its folders are set in its compose file, in your code, so there is nothing to choose here.');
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

      press('Change folder');
      press('Read the folder again');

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

      expect(text()).toContain('We could not tell what is in this folder: more than one app at web');
      expect(target('website-id').detectionUnitPath).toBe('web');
      // An answer with no unit carries no values; it must not blank the ones the target has.
      expect(target('website-id').rootDirectory).toBe('web');
      expect(target('website-id').buildCommand).toBe('npm run build');
    });
  });
  // Plan item 2.16. The release command and health check path overrides existed in the API with no
  // screen to set them, and a UserSet health path is what decides whether a Nixpacks or user-Dockerfile
  // release waits for the app to answer (plan item 2.7). Each field is one override of one unit, and
  // a save sends only the fields that changed, as the folder settings do.
  describe('release command and health check path', () => {
    const coolifyTarget = (id: string, config: Record<string, unknown>) => ({
      id,
      providerName: 'coolify',
      credentialId: 'cred-1',
      providerProjectId: `${id}-uuid`,
      config: JSON.stringify(config)
    });

    const item = (unitPath: string, field: string, value: string, extra: Record<string, unknown> = {}) => ({
      unitPath,
      field,
      value,
      setBy: 'user-1',
      setAt: '2026-12-01T00:00:00Z',
      repositoryChangedSinceChosen: false,
      status: 'UserSet',
      evidence: [],
      stillApplies: true,
      notAppliedReason: null,
      detectionUnavailableReason: null,
      ...extra
    });

    const load = async (targets: ReturnType<typeof coolifyTarget>[], overrides: unknown[] = []) => {
      api.getProject.and.returnValue(of({ ...project, targets }) as any);
      api.listSpecOverrides.and.returnValue(of({ overrides }) as any);
      api.updateProject.and.returnValue(of({ ...project, targets }) as any);
      api.setSpecOverride.and.returnValue(of({}) as any);
      api.deleteSpecOverride.and.returnValue(of(null) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };

    const input = (field: string): HTMLInputElement | null =>
      (fixture.nativeElement as HTMLElement).querySelector(`input[data-override-field="${field}"]`);

    const type = (field: string, value: string) => {
      const el = input(field)!;
      el.value = value;
      el.dispatchEvent(new Event('input'));
      fixture.detectChanges();
    };

    const text = (): string =>
      ((fixture.nativeElement as HTMLElement).textContent ?? '').replace(/\s+/g, ' ');

    const server = () => coolifyTarget('server-id', { role: 'server', rootDirectory: 'api', detectionUnitPath: 'api' });

    it('prefills both fields from the overrides stored for the unit the target is bound to', async () => {
      await load([server()], [
        item('api', 'releaseCommand', 'npx prisma migrate deploy'),
        item('api', 'healthPath', '/healthz'),
        item('other', 'healthPath', '/elsewhere')
      ]);

      expect(api.listSpecOverrides).toHaveBeenCalledWith('proj-1');
      expect(input('releaseCommand')!.value).toBe('npx prisma migrate deploy');
      expect(input('healthPath')!.value).toBe('/healthz');
      expect(text()).toContain('A command, often one that updates the database. If it fails, the new version does not start.');
      expect(text()).toContain('An address inside your app that answers with 200 when it is ready. Visitors reach the new version only after it answers.');
    });

    it('editing the release command sends one PUT for that field and nothing for the untouched one', async () => {
      await load([server()], [item('api', 'healthPath', '/healthz')]);

      type('releaseCommand', 'npm run migrate');
      component.save();

      expect(api.setSpecOverride).toHaveBeenCalledOnceWith('proj-1',
        { unitPath: 'api', field: 'releaseCommand' as any, value: 'npm run migrate' });
      expect(api.deleteSpecOverride).not.toHaveBeenCalled();
    });

    it('clearing a stored value sends one DELETE', async () => {
      await load([server()], [item('api', 'healthPath', '/healthz')]);

      type('healthPath', '');
      component.save();

      expect(api.deleteSpecOverride).toHaveBeenCalledOnceWith('proj-1', 'api', 'healthPath' as any);
      expect(api.setSpecOverride).not.toHaveBeenCalled();
    });

    it('sends nothing for fields the user did not touch', async () => {
      await load([server()], [item('api', 'healthPath', '/healthz')]);

      component.save();

      expect(api.updateProject).toHaveBeenCalled();
      expect(api.setSpecOverride).not.toHaveBeenCalled();
      expect(api.deleteSpecOverride).not.toHaveBeenCalled();
    });

    it('asks for a first deploy instead of showing the inputs when the target is bound to no unit', async () => {
      await load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'api' })]);

      expect(input('releaseCommand')).toBeNull();
      expect(input('healthPath')).toBeNull();
      expect(text()).toContain('Publish once so we can find this part, then come back to set these.');
    });

    it('shows the inputs for a target bound to the repository root, whose unit path is empty', async () => {
      await load([coolifyTarget('server-id', { role: 'server', detectionUnitPath: '' })]);

      expect(input('releaseCommand')).not.toBeNull();
      expect(input('healthPath')).not.toBeNull();
    });

    it('offers a website a health check path but no release command', async () => {
      await load([coolifyTarget('website-id', { role: 'website', rootDirectory: 'web', detectionUnitPath: 'web' })]);

      expect(input('healthPath')).not.toBeNull();
      expect(input('releaseCommand')).toBeNull();
    });

    it('says when the repository changed since the choice, and why a choice no longer applies', async () => {
      await load([server()], [
        item('api', 'healthPath', '/healthz', { repositoryChangedSinceChosen: true }),
        item('api', 'releaseCommand', 'npm run migrate', { stillApplies: false, notAppliedReason: 'api is no longer an app DeployAt deploys.' })
      ]);

      expect(text()).toContain('Your code changed since you chose this');
      expect(text()).toContain('api is no longer an app DeployAt deploys.');
    });

    it('shows the server refusing a value under that field', async () => {
      await load([server()]);
      api.setSpecOverride.and.returnValue(throwError(() => ({
        status: 400,
        error: { error: { code: 'invalid_override', message: "'healthz' cannot be used for healthPath: start it with /, like /healthz." } }
      })));

      type('healthPath', 'healthz');
      component.save();
      fixture.detectChanges();

      const error = (fixture.nativeElement as HTMLElement).querySelector('[data-override-error="healthPath"]');
      expect(error?.textContent).toContain('start it with /, like /healthz');
      expect(component.isError()).toBeTrue();
    });

    // Review of 2.16: the drafts were filled for the unit the target was bound to when the page
    // loaded, but a Re-detect can bind it to another unit before Save. Compared against the new
    // unit's stored values, the untouched drafts read as edits, so Save deleted choices the user
    // never saw, or copied one unit's values onto another.
    describe('after a re-detect binds the target to another unit', () => {
      const rebindTo = (unitPath: string) => {
        api.detectServerBuildProfile.and.returnValue(of({
          rootDirectory: unitPath,
          serviceDirectory: unitPath,
          framework: 'node',
          evidence: {},
          unitPath,
          detection: { source: 'detection', unitPath, reason: null }
        }) as any);
        component.redetectBuildSettings(component.editableTargets()[0]);
        fixture.detectChanges();
      };

      it('saving sends no override request for a target that was bound to no unit', async () => {
        await load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'api' })], [
          item('api', 'releaseCommand', 'npx prisma migrate deploy'),
          item('api', 'healthPath', '/healthz')
        ]);

        rebindTo('api');
        component.save();

        expect(api.updateProject).toHaveBeenCalled();
        expect(api.setSpecOverride).not.toHaveBeenCalled();
        expect(api.deleteSpecOverride).not.toHaveBeenCalled();
      });

      it("saving neither deletes the new unit's choices nor copies the old unit's onto it", async () => {
        await load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'old', detectionUnitPath: 'old' })], [
          item('old', 'healthPath', '/old-health'),
          item('api', 'releaseCommand', 'npm run migrate')
        ]);

        rebindTo('api');
        component.save();
        fixture.detectChanges();
        await fixture.whenStable();
        fixture.detectChanges();

        expect(api.setSpecOverride).not.toHaveBeenCalled();
        expect(api.deleteSpecOverride).not.toHaveBeenCalled();
        expect(input('releaseCommand')!.value).toBe('npm run migrate');
        expect(input('healthPath')!.value).toBe('');
      });

      it('a value typed after the re-detect is stored for the unit the target is now bound to', async () => {
        await load([coolifyTarget('server-id', { role: 'server', rootDirectory: 'old', detectionUnitPath: 'old' })], [
          item('old', 'healthPath', '/old-health')
        ]);

        rebindTo('api');
        type('healthPath', '/ready');
        component.save();

        expect(api.setSpecOverride).toHaveBeenCalledOnceWith('proj-1',
          { unitPath: 'api', field: 'healthPath' as any, value: '/ready' });
        expect(api.deleteSpecOverride).not.toHaveBeenCalled();
      });
    });

    // Review of 2.16: a failed read left the fields empty with nothing said, which reads exactly
    // like an app with no release command or health path, while one may be stored and gating
    // every release (plan item 2.7). "Could not look" must not look like "found nothing".
    it('says the stored settings could not be read, instead of showing empty fields as if none were set', async () => {
      api.getProject.and.returnValue(of({ ...project, targets: [server()] }) as any);
      api.listSpecOverrides.and.returnValue(throwError(() => ({ status: 500 })));
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();

      expect(text()).toContain('We could not read what is set here now. What you type replaces it.');
    });

    it('says why a stored choice could not be checked against the repository', async () => {
      await load([server()], [
        item('api', 'healthPath', '/healthz', {
          stillApplies: null,
          repositoryChangedSinceChosen: null,
          detectionUnavailableReason: 'GitHub did not answer.'
        })
      ]);

      expect(text()).toContain('We could not check this against your code: GitHub did not answer.');
    });

    it('keeps a value just saved when reading the settings back fails, and does not send it again', async () => {
      await load([server()]);
      type('releaseCommand', 'npm run migrate');
      api.listSpecOverrides.and.returnValue(throwError(() => ({ status: 500 })));

      component.save();
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();

      expect(input('releaseCommand')!.value).toBe('npm run migrate');
      api.setSpecOverride.calls.reset();
      component.save();
      expect(api.setSpecOverride).not.toHaveBeenCalled();
      expect(api.deleteSpecOverride).not.toHaveBeenCalled();
    });
  });

  // Plan item 4.17 (D-M): whether the site and the API run as one compose app or as two apps is picked
  // by detection, and this page is the only place it can be changed.
  describe('how the site and the API run', () => {
    const composeProject = {
      ...project,
      targets: [
        {
          id: 'compose-id',
          providerName: 'coolify',
          credentialId: 'cred-1',
          providerProjectId: 'compose-uuid',
          config: JSON.stringify({
            role: 'website',
            framework: 'angular',
            rootDirectory: 'web',
            composeFileLocation: 'docker-compose.coolify.yml',
            composeServerDirectory: 'src/Api'
          })
        }
      ]
    };
    const twoAppProject = {
      ...project,
      targets: [
        {
          id: 'site-id',
          providerName: 'coolify',
          credentialId: 'cred-1',
          providerProjectId: 'site-uuid',
          config: JSON.stringify({ role: 'website', rootDirectory: 'web' })
        },
        {
          id: 'api-id',
          providerName: 'coolify',
          credentialId: 'cred-1',
          providerProjectId: 'api-uuid',
          config: JSON.stringify({ role: 'server', rootDirectory: '', serviceDirectory: 'src/Api' })
        }
      ]
    };

    function render(detail: unknown): HTMLElement {
      api.getProject.and.returnValue(of(detail) as any);
      fixture = TestBed.createComponent(ProjectConfigPanelComponent);
      component = fixture.componentInstance;
      fixture.detectChanges();
      return fixture.nativeElement as HTMLElement;
    }

    function switchButton(root: HTMLElement): HTMLButtonElement | null {
      return root.querySelector<HTMLButtonElement>('[data-shape-switch] button');
    }

    async function clickSwitch(root: HTMLElement): Promise<void> {
      switchButton(root)!.click();
      await fixture.whenStable();
      fixture.detectChanges();
    }

    // The switch creates a Coolify application (or proposes removing one), so it is asked about first.
    it('asks before creating the API its own Coolify app, naming the app and what happens to the addresses', async () => {
      const root = render({ ...composeProject, name: 'applyat' });
      api.changeProjectShape.and.returnValue(of({ planKind: 'coolify-fullstack', changed: true, changes: [], stillNeedsYou: [] }) as any);

      await clickSwitch(root);

      expect(confirm.ask).toHaveBeenCalledTimes(1);
      expect(confirm.ask.calls.mostRecent().args[0].message).toBe(
        'We create a second app on your host, applyat-api, for your server. ' +
        'Your website keeps its address and your server gets a new one.');
      expect(api.changeProjectShape).toHaveBeenCalledTimes(1);
    });

    it('asks before putting the API back inside the site\'s app', async () => {
      const root = render(twoAppProject);
      api.changeProjectShape.and.returnValue(of({ planKind: 'coolify-compose', changed: true, changes: [], stillNeedsYou: [] }) as any);

      await clickSwitch(root);

      expect(confirm.ask.calls.mostRecent().args[0].message).toBe(
        'Your server runs inside your website\'s app again, at your website\'s address. We ask before deleting the separate server app.');
      expect(api.changeProjectShape).toHaveBeenCalledTimes(1);
    });

    it('sends nothing when the switch is declined', async () => {
      const root = render(composeProject);
      confirm.ask.and.returnValue(Promise.resolve(false));

      await clickSwitch(root);

      expect(confirm.ask).toHaveBeenCalledTimes(1);
      expect(api.changeProjectShape).not.toHaveBeenCalled();
    });

    it('warns that unsaved edits on this page are lost, since the switch reads the app again', async () => {
      const root = render(composeProject);
      api.changeProjectShape.and.returnValue(of({ planKind: 'coolify-fullstack', changed: true, changes: [], stillNeedsYou: [] }) as any);
      component.name = 'Renamed but not saved';

      await clickSwitch(root);

      expect(confirm.ask.calls.mostRecent().args[0].message).toContain('unsaved changes');
    });

    it('does not mention unsaved changes when there are none', async () => {
      const root = render(composeProject);
      api.changeProjectShape.and.returnValue(of({ planKind: 'coolify-fullstack', changed: true, changes: [], stillNeedsYou: [] }) as any);

      await clickSwitch(root);

      expect(confirm.ask.calls.mostRecent().args[0].message).not.toContain('unsaved');
    });

    it('offers a compose app the switch to two apps, and says what changed and what is left', async () => {
      const root = render(composeProject);
      api.changeProjectShape.and.returnValue(of({
        planKind: 'coolify-fullstack',
        changed: true,
        changes: ['Your site and API are now two apps.'],
        stillNeedsYou: ['Publish asks once before adding the files two apps need.']
      }) as any);
      api.getProject.and.returnValue(of(twoAppProject) as any);

      expect(root.textContent).toContain('one app');
      await clickSwitch(root);

      expect(api.changeProjectShape).toHaveBeenCalledWith('proj-1', DeploymentPlanKind.CoolifyFullStack);
      const changes = Array.from(root.querySelectorAll('[data-shape-change]')).map(e => e.textContent?.trim());
      const todo = Array.from(root.querySelectorAll('[data-shape-todo]')).map(e => e.textContent?.trim());
      expect(changes).toEqual(['Your site and API are now two apps.']);
      expect(todo).toEqual(['Publish asks once before adding the files two apps need.']);
      // The targets are read again, so the page shows the two apps the switch made.
      expect(component.editableTargets().map(t => t.id)).toEqual(['site-id', 'api-id']);
    });

    it('offers a site and an API on two Coolify apps the switch back to one compose app', async () => {
      const root = render(twoAppProject);
      api.changeProjectShape.and.returnValue(of({
        planKind: 'coolify-compose', changed: true, changes: ['Now one app.'], stillNeedsYou: []
      }) as any);

      expect(root.textContent).toContain('two apps');
      await clickSwitch(root);

      expect(api.changeProjectShape).toHaveBeenCalledWith('proj-1', DeploymentPlanKind.CoolifyCompose);
    });

    it('says why a switch was refused, and keeps the page as it was', async () => {
      const root = render(composeProject);
      api.changeProjectShape.and.returnValue(throwError(() => ({
        error: { error: { message: 'DeployAt does not know where your API lives.' } }
      })));

      await clickSwitch(root);

      expect(root.textContent).toContain('DeployAt does not know where your API lives.');
      expect(component.editableTargets().map(t => t.id)).toEqual(['compose-id']);
    });

    it('offers no switch for an app that is not a site and an API on Coolify', () => {
      const root = render({
        ...project,
        targets: [{ id: 'r', providerName: 'railway', credentialId: 'c', providerProjectId: 'p', config: JSON.stringify({ role: 'server' }) }]
      });

      expect(root.querySelector('[data-shape-switch]')).toBeNull();
    });
  });
});
