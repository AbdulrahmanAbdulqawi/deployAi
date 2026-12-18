import { Component, computed, input, output } from '@angular/core';
import { LandingScene, LandingSignState, LandingStory, LandingStoryId } from '../landing-stories';

const DOOR_WORDS: Record<LandingSignState, string> = {
  [LandingSignState.Closed]: 'CLOSED',
  [LandingSignState.Ready]: 'SOON',
  [LandingSignState.Open]: 'OPEN',
  [LandingSignState.NeedsYou]: 'OPEN'
};

/**
 * The moving picture beside the "how it works" steps: one little shop that stays put while the
 * steps change around it, so its shutter really rolls up when the app opens. What happens on the
 * left is drawn afresh for each step, which is what plays its entrance.
 *
 * Every shape rests in its finished position and animations only say where it came from, so
 * reduced motion shows a complete picture rather than an empty one. The drawing is decorative: the
 * step's own words say the same thing. The one thing in it that does something is the door, and that
 * is a real button laid over it.
 */
@Component({
  selector: 'app-landing-scene',
  standalone: true,
  templateUrl: './landing-scene.component.html',
  styleUrls: ['./landing-scene.component.scss', './landing-scene-motion.scss'],
  host: { '[class.is-paused]': 'paused()', '[class.is-entering]': 'entering()' }
})
export class LandingSceneComponent {
  readonly story = input.required<LandingStory>();
  readonly scene = input.required<LandingScene>();
  readonly sign = input.required<LandingSignState>();
  /** Freezes the picture along with the demo when the visitor presses Pause. */
  readonly paused = input(false);
  /** The visitor is on their way in: the door swings open and the picture moves in on it. */
  readonly entering = input(false);
  /** Asked to come in by the door, which works whenever the shop is open. */
  readonly stepIn = output<void>();

  readonly open = computed(() => this.sign() === LandingSignState.Open || this.sign() === LandingSignState.NeedsYou);
  readonly ready = computed(() => this.sign() === LandingSignState.Ready);
  /** The name board has room for the name alone: "Kessler Dental", not "Kessler Dental · bookings". */
  readonly shopName = computed(() => this.story().demo.appName.split(' · ')[0]);
  // One-item lists with a changing key: the template re-creates the drawing, so its entrance plays again.
  readonly sceneKey = computed(() => [{ key: this.scene() }]);
  readonly doorKey = computed(() => [{ key: DOOR_WORDS[this.sign()] }]);

  readonly Scene = LandingScene;
  readonly Story = LandingStoryId;
  readonly stripes = [0, 1, 2, 3, 4, 5, 6];
  readonly slats = [154, 168, 182, 196, 210, 224, 238, 252, 266, 280];
  readonly rows = [0, 1, 2, 3];
  readonly confetti = [196, 222, 250, 276, 304, 332, 358, 386];
}
