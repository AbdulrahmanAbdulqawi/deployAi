import { ComponentFixture, TestBed } from '@angular/core/testing';
import { DeployPlanComponent } from './deploy-plan.component';
import { DeploymentPlan, DeploymentPlanKind } from '../../core/models/api.models';

describe('DeployPlanComponent', () => {
  let fixture: ComponentFixture<DeployPlanComponent>;

  const plan: DeploymentPlan = {
    parts: [{ role: 'website', providerName: 'vercel' }],
    confidence: 'high',
    plainSummary: 'Looks like a website. We will put it on fast global hosting.'
  };

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [DeployPlanComponent]
    }).compileComponents();

    fixture = TestBed.createComponent(DeployPlanComponent);
    fixture.componentRef.setInput('plan', plan);
    fixture.componentRef.setInput('activeParts', plan.parts);
    fixture.detectChanges();
  });

  /** Opens the project choice, which plan item 4.23 keeps behind "Change". */
  function changeDestination(): void {
    const change = [...fixture.nativeElement.querySelectorAll('button')]
      .find((button: HTMLButtonElement) => button.textContent?.trim() === 'Change') as HTMLButtonElement | undefined;
    if (!change) {
      throw new Error('No "Change" control for the Coolify project.');
    }
    change.click();
    fixture.detectChanges();
  }

  /**
   * Plan item 4.23. The card's default is a new Coolify project named after the app, stated rather than
   * implied (4.15). The list of existing projects -- every live app's project among them, the one
   * choice that can put a new app next to something running -- is there only after "Change".
   */
  describe('when the default is a new Coolify project', () => {
    beforeEach(() => {
      fixture.componentRef.setInput('destinations', [
        { id: 'proj-live', name: 'live-shop' },
        { id: 'proj-app', name: 'applyat' },
        { id: '__new__', name: 'New Coolify project…' }
      ]);
      fixture.componentRef.setInput('newDestinationId', '__new__');
      fixture.componentRef.setInput('selectedDestinationId', '__new__');
      fixture.componentRef.setInput('newDestinationName', 'applyat-2');
      fixture.detectChanges();
    });

    it('says which new project the app goes into', () => {
      expect(fixture.nativeElement.textContent).toContain('New Coolify project: applyat-2');
    });

    it('does not list existing projects until the user asks to change it', () => {
      expect(fixture.nativeElement.querySelector('.plan-card__destination select')).toBeNull();
      expect(fixture.nativeElement.textContent).not.toContain('live-shop');

      changeDestination();

      const options = [...fixture.nativeElement.querySelectorAll('.plan-card__destination select option')]
        .map((option: HTMLOptionElement) => option.textContent?.trim());
      expect(options).toContain('live-shop');
    });

    it('can still deploy without opening the choice', () => {
      expect(fixture.componentInstance.canAccept()).toBeTrue();
    });
  });

  it('names an existing project when one is chosen, still behind "Change"', () => {
    fixture.componentRef.setInput('destinations', [
      { id: 'proj-live', name: 'live-shop' },
      { id: '__new__', name: 'New Coolify project…' }
    ]);
    fixture.componentRef.setInput('newDestinationId', '__new__');
    fixture.componentRef.setInput('selectedDestinationId', 'proj-live');
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('Coolify project: live-shop');
    expect(fixture.nativeElement.querySelector('.plan-card__destination select')).toBeNull();
  });

  it('shows the plain-language summary', () => {
    expect(fixture.nativeElement.textContent).toContain(plan.plainSummary);
  });

  it('says what each part is in words, with nothing the scan did not find', () => {
    const fullStackPlan: DeploymentPlan = {
      parts: [
        { role: 'website', providerName: 'coolify' },
        { role: 'server', providerName: 'coolify' }
      ],
      confidence: 'high',
      plainSummary: 'Deploy everything to Coolify.',
      planKind: DeploymentPlanKind.CoolifyFullStack
    };

    fixture.componentRef.setInput('plan', fullStackPlan);
    fixture.componentRef.setInput('activeParts', fullStackPlan.parts);
    fixture.detectChanges();

    const text = fixture.nativeElement.textContent;
    expect(text).toContain('What your visitors see.');
    expect(text).toContain('The part that works behind your website.');
    // The card used to print "Node.js 20.x" for every project, Python ones included; no scan said so.
    expect(text).not.toContain('Node.js');
  });

  it('does not call a part of a one-address app a site of its own', () => {
    const composePlan: DeploymentPlan = {
      parts: [
        { role: 'website', providerName: 'coolify' },
        { role: 'server', providerName: 'coolify' }
      ],
      confidence: 'high',
      plainSummary: 'Deploy everything to Coolify.',
      planKind: DeploymentPlanKind.CoolifyCompose
    };

    fixture.componentRef.setInput('plan', composePlan);
    fixture.componentRef.setInput('activeParts', composePlan.parts);
    fixture.detectChanges();

    const text = fixture.nativeElement.textContent;
    expect(text).toContain("Here's the plan");
    expect(text).not.toContain('Single-origin');
    // "Static site on Coolify" implies a second URL that a compose deployment does not have.
    expect(text).not.toContain('Static site on Coolify');
  });

  /**
   * The destination picker can offer "create a new project". Offering it without asking for the
   * name meant the recommended path submitted nameless and the provider refused. The name field
   * exists only while that option is selected, so an existing project never shows it.
   */
  it('asks for a name only when the new-destination option is selected', () => {
    fixture.componentRef.setInput('destinations', [
      { id: 'proj-a', name: 'alpha' },
      { id: 'proj-b', name: 'beta' },
      { id: '__new__', name: 'New Coolify project…' }
    ]);
    fixture.componentRef.setInput('newDestinationId', '__new__');
    fixture.componentRef.setInput('selectedDestinationId', 'proj-a');
    fixture.detectChanges();
    changeDestination();

    expect(fixture.nativeElement.textContent).not.toContain('New project name');

    fixture.componentRef.setInput('selectedDestinationId', '__new__');
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('New project name');
  });

  /**
   * With several projects and none matching the repository, nothing is chosen, and the select used to
   * show the first one anyway: Applyat's run (2026-12-10) displayed a live app's project as the place
   * the new app would land. An unchosen project reads as unchosen.
   */
  it('shows no project as chosen when none is', async () => {
    fixture.componentRef.setInput('destinations', [
      { id: 'proj-a', name: 'live-app' },
      { id: 'proj-b', name: 'test' }
    ]);
    fixture.componentRef.setInput('selectedDestinationId', '');
    fixture.detectChanges();
    await fixture.whenStable();

    const select = fixture.nativeElement.querySelector('.plan-card__destination select') as HTMLSelectElement;
    expect(select.selectedOptions[0]?.textContent?.trim()).toBe('Choose a project…');
  });

  /**
   * The card that refuses the deploy is where the offer to fix it belongs. It used to say "use
   * Manual override to set up these files, then come back" — a screen that reconfigures which
   * parts get deployed and never writes a file, for files DeployAI generates itself. A
   * non-technical user reads "manual override" as "you do this part by hand".
   */
  it('offers to write the missing files rather than sending the user to manual override', () => {
    const composePlan: DeploymentPlan = {
      parts: [
        { role: 'website', providerName: 'coolify' },
        { role: 'server', providerName: 'coolify' }
      ],
      confidence: 'high',
      plainSummary: 'Deploy everything to Coolify.',
      planKind: DeploymentPlanKind.CoolifyCompose
    };

    fixture.componentRef.setInput('plan', composePlan);
    fixture.componentRef.setInput('activeParts', composePlan.parts);
    fixture.componentRef.setInput('readiness', {
      isReady: false,
      usesSplitOrigin: false,
      usesSingleOriginCompose: true,
      warnings: [],
      missingFiles: [
        { path: 'docker-compose.coolify.yml', reason: 'A Docker Compose file is required.', severity: 'blocking' }
      ]
    });
    fixture.componentRef.setInput('canSetUpFiles', true);
    fixture.detectChanges();

    const text = fixture.nativeElement.textContent;
    expect(text).toContain('DeployAt adds');
    expect(text).not.toContain('to set up these files, then come back');
    // Plan item 4.22: files DeployAt writes are added on Publish after one approval (4.21), so they no
    // longer stop the deploy button and send the user through a pull request first.
    expect(text).not.toContain('missing files');
    expect(fixture.componentInstance.canAccept()).toBeTrue();
  });

  it('still refuses to deploy over a missing file DeployAt cannot write', () => {
    fixture.componentRef.setInput('readiness', {
      isReady: false,
      usesSplitOrigin: false,
      usesSingleOriginCompose: true,
      warnings: [],
      missingFiles: [{ path: 'Dockerfile', reason: 'Needed to build.', severity: 'blocking' }]
    });
    fixture.componentRef.setInput('canSetUpFiles', false);
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('missing files');
    expect(fixture.componentInstance.canAccept()).toBeFalse();
  });

  /**
   * With two servers the recommended path picked one silently — `servers[0]`, in whatever order
   * Coolify listed them — and the card never said which. Asked for the Helsinki box, an app could
   * land on the machine Coolify itself runs on, and nothing on screen would disagree.
   */
  describe('when the instance has more than one server', () => {
    const servers = [
      { id: 'srv-local', name: 'localhost' },
      { id: 'srv-hel1', name: 'hetzner-hel1-small' }
    ];

    beforeEach(() => {
      fixture.componentRef.setInput('servers', servers);
    });

    it('asks which server to deploy to', () => {
      fixture.componentRef.setInput('selectedServerId', '');
      fixture.detectChanges();

      const options = [...fixture.nativeElement.querySelectorAll('select option')]
        .map((option: HTMLOptionElement) => option.textContent?.trim());
      expect(options).toContain('localhost');
      expect(options).toContain('hetzner-hel1-small');
    });

    it('refuses to deploy until a server is chosen', () => {
      fixture.componentRef.setInput('selectedServerId', '');
      fixture.detectChanges();

      expect(fixture.componentInstance.canAccept()).toBeFalse();
    });

    it('deploys once one is', () => {
      fixture.componentRef.setInput('selectedServerId', 'srv-hel1');
      fixture.detectChanges();

      expect(fixture.componentInstance.canAccept()).toBeTrue();
    });

    // Plan item 4.24: a server remembered from an earlier app is named, not asked again.
    it('names a server already chosen instead of asking, with "Change" to ask', () => {
      fixture.componentRef.setInput('selectedServerId', 'srv-hel1');
      fixture.detectChanges();

      expect(fixture.nativeElement.textContent).toContain('Server: hetzner-hel1-small');
      expect(fixture.nativeElement.querySelector('select[aria-label="Server"]')).toBeNull();
    });

    it('reports the chosen server to its parent', () => {
      fixture.componentRef.setInput('selectedServerId', '');
      fixture.detectChanges();

      const emitted: string[] = [];
      fixture.componentInstance.serverChange.subscribe(id => emitted.push(id));
      const select: HTMLSelectElement = fixture.nativeElement.querySelector('select[aria-label="Server"]');
      select.value = select.options[2].value;
      select.dispatchEvent(new Event('change'));

      expect(emitted).toEqual(['srv-hel1']);
    });
  });

  /** One server is not a choice, and asking would be a question with one answer. */
  it('does not ask about the server when there is only one', () => {
    fixture.componentRef.setInput('servers', [{ id: 'srv-local', name: 'localhost' }]);
    fixture.componentRef.setInput('selectedServerId', 'srv-local');
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('select[aria-label="Server"]')).toBeNull();
    expect(fixture.componentInstance.canAccept()).toBeTrue();
  });

  it('reports the typed project name to its parent', () => {
    fixture.componentRef.setInput('destinations', [
      { id: 'proj-a', name: 'alpha' },
      { id: '__new__', name: 'New Coolify project…' }
    ]);
    fixture.componentRef.setInput('newDestinationId', '__new__');
    fixture.componentRef.setInput('selectedDestinationId', '__new__');
    fixture.detectChanges();
    changeDestination();

    const emitted: string[] = [];
    fixture.componentInstance.newDestinationNameChange.subscribe(name => emitted.push(name));
    const input: HTMLInputElement = fixture.nativeElement.querySelector('input[placeholder="my-app"]');
    input.value = 'deployai-shapes';
    input.dispatchEvent(new Event('input'));

    expect(emitted).toEqual(['deployai-shapes']);
  });
  /**
   * 2026-12-15: with both DeployAt's servers and their own Coolify connected, the card used whichever
   * connection came first and never said which. A test meant for DeployAt's servers went to the user's
   * own Coolify. With more than one, the card names where the app runs and lets the user change it.
   */
  describe('where it runs', () => {
    const connections = [
      { id: 'own', name: 'Homelab (your Coolify)' },
      { id: 'platform', name: "DeployAt's servers" }
    ];

    it('names the chosen connection when there is more than one', () => {
      fixture.componentRef.setInput('connections', connections);
      fixture.componentRef.setInput('selectedConnectionId', 'platform');
      fixture.detectChanges();

      const text = fixture.nativeElement.textContent as string;
      expect(text).toContain('Where it runs');
      expect(text).toContain("DeployAt's servers");
    });

    it('lets the user switch, and says so', () => {
      fixture.componentRef.setInput('connections', connections);
      fixture.componentRef.setInput('selectedConnectionId', 'own');
      fixture.detectChanges();
      const emitted: string[] = [];
      fixture.componentInstance.connectionChange.subscribe((id: string) => emitted.push(id));

      const select = fixture.nativeElement.querySelector('select[aria-label="Where it runs"]') as HTMLSelectElement;
      select.value = 'platform';
      select.dispatchEvent(new Event('change'));

      expect(emitted).toEqual(['platform']);
    });

    it('asks nothing with one connection', () => {
      fixture.componentRef.setInput('connections', [connections[1]]);
      fixture.componentRef.setInput('selectedConnectionId', 'platform');
      fixture.detectChanges();

      expect(fixture.nativeElement.textContent).not.toContain('Where it runs');
    });
  });
});
