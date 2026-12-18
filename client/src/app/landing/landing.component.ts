import { DOCUMENT } from '@angular/common';
import { Component, DestroyRef, ElementRef, afterNextRender, computed, effect, inject, signal, viewChild } from '@angular/core';
import { Meta, Title } from '@angular/platform-browser';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AuthService } from '../core/services/auth.service';
import { SessionStore } from '../core/stores/session.store';
import { BrandLogoComponent } from '../shared/brand-logo/brand-logo.component';
import {
  BRAND_HEADLINE,
  LANDING_STORIES,
  LANDING_STORY_ORDER,
  LandingActor,
  LandingIcon,
  LandingSignState,
  LandingStory,
  LandingTone
} from './landing-stories';
import { LandingCharacterComponent } from './character/landing-character.component';
import { LandingIconComponent } from './icon/landing-icon.component';
import { LandingInsideComponent } from './inside/landing-inside.component';
import { LandingSceneComponent } from './scene/landing-scene.component';
import { LandingMoreComponent } from './more/landing-more.component';
import { LandingMotion } from './landing-motion.service';
import { PLAIN_PAGE } from './landing-plain';
import { LandingRevealDirective } from './landing-reveal.directive';
import { StoryStorage, pickLandingStory } from './landing-story-picker';

/** How long the hero sign shows CLOSED before it turns round. */
export const HERO_FLIP_DELAY_MS = 1100;

/** How long the demo rests on each step while it plays itself. Matches the progress bar in the stylesheet. */
export const DEMO_STEP_MS = 5500;

/** How long the door takes to open and the picture to move in. Matches `move-in` in the scene's stylesheet. */
export const STEP_IN_MS = 780;

/** Where the visitor is standing in the demo: out on the street, in the doorway, or in the app itself. */
export enum LandingPlace {
  Street = 'street',
  Doorway = 'doorway',
  Inside = 'inside'
}

const SIGN_WORDS: Record<LandingSignState, string> = {
  [LandingSignState.Closed]: 'CLOSED',
  [LandingSignState.Ready]: 'GETTING READY',
  [LandingSignState.Open]: 'OPEN',
  [LandingSignState.NeedsYou]: 'NEEDS YOU'
};

/** The hours sticker on a story's shop door. */
const OPENING_HOURS: NonNullable<LandingStory['watch']['hours']> = {
  title: 'We check in',
  rows: [
    { label: 'Monday to Friday', value: 'Every hour' },
    { label: 'Weekends', value: 'Every hour' },
    { label: 'Holidays', value: 'Also every hour' }
  ]
};

/**
 * The public pages. At the front (`plain` in the route's data) it says what DeployAt does, with no
 * story. The optional story pages are the same page told through a maker, a vibe coder or an agency;
 * which one is decided by `pickLandingStory`, before the first render, so a
 * visitor never sees one story swap for another.
 */
@Component({
  selector: 'app-landing',
  standalone: true,
  imports: [RouterLink, BrandLogoComponent, LandingRevealDirective, LandingCharacterComponent, LandingIconComponent, LandingSceneComponent, LandingInsideComponent, LandingMoreComponent],
  providers: [LandingMotion],
  templateUrl: './landing.component.html',
  // Layout, motion and shopfront details. One file outgrew the per-component style budget.
  styleUrls: ['./landing.component.scss', './landing-motion.scss', './landing-details.scss']
})
export class LandingComponent {
  private readonly auth = inject(AuthService);
  private readonly session = inject(SessionStore);
  private readonly document = inject(DOCUMENT);
  private readonly router = inject(Router);
  private readonly stepInButton = viewChild<ElementRef<HTMLButtonElement>>('stepInButton');
  private readonly demoSection = viewChild<ElementRef<HTMLElement>>('demo');
  private demoTimer: ReturnType<typeof setTimeout> | null = null;
  private demoVisible = false;
  private flipTimer: ReturnType<typeof setTimeout> | null = null;
  private stepInTimer: ReturnType<typeof setTimeout> | null = null;
  private comingBackOut = false;

