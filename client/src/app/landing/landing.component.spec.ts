import { TestBed, fakeAsync, tick } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { routes } from '../app.routes';
import { guestGuard } from '../core/guards/auth.guard';
import { AuthService } from '../core/services/auth.service';
import { DEMO_STEP_MS, HERO_FLIP_DELAY_MS, LandingComponent, LandingPlace, STEP_IN_MS } from './landing.component';
import { LANDING_STORIES, LANDING_STORY_ORDER, LandingSignState, LandingStoryId, TellableStory } from './landing-stories';
import { PLAIN_PAGE } from './landing-plain';
import { LANDING_MOTION_KEY } from './landing-motion.service';
import { LAST_STORY_KEY, SESSION_STORY_KEY } from './landing-story-picker';

describe('LandingComponent', () => {
  function render(params: Record<string, string> = {}, query: Record<string, string> = {}) {
    const loginWithGitHub = jasmine.createSpy('loginWithGitHub');
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      imports: [LandingComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { data: {}, paramMap: convertToParamMap(params), queryParamMap: convertToParamMap(query) } }
        },
        { provide: AuthService, useValue: { loginWithGitHub } }
      ]
    });
    const fixture = TestBed.createComponent(LandingComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    return { fixture, root, loginWithGitHub, text: () => root.textContent ?? '' };
  }

  const shownStory = (root: HTMLElement) => root.querySelector('.lp')?.getAttribute('data-story');
  const headline = (root: HTMLElement) => root.querySelector('h1')?.textContent?.replace(/\s+/g, ' ').trim();

  beforeEach(() => {
    sessionStorage.removeItem(SESSION_STORY_KEY);
    localStorage.removeItem(LAST_STORY_KEY);
  });

  afterEach(() => {
    sessionStorage.removeItem(SESSION_STORY_KEY);
    localStorage.removeItem(LAST_STORY_KEY);
  });

  it('tells the story a link names, under that story’s own headline', () => {
    const { root } = render({ story: 'agencies' });

    expect(shownStory(root)).toBe(LandingStoryId.Agency);
    expect(headline(root)).toBe('Hear it from us, not from your client.');
  });

  it('also takes the story from ?story=', () => {
    const { root } = render({}, { story: 'vibe-coders' });

    expect(shownStory(root)).toBe(LandingStoryId.VibeCoder);
  });

  it('keeps the brand headline when the home page picks the story itself', () => {
    localStorage.setItem(LAST_STORY_KEY, LandingStoryId.Maker);

    const { root } = render();

    expect(shownStory(root)).toBe(LandingStoryId.VibeCoder);
    expect(headline(root)).toBe('You built it. Let’s open it.');
  });

  it('shows the same story when the page is loaded again in the same visit', () => {
    const first = shownStory(render().root);

    expect(shownStory(render().root)).toBe(first);
  });

  it('shows a different story on the next visit', () => {
    const first = shownStory(render().root);
    sessionStorage.removeItem(SESSION_STORY_KEY);

    expect(shownStory(render().root)).not.toBe(first);
  });

  it('walks through every step of the demo and stops at the ends', () => {
    const { fixture, root, text } = render({ story: 'makers' });
    const stages = LANDING_STORIES[LandingStoryId.Maker].demo.stages;
    const back = () => Array.from(root.querySelectorAll<HTMLButtonElement>('.lp-demo__nav button'))[0];
    const next = () => Array.from(root.querySelectorAll<HTMLButtonElement>('.lp-demo__nav button'))[1];

    expect(back().disabled).toBeTrue();
    for (const stage of stages) {
      expect(text()).toContain(stage.title);
      next().click();
      fixture.detectChanges();
    }
    expect(next().disabled).toBeTrue();
    expect(text()).toContain(stages[stages.length - 1].title);
  });

  it('jumps to a step from its tab', () => {
    const { fixture, root, text } = render({ story: 'agencies' });
    const tabs = root.querySelectorAll<HTMLButtonElement>('.lp-stage-tab');

    tabs[3].click();
    fixture.detectChanges();

    expect(text()).toContain(LANDING_STORIES[LandingStoryId.Agency].demo.stages[3].title);
    expect(tabs[3].getAttribute('aria-pressed')).toBe('true');
  });

  it('links to the plain page and the other two stories, and not to the one on screen', () => {
    const { root } = render({ story: 'makers' });
    const links = Array.from(root.querySelectorAll<HTMLAnchorElement>('.lp-foot__stories a')).map(a => a.getAttribute('href'));

    expect(links).toEqual(['/for/everyone', '/for/vibe-coders', '/for/agencies']);
  });

  it('starts GitHub sign-in from the main button', () => {
    const { root, loginWithGitHub } = render({ story: 'makers' });

    root.querySelector<HTMLButtonElement>('.lp-hero .lp-btn')!.click();

    expect(loginWithGitHub).toHaveBeenCalled();
  });

  it('says the story is made up', () => {
    for (const id of LANDING_STORY_ORDER) {
      expect(render({ story: id }).text()).toContain('are made up');
    }
  });
});

