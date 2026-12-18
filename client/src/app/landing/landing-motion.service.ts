import { DOCUMENT } from '@angular/common';
import { Injectable, inject, signal } from '@angular/core';

/** Remembers that this visitor asked for the animation, so they are not asked again next time. */
export const LANDING_MOTION_KEY = 'deployat.landing.motion';

const STARTED = 'on';

/**
 * Whether the landing page may move.
 *
 * A visitor whose computer asks for less motion gets a still page, and a Start button that turns the
 * animation on for this page alone. The button is there because that computer setting is often not a
 * decision about motion at all: Windows turns it off for speed and on remote desktops, and the first
 * person to report "the animation is broken" had it off without knowing. The still page gave no hint
 * that there was anything to see.
 *
 * One answer for the script and the stylesheets: the page writes `on` to `data-motion` on its root,
 * and the stylesheets read that rather than the media query, which the button could not override.
 */
@Injectable()
export class LandingMotion {
  private readonly view = inject(DOCUMENT).defaultView;

  /** The visitor's computer asks for less motion. Only they are offered the button. */
  readonly asksForStill = this.view?.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false;

  private readonly moving = signal(!this.asksForStill || this.remembered());
  readonly on = this.moving.asReadonly();

  start(): void {
    this.moving.set(true);
    this.store(storage => storage.setItem(LANDING_MOTION_KEY, STARTED));
  }

  stop(): void {
    this.moving.set(false);
    this.store(storage => storage.removeItem(LANDING_MOTION_KEY));
  }

  private remembered(): boolean {
    try {
      return this.view?.localStorage.getItem(LANDING_MOTION_KEY) === STARTED;
    } catch {
      return false;
    }
  }

  private store(write: (storage: Storage) => void): void {
    try {
      if (this.view) {
        write(this.view.localStorage);
      }
    } catch {
      // Storage refused (blocked cookies, private mode). The button still works for this visit.
    }
  }
}
