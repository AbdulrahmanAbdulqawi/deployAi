import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { EMPTY, of } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';
import { ProjectConfigPanelComponent } from './project-config-panel.component';

/**
 * Two things the Settings page showed wrong on 2026-12-11, seen in Chrome against a live project.
 * The three on/off switches sat at three different places across the row, each just after its own
 * text. And a Coolify server card said Publish rebuilds "from the Git branch configured in Coolify",
 * which stopped being true at plan 0.3: every deploy sends Coolify the branch and the exact commit.
 */
describe('ProjectConfigPanelComponent display', () => {
  let fixture: ComponentFixture<ProjectConfigPanelComponent>;

  const coolifyTarget = (config: Record<string, unknown>) => ({
    id: 'target-1',
    providerName: 'coolify',
    credentialId: 'cred-1',
    providerProjectId: 'app-uuid',
    config: JSON.stringify(config)
  });

  async function load(targets: unknown[] = []): Promise<HTMLElement> {
    const api = jasmine.createSpyObj('ApiService', [
      'getProject', 'listBranches', 'listRepoContents', 'detectBuildProfile', 'detectServerBuildProfile',
      'listSpecOverrides'
    ]);
    api.getProject.and.returnValue(of({
      id: 'proj-1', name: 'Demo', defaultBranch: 'main', githubRepoFullName: 'acme/demo', targets
    }));
    api.listBranches.and.returnValue(of({ branches: [{ name: 'main' }] }));
    api.listRepoContents.and.returnValue(of({ directories: [] }));
    api.detectBuildProfile.and.returnValue(EMPTY);
    api.detectServerBuildProfile.and.returnValue(EMPTY);
    api.listSpecOverrides.and.returnValue(of({ overrides: [] }));

    await TestBed.configureTestingModule({
      imports: [ProjectConfigPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: jasmine.createSpyObj('ConfirmService', ['ask']) },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectConfigPanelComponent);
    const host = fixture.nativeElement as HTMLElement;
    host.style.display = 'block';
    host.style.width = '1000px';
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return host;
  }

  // The app's global form rule (styles/_patterns.scss) gives every input width: 100%, checkboxes
  // included, so each switch stretched over the space its text left and drew its box in the middle.
  // Unit tests do not load global styles, so the rule is added here.
  it('lines the on/off switches up on one edge, whatever their text', async () => {
    const globalFormRule = document.createElement('style');
    globalFormRule.textContent = 'input:not(.ui-input) { width: 100%; }';
    document.head.appendChild(globalFormRule);
    try {
      const host = await load();

      const boxes = Array.from(host.querySelectorAll<HTMLInputElement>('.edit__toggle input[type="checkbox"]'))
        .map(input => input.getBoundingClientRect());

      expect(boxes.length).toBe(3);
      const lefts = boxes.map(box => Math.round(box.left));
      expect(new Set(lefts).size).withContext(`left edges: ${lefts.join(', ')}`).toBe(1);
      expect(boxes.every(box => box.width < 40)).withContext(`widths: ${boxes.map(b => b.width).join(', ')}`).toBeTrue();
    } finally {
      globalFormRule.remove();
    }
  });

  it('says a Coolify publish builds the version branch at the commit being published', async () => {
    const host = await load([coolifyTarget({ role: 'server', rootDirectory: 'api' })]);
    const text = (host.textContent ?? '').replace(/\s+/g, ' ');

    expect(text).not.toContain('configured in Coolify');
    expect(text).toContain('the commit being published');
  });

  it('says a different branch stored in Coolify is replaced on the next publish, not used', async () => {
    const host = await load([coolifyTarget({ role: 'server', rootDirectory: 'api', coolifyGitBranch: 'develop' })]);
    const text = (host.textContent ?? '').replace(/\s+/g, ' ');

    expect(text).not.toContain('Coolify rebuilds from "develop"');
    expect(text).toContain('the next publish switches it to "main"');
  });
});