describe('LandingComponent motion', () => {
  function render(reducedMotion = false) {
    spyOn(window, 'matchMedia').and.callFake(
      (query: string) => ({ matches: reducedMotion && query.includes('reduce'), media: query }) as MediaQueryList
    );
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      imports: [LandingComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { data: {}, paramMap: convertToParamMap({ story: 'agencies' }), queryParamMap: convertToParamMap({}) } }
        },
        { provide: AuthService, useValue: { loginWithGitHub: () => undefined } }
      ]
    });
    const fixture = TestBed.createComponent(LandingComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const stepTitle = () => root.querySelector('.lp-demo__title')?.textContent?.trim();
    const titles = LANDING_STORIES[LandingStoryId.Agency].demo.stages.map(stage => stage.title);
    return { fixture, root, component: fixture.componentInstance, stepTitle, titles };
  }

  it('turns the hero sign from CLOSED to OPEN shortly after the page loads', fakeAsync(() => {
    const { fixture, root } = render();
    const flip = () => root.querySelector('.lp-flip')!;

    expect(flip().classList).not.toContain('is-open');
    tick(HERO_FLIP_DELAY_MS);
    fixture.detectChanges();
    expect(flip().classList).toContain('is-open');

    fixture.destroy();
  }));

  it('lets the visitor turn the sign, and does not turn it back under them', fakeAsync(() => {
    const { fixture, root } = render();
    const sign = () => root.querySelector<HTMLButtonElement>('.lp-turn')!;
    const flip = () => root.querySelector('.lp-flip')!;

    sign().click();
    fixture.detectChanges();
    expect(flip().classList).toContain('is-open');
    expect(sign().getAttribute('aria-label')).toContain('OPEN');
    expect(root.querySelector('.lp-bell--ring')).not.toBeNull();

    tick(HERO_FLIP_DELAY_MS * 2);
    fixture.detectChanges();
    expect(flip().classList).toContain('is-open');

    sign().click();
    fixture.detectChanges();
    expect(flip().classList).not.toContain('is-open');
    expect(sign().getAttribute('aria-label')).toContain('CLOSED');

    fixture.destroy();
  }));

  it('plays the demo one step at a time while it is on screen', fakeAsync(() => {
    const { fixture, component, stepTitle, titles } = render();
    component.setDemoVisible(true);

    tick(DEMO_STEP_MS);
    fixture.detectChanges();
    expect(stepTitle()).toBe(titles[1]);

    tick(DEMO_STEP_MS);
    fixture.detectChanges();
    expect(stepTitle()).toBe(titles[2]);

    fixture.destroy();
  }));

  it('does not move the demo while it is off screen', fakeAsync(() => {
    const { fixture, component, stepTitle, titles } = render();
    component.setDemoVisible(true);
    component.setDemoVisible(false);

    tick(DEMO_STEP_MS * 3);
    fixture.detectChanges();
    expect(stepTitle()).toBe(titles[0]);

    fixture.destroy();
  }));

  it('stops playing for good once the visitor picks a step', fakeAsync(() => {
    const { fixture, root, component, stepTitle, titles } = render();
    component.setDemoVisible(true);

    root.querySelectorAll<HTMLButtonElement>('.lp-stage-tab')[4].click();
    tick(DEMO_STEP_MS * 3);
    fixture.detectChanges();

    expect(stepTitle()).toBe(titles[4]);
    expect(root.querySelector('.lp-play')?.textContent?.trim()).toBe('Play');
    fixture.destroy();
  }));

  it('pauses and plays again from the button', fakeAsync(() => {
    const { fixture, root, component, stepTitle, titles } = render();
    component.setDemoVisible(true);
    const play = () => root.querySelector<HTMLButtonElement>('.lp-play')!;

    play().click();
    fixture.detectChanges();
    tick(DEMO_STEP_MS * 2);
    fixture.detectChanges();
    expect(stepTitle()).toBe(titles[0]);
    expect(play().getAttribute('aria-pressed')).toBe('false');
    expect(root.querySelector('app-landing-scene')!.classList).toContain('is-paused');

    play().click();
    tick(DEMO_STEP_MS);
    fixture.detectChanges();
    expect(root.querySelector('app-landing-scene')!.classList).not.toContain('is-paused');
    expect(stepTitle()).toBe(titles[1]);

    fixture.destroy();
  }));

  it('with reduced motion, shows the sign open and never moves the demo on its own', fakeAsync(() => {
    const { fixture, root, component, stepTitle, titles } = render(true);
    component.setDemoVisible(true);

    expect(root.querySelector('.lp-flip')!.classList).toContain('is-open');
    expect(root.querySelector('.lp-play')).toBeNull();
    tick(DEMO_STEP_MS * 2);
    fixture.detectChanges();
    expect(stepTitle()).toBe(titles[0]);

    fixture.destroy();
  }));
});

