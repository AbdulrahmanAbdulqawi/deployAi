import { TestBed } from '@angular/core/testing';
import { DeploymentStatus, ProjectSummary } from '../../core/models/api.models';
import { ProjectCardComponent } from './project-card.component';

describe('ProjectCardComponent', () => {
  const hoursAgo = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString();

  function render(latestDeployment?: Partial<NonNullable<ProjectSummary['latestDeployment']>>, publishing = false) {
    const fixture = TestBed.createComponent(ProjectCardComponent);
    fixture.componentRef.setInput('project', {
      id: 'p1',
      name: 'Anna’s Flowers',
      githubRepoFullName: 'anna/flowers',
      defaultBranch: 'main',
      targets: [],
      latestDeployment: latestDeployment ? { id: 'd1', status: DeploymentStatus.Success, ...latestDeployment } : undefined
    });
    fixture.componentRef.setInput('publishing', publishing);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const buttons = () => Array.from(root.querySelectorAll<HTMLButtonElement>('.shop__actions button'));
    return { fixture, root, buttons, labels: () => buttons().map(b => b.textContent!.trim()), text: root.textContent! };
  }

  it('says a finished publish is live and when', () => {
    const { text, labels } = render({ completedAt: hoursAgo(3) });

    expect(text).toContain('Live');
    expect(text).toContain('Published 3 hours ago.');
    expect(labels()).toEqual(['Publish again']);
  });

  // It used to read "Updated 3h ago" for a failed publish too, which says the change is out.
  it('never calls a failed publish an update, and leads to the reason', () => {
    const { fixture, text, labels, buttons } = render({ status: DeploymentStatus.Failed, completedAt: hoursAgo(1) });
    const opened = jasmine.createSpy('openDeployment');
    fixture.componentInstance.openDeployment.subscribe(opened);

    expect(text).toContain('The last try, 1 hour ago, did not work.');
    expect(text).not.toMatch(/updated|published/i);
    expect(labels()).toEqual(['See what happened', 'Try again']);

    buttons()[0].click();
    expect(opened).toHaveBeenCalledOnceWith('p1');
  });

  it('offers the fix when there is one', () => {
    expect(render({ status: DeploymentStatus.Failed, canRequestClaudeFix: true }).labels()).toContain('Fix it');
  });

  it('asks for what only the person can do, without calling it a failure', () => {
    for (const status of [DeploymentStatus.WaitingForYou, DeploymentStatus.NeedsSettings]) {
      const { text, labels } = render({ status });

      expect(text).withContext(status).not.toMatch(/did not work|failed/i);
      expect(labels()[0]).withContext(status).toBe('See what it needs');
    }
  });

  it('does not offer Publish while a publish is running', () => {
    for (const status of [DeploymentStatus.Pending, DeploymentStatus.InProgress]) {
      expect(render({ status }).labels()).withContext(status).toEqual(['Watch it']);
    }
  });

  it('has nowhere to send the person in the moment before the publish has an address', () => {
    const { labels, buttons } = render({ id: 'pending', status: DeploymentStatus.InProgress }, true);

    expect(labels()).toEqual(['Publishing']);
    expect(buttons()[0].disabled).toBeTrue();
  });

  it('says an app has never been published', () => {
    const { text, labels } = render();

    expect(text).toContain('Not published yet.');
    expect(labels()).toEqual(['Publish']);
  });

  it('opens the app from its name, and publishes only from the Publish button', () => {
    const { fixture, root, buttons } = render();
    const open = jasmine.createSpy('open');
    const publish = jasmine.createSpy('publish');
    fixture.componentInstance.open.subscribe(open);
    fixture.componentInstance.publish.subscribe(publish);

    buttons()[0].click();
    expect(publish).toHaveBeenCalledOnceWith('p1');
    expect(open).not.toHaveBeenCalled();

    root.querySelector<HTMLButtonElement>('.shop__open')!.click();
    expect(open).toHaveBeenCalledOnceWith('p1');
    expect(publish).toHaveBeenCalledTimes(1);
  });

  it('shows the first letter when the app has no logo', () => {
    expect(render().root.querySelector('.shop__logo')!.textContent!.trim()).toBe('A');
  });
});
