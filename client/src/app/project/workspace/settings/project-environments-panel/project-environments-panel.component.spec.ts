import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { EnvironmentKind, ProjectDetail, ProjectEnvironment } from '../../../../core/models/api.models';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';
import { ProjectEnvironmentsPanelComponent } from './project-environments-panel.component';

/**
 * Plan item 5.1: environments are first-class, and Settings says which one the app runs in and which
 * Coolify environment that is -- read-only, production only until previews arrive.
 */
describe('ProjectEnvironmentsPanelComponent', () => {
  let fixture: ComponentFixture<ProjectEnvironmentsPanelComponent>;
  const project = signal<ProjectDetail | null>(null);

  const production = (overrides: Partial<ProjectEnvironment> = {}): ProjectEnvironment => ({
    id: 'env-row-1',
    name: 'production',
    kind: EnvironmentKind.Production,
    state: 'active',
    coolifyEnvironmentName: 'production',
    coolifyEnvironmentUuid: 'env-1',
    pullRequestNumber: null,
    headBranch: null,
    headSha: null,
    expiresAt: null,
    createdAt: '2026-12-10T00:00:00Z',
    updatedAt: '2026-12-10T00:00:00Z',
    ...overrides
  });

  const withEnvironments = (environments: ProjectEnvironment[] | undefined): ProjectDetail => ({
    id: 'p1',
    name: 'breeze',
    githubRepoFullName: 'acme/breeze',
    defaultBranch: 'main',
    targets: [],
    environments
  });

  beforeEach(async () => {
    project.set(null);
    await TestBed.configureTestingModule({
      imports: [ProjectEnvironmentsPanelComponent],
      providers: [{ provide: ProjectWorkspaceContext, useValue: { project } }]
    }).compileComponents();
    fixture = TestBed.createComponent(ProjectEnvironmentsPanelComponent);
  });

  const text = (): string => (fixture.nativeElement as HTMLElement).textContent ?? '';

  it('names production and the Coolify environment it runs in', () => {
    project.set(withEnvironments([production()]));
    fixture.detectChanges();

    const rows = fixture.nativeElement.querySelectorAll('[data-environment-id]');
    expect(rows.length).toBe(1);
    expect(rows[0].textContent).toContain('Production');
    expect(rows[0].textContent).toContain('Coolify environment “production”');
  });

  it('says the Coolify environment is not known yet rather than leaving it blank', () => {
    project.set(withEnvironments([production({ coolifyEnvironmentName: null, coolifyEnvironmentUuid: null })]));
    fixture.detectChanges();

    expect(text()).toContain('Production');
    expect(text()).toContain('not recorded yet');
  });

  it('says production is set up on the next deploy when the API lists none', () => {
    project.set(withEnvironments([]));
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelectorAll('[data-environment-id]').length).toBe(0);
    expect(text()).toContain('next deploy');
  });
});