describe('LandingComponent, the Start button', () => {
  beforeEach(() => localStorage.removeItem(LANDING_MOTION_KEY));
  afterEach(() => localStorage.removeItem(LANDING_MOTION_KEY));

  function render(asksForStill = true) {
    if (!jasmine.isSpy(window.matchMedia)) {
      spyOn(window, 'matchMedia').and.callFake(
        (query: string) => ({ matches: asksForStill && query.includes('reduce'), media: query }) as MediaQueryList
      );
    }
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      imports: [LandingComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { data: {}, paramMap: convertToParamMap({ story: 'makers' }), queryParamMap: convertToParamMap({}) } }
        },
        { provide: AuthService, useValue: { loginWithGitHub: () => undefined } }
      ]
    });
    const fixture = TestBed.createComponent(LandingComponent);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const button = () => root.querySelector<HTMLButtonElement>('.lp-start');
    const press = () => {
      button()!.click();
      fixture.detectChanges();
    };
    const motion = () => root.querySelector('.lp')!.getAttribute('data-motion');
    return { fixture, root, component: fixture.componentInstance, button, press, motion };
  }

  it('is offered only to a visitor whose computer asks for less motion', () => {
    const { button, motion } = render(false);

    expect(button()).toBeNull();
    expect(motion()).toBe('on');
  });

  it('sits just before the main button at the top', () => {
    const { button, motion } = render();

    expect(motion()).toBe('still');
    expect(button()!.getAttribute('aria-label')).toBe('Start animation');
    expect(button()!.nextElementSibling!.textContent).toContain(LANDING_STORIES[LandingStoryId.Maker].hero.cta);
  });

  it('brings the whole page to life: the sign turns and the demo walks', fakeAsync(() => {
    const { fixture, root, component, press, motion } = render();
    component.setDemoVisible(true);
    const flip = () => root.querySelector('.lp-flip')!.classList;
    const title = () => root.querySelector('.lp-demo__title')!.textContent;
    const stages = LANDING_STORIES[LandingStoryId.Maker].demo.stages;
    expect(root.querySelector('.lp-play')).toBeNull();

    press();
    expect(motion()).toBe('on');
    expect(root.querySelector('.lp-play')).not.toBeNull();
    expect(flip()).not.toContain('is-open');

    tick(HERO_FLIP_DELAY_MS);
    fixture.detectChanges();
    expect(flip()).toContain('is-open');

    tick(DEMO_STEP_MS - HERO_FLIP_DELAY_MS);
    fixture.detectChanges();
    expect(title()).toContain(stages[1].title);
    fixture.destroy();
  }));

  it('holds everything still again from the same button', fakeAsync(() => {
    const { fixture, root, component, button, press, motion } = render();
    component.setDemoVisible(true);
    press();
    expect(button()!.getAttribute('aria-label')).toBe('Stop animation');

    press();
    tick(DEMO_STEP_MS * 3);
    fixture.detectChanges();

    expect(motion()).toBe('still');
    expect(root.querySelector('.lp-flip')!.classList).toContain('is-open');
    expect(root.querySelector('.lp-demo__title')!.textContent).toContain(LANDING_STORIES[LandingStoryId.Maker].demo.stages[0].title);
    fixture.destroy();
  }));

  it('remembers the choice for the next visit, and forgets it once stopped', () => {
    const first = render();
    first.press();
    first.fixture.destroy();

    const second = render();
    expect(second.motion()).toBe('on');
    second.press();
    second.fixture.destroy();

    const third = render();
    expect(third.motion()).toBe('still');
    third.fixture.destroy();
  });

  it('leaves a visitor who is inside the shop where they are', fakeAsync(() => {
    const { fixture, root, component, press } = render();
    component.setDemoVisible(true);
    component.selectStage(LANDING_STORIES[LandingStoryId.Maker].demo.stages.findIndex(s => s.sign === LandingSignState.Open));
    component.stepInside();
    fixture.detectChanges();

    press();
    const step = component.stageIndex();
    tick(DEMO_STEP_MS * 2);
    fixture.detectChanges();

    expect(root.querySelector('app-landing-inside')).not.toBeNull();
    expect(component.stageIndex()).toBe(step);
    fixture.destroy();
  }));
});

