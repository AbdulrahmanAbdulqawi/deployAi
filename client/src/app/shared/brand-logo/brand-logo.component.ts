import { Component, input } from '@angular/core';

/**
 * The product's logo, Deploy@. Every place that draws the logo uses this, so it cannot drift from
 * page to page. Screen readers hear the name as it is said, "DeployAt", and running text still
 * spells it that way: the @ belongs to the logo.
 *
 * `wordmark` is the name; `mark` is the square @ badge, always decorative because it sits beside
 * the name or inside a link that already has one. public/favicon.svg repeats the badge's drawing.
 */
@Component({
  selector: 'app-brand-logo',
  standalone: true,
  templateUrl: './brand-logo.component.html',
  styleUrl: './brand-logo.component.scss'
})
export class BrandLogoComponent {
  readonly variant = input<'wordmark' | 'mark'>('wordmark');
}
