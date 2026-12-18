import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { signal } from '@angular/core';
import { ProjectsStore } from '../core/stores/projects.store';
import { DashboardComponent } from './dashboard.component';
import { ProjectSummary } from '../core/models/api.models';

describe('DashboardComponent search filter', () => {
  let fixture: ComponentFixture<DashboardComponent>;
  let component: DashboardComponent;

  const projects: ProjectSummary[] = [
    { id: 'a', name: 'My storefront', githubRepoFullName: 'acme/storefront', defaultBranch: 'main', targets: [] },
    { id: 'b', name: 'Client portal', githubRepoFullName: 'acme/portal', defaultBranch: 'main', targets: [] },
    { id: 'c', name: 'Team wiki', githubRepoFullName: 'acme/wiki', defaultBranch: 'main', targets: [] }
  ];

  let shown: ReturnType<typeof signal<ProjectSummary[]>>;

  beforeEach(async () => {
    shown = signal(projects);
    const store = {
      projects: shown,
      loading: signal(false),
      error: signal<string | null>(null),
      deployingProjectId: signal<string | null>(null),
      isEmpty: () => false,
      hasProjects: () => true,
      load: jasmine.createSpy('load')
    };

    await TestBed.configureTestingModule({
      imports: [DashboardComponent],
      providers: [
        { provide: ProjectsStore, useValue: store },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(DashboardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  });

  it('returns every project when the search query is empty', () => {
    expect(component.filteredProjects().length).toBe(3);
  });

  it('filters by name, case-insensitively', () => {
    component.search.set('PORTAL');
    expect(component.filteredProjects().map(p => p.name)).toEqual(['Client portal']);
  });

  it('reports no matches when the filtered list is empty but the query is non-blank', () => {
    component.search.set('nonexistent');
    expect(component.filteredProjects().length).toBe(0);
    expect(component.noSearchMatches()).toBeTrue();
  });

  it('does not report no-matches for a blank query', () => {
    component.search.set('   ');
    expect(component.noSearchMatches()).toBeFalse();
  });

  const withStatus = (index: number, status: string): ProjectSummary => ({ ...projects[index], latestDeployment: { id: 'd', status } });

  it('puts apps that need the person first and keeps the rest in order', () => {
    shown.set([withStatus(0, 'success'), projects[1], withStatus(2, 'failed')]);

    expect(component.filteredProjects().map(p => p.id)).toEqual(['c', 'a', 'b']);
  });

  it('sums up how the apps stand', () => {
    expect(component.summary()).toBe('3 not published yet.');

    shown.set([withStatus(0, 'success'), withStatus(1, 'in_progress'), withStatus(2, 'needs_settings')]);
    expect(component.summary()).toBe('1 live, 1 being published, 1 needs a look.');

    shown.set([0, 1, 2].map(i => withStatus(i, 'success')));
    expect(component.summary()).toBe('All 3 are live.');
  });

  it('takes the person to the latest publish', () => {
    const router = TestBed.inject(Router) as jasmine.SpyObj<Router>;
    shown.set([withStatus(0, 'failed')]);
    component.openDeployment('a');

    expect(router.navigate).toHaveBeenCalledOnceWith(['/projects', 'a', 'deploy', 'd']);
  });
});