describe('LandingComponent, stepping inside the shop', () => {
  function render(story: TellableStory, reducedMotion = true) {
    spyOn(window, 'matchMedia').and.callFake(
      (query: string) => ({ matches: reducedMotion && query.includes('reduce'), media: query }) as MediaQueryList
    );
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      imports: [LandingComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { data: {}, paramMap: convertToParamMap({ story }), queryParamMap: convertToParamMap({}) } }
        },
        { provide: AuthService, useValue: { loginWithGitHub: () => undefined } }
      ]
    });
    const fixture = TestBed.createComponent(LandingComponent);
    document.body.appendChild(fixture.nativeElement); // focus only moves to elements in the document
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const stages = LANDING_STORIES[story].demo.stages;
    const goTo = (index: number) => {
      root.querySelectorAll<HTMLButtonElement>('.lp-stage-tab')[index].click();
      fixture.detectChanges();
    };
    const button = (text: string) =>
      Array.from(root.querySelectorAll<HTMLButtonElement>('button')).find(b => b.textContent?.trim().endsWith(text));
    const press = (text: string) => {
      button(text)!.click();
      fixture.detectChanges();
    };
    return { fixture, root, stages, goTo, button, press, openStage: stages.findIndex(s => s.sign === LandingSignState.Open) };
  }

  for (const story of LANDING_STORY_ORDER) {
    it(`opens the ${story} app from the street, and lets the visitor back out`, () => {
      const { fixture, root, goTo, press, button, openStage, stages } = render(story);
      goTo(openStage);
      press('Step inside');

      expect(root.querySelector('.lp-demo')).toBeNull();
      expect(root.querySelector('app-landing-inside')!.textContent).toContain(LANDING_STORIES[story].demo.address);
      expect(root.querySelector('app-landing-inside')!.textContent).toContain('Example app');
      expect(document.activeElement).toBe(button('Back to the street')!);

      press('Back to the street');
      expect(root.querySelector('app-landing-inside')).toBeNull();
      expect(root.querySelector('.lp-demo__title')!.textContent).toContain(stages[openStage].title);
      expect(document.activeElement).toBe(button('Step inside')!);
      fixture.destroy();
    });
  }

  it('offers no way in until the sign says OPEN', () => {
    const { fixture, root, goTo, button, stages } = render(LandingStoryId.Maker);
    stages.forEach((stage, i) => {
      goTo(i);
      const open = stage.sign === LandingSignState.Open;
      expect(!!button('Step inside')).withContext(stage.name).toBe(open);
      expect(!!root.querySelector('button.door')).withContext(stage.name).toBe(open);
    });
    fixture.destroy();
  });

  it('goes back to the street when a step is picked from inside', () => {
    const { fixture, root, goTo, press, openStage, stages } = render(LandingStoryId.Maker);
    goTo(openStage);
    press('Step inside');
    goTo(1);

    expect(root.querySelector('app-landing-inside')).toBeNull();
    expect(root.querySelector('.lp-demo__title')!.textContent).toContain(stages[1].title);
    fixture.destroy();
  });

  it('leaves on Escape', () => {
    const { fixture, root, goTo, press, openStage } = render(LandingStoryId.Agency);
    goTo(openStage);
    press('Step inside');
    root.querySelector('.room')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();

    expect(root.querySelector('app-landing-inside')).toBeNull();
    fixture.destroy();
  });

  it('shows the door opening first, and a step picked meanwhile cancels the visit', fakeAsync(() => {
    const { fixture, root, goTo, openStage } = render(LandingStoryId.Maker, false);
    const door = () => root.querySelector<HTMLButtonElement>('button.door')!;
    goTo(openStage);
    door().click();
    fixture.detectChanges();
    expect(root.querySelector('app-landing-scene')!.classList).toContain('is-entering');
    expect(root.querySelector('app-landing-inside')).toBeNull();

    goTo(0);
    tick(STEP_IN_MS * 2);
    fixture.detectChanges();
    expect(root.querySelector('app-landing-inside')).toBeNull();

    goTo(openStage);
    door().click();
    tick(STEP_IN_MS);
    fixture.detectChanges();
    expect(root.querySelector('app-landing-inside')).not.toBeNull();

    // The demo was playing when they went in; it must not walk off without them.
    tick(DEMO_STEP_MS * 2);
    fixture.detectChanges();
    expect(root.querySelector('app-landing-inside')).not.toBeNull();
    fixture.destroy();
  }));
});

