import { Component, computed, input } from '@angular/core';
import { LandingStoryId } from '../landing-stories';

const DESCRIPTIONS: Partial<Record<LandingStoryId, string>> = {
  [LandingStoryId.Maker]: 'Anna, in a straw hat, holding a bunch of flowers',
  [LandingStoryId.VibeCoder]: 'Jade, in a hoodie with headphones round her neck, holding a laptop',
  [LandingStoryId.Agency]: 'Lina with a mug of coffee, and Marco with his phone'
};

/**
 * The people in the landing page's stories, drawn as inline SVG so they can use the page's own
 * colour tokens and blink, bob and sway. They are invented characters: never model one on a real
 * person, and keep a new story's character in the same flat, ink-outlined style.
 */
@Component({
  selector: 'app-landing-character',
  standalone: true,
  templateUrl: './landing-character.component.html',
  styleUrl: './landing-character.component.scss'
})
export class LandingCharacterComponent {
  readonly story = input.required<LandingStoryId>();
  /** Set when the drawing repeats one already described on the page, so screen readers hear it once. */
  readonly decorative = input(false);

  readonly description = computed(() => DESCRIPTIONS[this.story()] ?? '');
  readonly Story = LandingStoryId;
}
