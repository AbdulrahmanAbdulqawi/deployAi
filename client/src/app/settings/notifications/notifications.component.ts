import { Component, OnInit, signal } from '@angular/core';
import { NotificationPreferencesResponse } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { SectionComponent } from '../../shared/ui/section/section.component';

/** The emails a person can turn on and off. */
export enum EmailChoice {
  Live = 'emailOnComplete',
  Problem = 'emailOnFailure'
}

@Component({
  selector: 'app-notifications',
  standalone: true,
  imports: [SectionComponent, ButtonComponent],
  templateUrl: './notifications.component.html'
})
export class NotificationsComponent implements OnInit {
  readonly Choice = EmailChoice;
  readonly prefs = signal<NotificationPreferencesResponse | null>(null);
  readonly saving = signal(false);
  readonly saved = signal(false);
  /** Why the last change was not kept. Said beside the switches, where the change was made. */
  readonly problem = signal<string | null>(null);
  /** The saved choices could not be read, so no switch is shown: a made-up position would be a wrong answer. */
  readonly loadFailed = signal(false);

  constructor(private readonly api: ApiService) {}

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.loadFailed.set(false);
    this.api.getNotificationPreferences().subscribe({
      next: (prefs) => this.prefs.set(prefs),
      error: () => this.loadFailed.set(true)
    });
  }

  /** Holds a switch still while the last change is saved. Disabling it would throw the keyboard off the page. */
  hold(event: Event): void {
    if (this.saving()) {
      event.preventDefault();
    }
  }

  setPref(choice: EmailChoice, box: HTMLInputElement): void {
    const current = this.prefs()!;
    this.saving.set(true);
    this.saved.set(false);
    this.problem.set(null);
    this.api.updateNotificationPreferences({
      emailOnSuccess: choice === EmailChoice.Live ? box.checked : current.emailOnComplete,
      emailOnFailure: choice === EmailChoice.Problem ? box.checked : current.emailOnFailure
    }).subscribe({
      next: (prefs) => {
        this.prefs.set(prefs);
        this.saving.set(false);
        this.saved.set(true);
      },
      error: () => {
        // The browser has already moved the switch, and nothing else would move it back.
        box.checked = current[choice];
        this.saving.set(false);
        this.problem.set('That change was not saved, so the switch is back where it was. Try again in a moment.');
      }
    });
  }
}