describe('landing routes', () => {
  it('gives every story its own link', () => {
    expect(routes.some(r => r.path === 'for/:story')).toBeTrue();
    for (const id of LANDING_STORY_ORDER) {
      expect(id).toMatch(/^[a-z-]+$/);
    }
  });
});

describe('LandingComponent, the plain front page', () => {
  function render() {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      imports: [LandingComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { data: { plain: true }, paramMap: convertToParamMap({}), queryParamMap: convertToParamMap({}) } }
        },
        { provide: AuthService, useValue: { loginWithGitHub: () => undefined } }
      ]
    });
    const fixture = TestBed.createComponent(LandingComponent);
    fixture.detectChanges();
    return { fixture, root: fixture.nativeElement as HTMLElement };
  }

  it('keeps the sign, the icons and the shop, and tells nobody’s story', () => {
    const { root } = render();

    for (const part of ['.lp-awning', '.lp-turn', 'app-landing-scene', 'app-landing-icon']) {
      expect(root.querySelector(part)).withContext(part).not.toBeNull();
    }
    expect(root.querySelector('h1')!.textContent).toContain('Put your GitHub project online.');
    expect(root.querySelector('.lp-meet__art')).toBeNull();

    const own = root.cloneNode(true) as HTMLElement;
    own.querySelector('#stories')!.remove();
    expect(own.textContent).not.toMatch(/Anna|Jade|Lina|Marco|Kessler|padlock/);
  });

  it('offers the stories as links, and does not use up a turn in their rotation', () => {
    sessionStorage.removeItem(SESSION_STORY_KEY);
    localStorage.removeItem(LAST_STORY_KEY);
    const { root } = render();
    const links = Array.from(root.querySelectorAll('#stories a')).map(a => a.getAttribute('href'));

    expect(links).toEqual(LANDING_STORY_ORDER.map(id => `/for/${id}`));
    expect(localStorage.getItem(LAST_STORY_KEY)).toBeNull();
  });

  it('lets the visitor into a working example on every step where the sign says OPEN', () => {
    const { fixture, root } = render();
    fixture.componentInstance.selectStage(PLAIN_PAGE.demo.stages.findIndex(s => s.sign === LandingSignState.Open));
    fixture.componentInstance.place.set(LandingPlace.Inside);
    fixture.detectChanges();

    expect(root.querySelector('app-landing-inside app-inside-bookings')!.textContent).toContain(PLAIN_PAGE.demo.address);
  });

  it('uses each drawing at most once', () => {
    const scenes = PLAIN_PAGE.demo.stages.map(stage => stage.scene);

    expect(new Set(scenes).size).toBe(scenes.length);
  });

  // Publishing a .NET server commits DeployAt's own Dockerfile, so neither may be promised, here or in a story.
  it('never promises to leave the project untouched', () => {
    expect(JSON.stringify([PLAIN_PAGE, LANDING_STORIES])).not.toMatch(/never (change|touch) (it|your project)|nothing changes/i);
    expect(render().root.textContent).toContain('DeployAt adds the files');
  });

  it('is the front page for signed-out visitors, and open to everyone at its own link', () => {
    const front = routes.find(route => route.path === '' && route.pathMatch === 'full')!;
    const open = routes.find(route => route.path === 'for/everyone')!;

    expect(front.data).toEqual({ plain: true });
    expect(front.canActivate).toEqual([guestGuard]);
    expect(open.data).toEqual({ plain: true });
    expect(routes.indexOf(open)).toBeLessThan(routes.findIndex(route => route.path === 'for/:story'));
  });
});