  readonly story: LandingStory;
  /** The front page: the same shop, with what DeployAt does said plainly instead of told as a story. */
  readonly plain: boolean;
  /** True when a link chose the story; only then does the headline become the story's own. */
  readonly pinned: boolean;
  readonly headline;
  readonly otherStories: LandingStory[];
  readonly stageIndex = signal(0);
  readonly stage = computed(() => this.story.demo.stages[this.stageIndex()]);
  readonly isSignedIn = this.session.isAuthenticated;
  /** The hero sign starts CLOSED and turns to OPEN: the whole product in one motion. */
  readonly heroOpen = signal(false);
  private readonly bellRings = signal(0);
  /** The demo walks itself through the steps until the visitor takes over or pauses it. */
  readonly playing = signal(false);
  /** Set by the Pause button only: picking a step stops the autoplay, but that step still acts itself out. */
  readonly frozen = signal(false);
  /** Bumps on every scheduled step, so the progress bar restarts in step with the timer. */
  readonly playTick = signal(0);
  readonly motion = inject(LandingMotion);
  readonly place = signal(LandingPlace.Street);
  /** The door works whenever the sign says OPEN, so on every step after opening too. */
  readonly canStepIn = computed(() => this.stage().sign === LandingSignState.Open);
  // One-item lists with a changing key: the template re-creates the element, so its entrance plays again.
  readonly progressKey = computed(() => [{ key: this.playTick() }]);
  readonly bellKey = computed(() => [{ key: this.bellRings() }]);
  readonly signKey = computed(() => [{ key: this.stage().sign }]);

  readonly Actor = LandingActor;
  readonly Icon = LandingIcon;
  readonly Place = LandingPlace;
  readonly Tone = LandingTone;
  readonly Sign = LandingSignState;
  readonly signWords = SIGN_WORDS;
  readonly openingHours = OPENING_HOURS;

  constructor() {
    const route = inject(ActivatedRoute).snapshot;
    const view = this.document.defaultView;

    this.plain = !!route.data['plain'];
    const picked = this.plain ? null : pickLandingStory({
      requested: route.paramMap.get('story') ?? route.queryParamMap.get('story'),
      session: storageOrNull(() => view?.sessionStorage),
      local: storageOrNull(() => view?.localStorage),
      order: LANDING_STORY_ORDER,
      random: Math.random
    });

    this.story = picked ? LANDING_STORIES[picked.id] : PLAIN_PAGE;
    this.pinned = picked?.pinned ?? true;
    this.headline = this.pinned ? this.story.hero.headline : BRAND_HEADLINE;
    this.otherStories = LANDING_STORY_ORDER.filter(id => id !== picked?.id).map(id => LANDING_STORIES[id]);

    // The title and description stay general: a search engine sees whichever story it happens to
    // load, and a snippet naming one persona would mislead everyone else.
    const title = inject(Title);
    const previousTitle = title.getTitle();
    title.setTitle(this.plain ? 'DeployAt: put your GitHub project online' : 'DeployAt — You built it. Let’s open it.');
    inject(DestroyRef).onDestroy(() => title.setTitle(previousTitle));
    inject(Meta).updateTag({
      name: 'description',
      content: 'Connect your GitHub project and DeployAt puts it online, sets up what it needs, and checks on it every hour.'
    });

    const destroyRef = inject(DestroyRef);
    if (this.motion.on()) {
      this.beginMoving();
    } else {
      this.heroOpen.set(true);
    }
    destroyRef.onDestroy(() => this.clearFlipTimer());
    destroyRef.onDestroy(() => this.clearDemoTimer());
    destroyRef.onDestroy(() => this.clearStepInTimer());

    afterNextRender(() => this.watchDemo(destroyRef));

    // Back on the street, focus returns to the button that led inside, once it is there again.
    effect(() => {
      const button = this.stepInButton()?.nativeElement;
      if (button && this.comingBackOut) {
        this.comingBackOut = false;
        button.focus({ preventScroll: true });
      }
    });
  }

  /** The Start button, for a visitor whose computer asks for less motion. */
  toggleMotion(): void {
    if (!this.motion.on()) {
      this.motion.start();
      this.beginMoving();
      return;
    }
    this.motion.stop();
    // Still means still: the sign simply open, the demo waiting for a click, nobody left in the doorway.
    this.clearFlipTimer();
    this.heroOpen.set(true);
    this.stopPlaying();
    this.frozen.set(false);
    if (this.place() === LandingPlace.Doorway) {
      this.clearStepInTimer();
      this.place.set(LandingPlace.Inside);
    }
  }

  private beginMoving(): void {
    this.heroOpen.set(false);
    this.clearFlipTimer();
    this.flipTimer = setTimeout(() => this.turnSign(), HERO_FLIP_DELAY_MS);
    // Someone already inside the shop stays there; the steps must not walk on behind them.
    if (this.place() === LandingPlace.Street) {
      this.playing.set(true);
      this.scheduleStep();
    }
  }

