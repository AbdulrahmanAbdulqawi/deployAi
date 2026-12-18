import { Component, input } from '@angular/core';
import { LandingIcon } from '../landing-stories';

/**
 * The landing page's drawn icons: ink outlines and flat token colours, matching the characters.
 * Always decorative: the card beside one says the same thing in words.
 */
@Component({
  selector: 'app-landing-icon',
  standalone: true,
  templateUrl: './landing-icon.component.html',
  styleUrl: './landing-icon.component.scss'
})
export class LandingIconComponent {
  readonly name = input.required<LandingIcon>();
  readonly Icon = LandingIcon;
}
