import { AfterViewInit, Component, ElementRef, input, output, viewChild } from '@angular/core';
import { LandingIconComponent } from '../../icon/landing-icon.component';
import { LandingIcon } from '../../landing-stories';

/** The colour of the awning over the room, so each example app looks like its own place. */
export enum RoomAwning {
  Petal = 'petal',
  Butter = 'butter',
  Green = 'green'
}

/** One thing DeployAt looks after for the app, shown "behind the counter". */
export interface RoomPart {
  icon: LandingIcon;
  name: string;
  /** What it is doing right now, in a few words. */
  doing: string;
  /** Lit while the visitor's last action is using it. */
  active: boolean;
}

/**
 * The room a visitor steps into: the app's address, the way back out, and the parts DeployAt keeps
 * running behind the counter. The example app itself is projected into the middle.
 */
@Component({
  selector: 'app-landing-room',
  standalone: true,
  imports: [LandingIconComponent],
  templateUrl: './landing-room.component.html',
  styleUrl: './landing-room.component.scss'
})
export class LandingRoomComponent implements AfterViewInit {
  readonly address = input.required<string>();
  readonly awning = input.required<RoomAwning>();
  readonly parts = input.required<RoomPart[]>();
  readonly leave = output<void>();

  private readonly wayOut = viewChild.required<ElementRef<HTMLButtonElement>>('wayOut');

  /** The button that opened the door is gone, so focus would fall back to the top of the page. */
  ngAfterViewInit(): void {
    const button = this.wayOut().nativeElement;
    button.focus({ preventScroll: true });
    if (button.getBoundingClientRect().top < 0) {
      button.scrollIntoView({ block: 'start' });
    }
  }
}