  /** Turns the hero sign over and rings the bell. A visitor who gets there first cancels the page's own turn. */
  turnSign(): void {
    this.clearFlipTimer();
    this.heroOpen.update(open => !open);
    this.bellRings.update(n => n + 1);
  }

  private clearFlipTimer(): void {
    if (this.flipTimer !== null) {
      clearTimeout(this.flipTimer);
      this.flipTimer = null;
    }
  }

  /** A visitor picking a step takes over from the autoplay: it never moves under their hand again. */
  selectStage(index: number): void {
    this.returnToStreet();
    this.stopPlaying();
    this.frozen.set(false);
    const last = this.story.demo.stages.length - 1;
    this.stageIndex.set(Math.max(0, Math.min(last, index)));
  }

  togglePlaying(): void {
    this.returnToStreet();
    if (this.playing()) {
      this.stopPlaying();
      this.frozen.set(true);
      return;
    }
    this.frozen.set(false);
    if (this.stageIndex() === this.story.demo.stages.length - 1) {
      this.stageIndex.set(0);
    }
    this.playing.set(true);
    this.scheduleStep();
  }

  /** Through the shop door and into the story's own app. */
  stepInside(): void {
    if (!this.canStepIn() || this.place() !== LandingPlace.Street) {
      return;
    }
    this.stopPlaying();
    this.frozen.set(false);
    if (!this.motion.on()) {
      this.place.set(LandingPlace.Inside);
      return;
    }
    this.place.set(LandingPlace.Doorway);
    this.stepInTimer = setTimeout(() => this.place.set(LandingPlace.Inside), STEP_IN_MS);
  }

  /** Back out by the door, to where the visitor came in. */
  stepOutside(): void {
    this.comingBackOut = true;
    this.returnToStreet();
  }

  private returnToStreet(): void {
    this.clearStepInTimer();
    this.place.set(LandingPlace.Street);
  }

  private clearStepInTimer(): void {
    if (this.stepInTimer !== null) {
      clearTimeout(this.stepInTimer);
      this.stepInTimer = null;
    }
  }

  /** Called as the demo scrolls in and out of view; it only plays while someone can see it. */
  setDemoVisible(visible: boolean): void {
    this.demoVisible = visible;
    if (visible && this.playing()) {
      this.scheduleStep();
    } else if (!visible) {
      this.clearDemoTimer();
    }
  }

  private scheduleStep(): void {
    this.clearDemoTimer();
    if (!this.demoVisible || !this.playing()) {
      return;
    }
    this.playTick.update(n => n + 1);
    this.demoTimer = setTimeout(() => {
      const count = this.story.demo.stages.length;
      this.stageIndex.update(i => (i + 1) % count);
      this.scheduleStep();
    }, DEMO_STEP_MS);
  }

  private stopPlaying(): void {
    this.playing.set(false);
    this.clearDemoTimer();
  }

  private clearDemoTimer(): void {
    if (this.demoTimer !== null) {
      clearTimeout(this.demoTimer);
      this.demoTimer = null;
    }
  }

  private watchDemo(destroyRef: DestroyRef): void {
    const element = this.demoSection()?.nativeElement;
    const view = this.document.defaultView;
    if (!element || !view || typeof view.IntersectionObserver !== 'function') {
      this.setDemoVisible(true);
      return;
    }
    const observer = new view.IntersectionObserver(
      entries => this.setDemoVisible(entries.some(entry => entry.isIntersecting)),
      { threshold: 0.35 }
    );
    observer.observe(element);
    destroyRef.onDestroy(() => observer.disconnect());
  }

  actorLabel(actor: LandingActor): string {
    switch (actor) {
      case LandingActor.Us:
        return 'DeployAt does this';
      case LandingActor.Client:
        return this.story.demo.clientLabel ?? 'Your client does this';
      default:
        return this.story.demo.themLabel;
    }
  }

  /** In-page links, without leaving a #how in the address that a refresh would jump back to. */
  goTo(event: Event, id: string): void {
    const target = this.document.getElementById(id);
    if (target) {
      event.preventDefault();
      target.scrollIntoView();
    }
  }

  start(): void {
    if (this.isSignedIn()) {
      void this.router.navigate(['/dashboard']);
      return;
    }
    this.auth.loginWithGitHub();
  }
}

/** Reading `window.sessionStorage` itself throws when storage is blocked, before any getItem call. */
function storageOrNull(get: () => Storage | undefined): StoryStorage | null {
  try {
    return get() ?? null;
  } catch {
    return null;
  }
}
