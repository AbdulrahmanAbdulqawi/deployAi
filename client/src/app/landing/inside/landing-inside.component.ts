import { Component, input, output } from '@angular/core';
import { LandingStory, LandingStoryId } from '../landing-stories';
import { InsideBookingsComponent } from './bookings/inside-bookings.component';
import { InsideFlowersComponent } from './flowers/inside-flowers.component';
import { InsideRotaComponent } from './rota/inside-rota.component';

/**
 * What is behind the shop door: the story's own app, small but working. They are examples and say
 * so; everything a visitor does in one stays in the browser and is gone when they leave.
 */
@Component({
  selector: 'app-landing-inside',
  standalone: true,
  imports: [InsideFlowersComponent, InsideRotaComponent, InsideBookingsComponent],
  templateUrl: './landing-inside.component.html',
  styleUrl: './landing-inside.component.scss'
})
export class LandingInsideComponent {
  readonly story = input.required<LandingStory>();
  readonly leave = output<void>();

  readonly Story = LandingStoryId;
}
