import { Injectable, NgZone, inject, signal } from '@angular/core';
import { NavigationStart, Router } from '@angular/router';

export enum ToastKind {
  Success = 'success',
  Error = 'error',
  Info = 'info'
}

export interface ToastMessage {
  id: number;
  text: string;
  type: ToastKind;
}

/** Long enough to look up from what you were doing and read two sentences. */
const READING_TIME_MS = 6000;

const pageOf = (url: string) => url.split(/[?#]/)[0];

/**
 * Short messages at the bottom of the screen. Good news leaves by itself. An error stays until it is closed
 * or its page is left: it used to go after three and a half seconds, and it was the only place that said
 * why something had not worked.
 */
@Injectable({ providedIn: 'root' })
export class ToastService {
  readonly messages = signal<ToastMessage[]>([]);

  private nextId = 0;
  private readonly timers = new Map<number, number>();
  private readonly zone = inject(NgZone);

  constructor() {
    const router = inject(Router);
    router.events.subscribe(event => {
      if (event instanceof NavigationStart && pageOf(event.url) !== pageOf(router.url)) {
        this.messages().filter(message => message.type === ToastKind.Error).forEach(message => this.dismiss(message.id));
      }
    });
  }

  show(text: string, type: ToastKind = ToastKind.Info): void {
    // Trying again and failing the same way is still one problem, not a pile of them.
    this.messages().filter(message => message.text === text).forEach(message => this.dismiss(message.id));
    const id = ++this.nextId;
    this.messages.update(list => [...list, { id, text, type }]);
    this.leaveLater(id, type);
  }

  success(text: string): void {
    this.show(text, ToastKind.Success);
  }

  error(text: string): void {
    this.show(text, ToastKind.Error);
  }

  dismiss(id: number): void {
    window.clearTimeout(this.timers.get(id));
    this.timers.delete(id);
    this.messages.update(list => list.filter(item => item.id !== id));
  }

  /** Someone is reading, with the mouse or the keyboard on a message: nothing leaves until they are done. */
  hold(): void {
    this.timers.forEach(timer => window.clearTimeout(timer));
    this.timers.clear();
  }

  release(): void {
    this.hold();
    this.messages().forEach(message => this.leaveLater(message.id, message.type));
  }

  private leaveLater(id: number, type: ToastKind): void {
    if (type !== ToastKind.Error) {
      // Outside the zone: a message waiting to leave is not the app being busy.
      this.zone.runOutsideAngular(() =>
        this.timers.set(id, window.setTimeout(() => this.zone.run(() => this.dismiss(id)), READING_TIME_MS)));
    }
  }
}
