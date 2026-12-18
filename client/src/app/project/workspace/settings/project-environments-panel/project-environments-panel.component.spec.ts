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
    expect(rows[0].textContent).toContain('Your host calls it “production”');
  });

  it('says the Coolify environment is not known yet rather than leaving it blank', () => {
    project.set(withEnvironments([production({ coolifyEnvironmentName: null, coolifyEnvironmentUuid: null })]));
    fixture.detectChanges();

    expect(text()).toContain('Production');
    expect(text()).toContain('has not told us its name yet');
  });

  // Plan item 5.8: a pull request's preview is listed with its number, its address and when it goes away.
  const preview = (overrides: Partial<ProjectEnvironment> = {}): ProjectEnvironment =>
    production({
      id: 'env-row-12',
      name: 'pr-12',
      kind: EnvironmentKind.Preview,
      coolifyEnvironmentName: 'pr-12',
      coolifyEnvironmentUuid: 'env-pr-12',
      pullRequestNumber: 12,
      headBranch: 'feature/login',
      headSha: 'abc1234def',
      expiresAt: '2026-12-18T10:00:00Z',
      previewUrl: 'http://pr-12-web.203.0.113.7.sslip.io',
      stateReason: null,
      ...overrides
    });

  it('lists a preview with its pull request, a link to its address, and when it expires', () => {
    project.set(withEnvironments([production(), preview()]));
    fixture.detectChanges();

    const row: HTMLElement = fixture.nativeElement.querySelector('[data-environment-id="env-row-12"]');
    expect(row.textContent).toContain('pull request 12');
    const link = row.querySelector('a') as HTMLAnchorElement;
    expect(link.href).toContain('pr-12-web.203.0.113.7.sslip.io');
    expect(link.target).toBe('_blank');
    expect(row.textContent).toContain('until');
    expect(row.textContent).toContain('2026');
  });

  it('says a preview has no address yet rather than leaving it blank', () => {
    project.set(withEnvironments([preview({ previewUrl: null })]));
    fixture.detectChanges();

    const row: HTMLElement = fixture.nativeElement.querySelector('[data-environment-id="env-row-12"]');
    expect(row.querySelector('a')).toBeNull();
    expect(row.textContent).toContain('when it is first published');
  });

  it('says why a refused preview was not built', () => {
    project.set(withEnvironments([preview({ state: 'refused', previewUrl: null, stateReason: 'Not previewed: this pull request comes from a fork.' })]));
    fixture.detectChanges();

    expect(text()).toContain('comes from a fork');
  });

  it('says the live one is set up on the next publish when the API lists none', () => {
    project.set(withEnvironments([]));
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelectorAll('[data-environment-id]').length).toBe(0);
    expect(text()).toContain('next time you publish');
  });
});
