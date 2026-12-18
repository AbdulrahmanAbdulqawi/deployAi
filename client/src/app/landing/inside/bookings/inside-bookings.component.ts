import { Component, computed, input, output, signal } from '@angular/core';
import { LandingIcon } from '../../landing-stories';
import { LandingRoomComponent, RoomAwning, RoomPart } from '../room/landing-room.component';

const REASONS = ['Check-up', 'Cleaning', 'Something hurts'];
const DAYS = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'];
const TIMES = ['08:30', '09:15', '10:00', '10:45', '11:30', '13:00', '13:45', '14:30'];
/** Times already gone, by day. Every day keeps some free, so any day can be picked. */
const TAKEN = [[0, 1, 4], [0, 3, 6], [2, 5], [1, 2, 7], [0, 4, 5, 6]];

/** The dental practice's example app: pick a time that is free and book it. Nothing leaves the page. */
@Component({
  selector: 'app-inside-bookings',
  standalone: true,
  imports: [LandingRoomComponent],
  templateUrl: './inside-bookings.component.html',
  styleUrl: './inside-bookings.component.scss'
})
export class InsideBookingsComponent {
  readonly address = input.required<string>();
  readonly leave = output<void>();

  readonly Awning = RoomAwning;
  readonly reasons = REASONS;
  readonly days = DAYS;
  readonly times = TIMES;

  readonly reason = signal(0);
  readonly day = signal(1);
  readonly time = signal(2);
  readonly booked = signal(false);

  readonly when = computed(() => `${DAYS[this.day()]}, ${TIMES[this.time()]}`);
  readonly parts = computed<RoomPart[]>(() => {
    const active = this.booked();
    return [
      { icon: LandingIcon.Database, name: 'Database', doing: active ? 'Keeps that time for you' : 'Knows which times are free', active },
      { icon: LandingIcon.Mail, name: 'Email setting', doing: active ? 'Sends the confirmation' : 'Ready to confirm', active },
      { icon: LandingIcon.Padlock, name: 'Padlock', doing: 'On, checked every hour', active: false }
    ];
  });

  isTaken(time: number): boolean {
    return TAKEN[this.day()].includes(time);
  }

  pickReason(index: number): void {
    this.reason.set(index);
    this.booked.set(false);
  }

  /** Keeps the chosen time when that day has it, and otherwise moves to the day's first free one. */
  pickDay(index: number): void {
    this.day.set(index);
    if (this.isTaken(this.time())) {
      this.time.set(TIMES.findIndex((_, time) => !this.isTaken(time)));
    }
    this.booked.set(false);
  }

  pickTime(index: number): void {
    this.time.set(index);
    this.booked.set(false);
  }
}
