import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { LandingCharacterComponent } from '../character/landing-character.component';
import { LANDING_STORIES, LANDING_STORY_ORDER } from '../landing-stories';

/** The end of the plain front page: what people ask before signing in, and the stories for whoever wants one. */
@Component({
  selector: 'app-landing-more',
  standalone: true,
  imports: [RouterLink, LandingCharacterComponent],
  templateUrl: './landing-more.component.html',
  styleUrl: './landing-more.component.scss'
})
export class LandingMoreComponent {
  readonly stories = LANDING_STORY_ORDER.map(id => LANDING_STORIES[id]);
}
