import { Component, OnInit, signal } from '@angular/core';
import { NotificationPreferencesResponse } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { SectionComponent } from '../../shared/ui/section/section.component';
import { ToastService } from '../../shared/ui/toast/toast.service';

@Component({
  selector: 'app-notifications',
  standalone: true,
  imports: [SectionComponent, ButtonComponent],
  templateUrl: './notifications.component.html'
})
export class NotificationsComponent implements OnInit {
  readonly prefs = signal<NotificationPreferencesResponse | null>(null);
  readonly loading = signal(true);
  readonly saving = signal(false);
  /** The saved choices could not be read, so no switch is shown: a made-up position would be a wrong answer. */
  readonly loadFailed = signal(false);

  constructor(
    private readonly api: ApiService,
    private readonly toast: ToastService
  ) {}

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.loadFailed.set(false);
    this.api.getNotificationPreferences().subscribe({
      next: (prefs) => {
        this.prefs.set(prefs);
        this.loading.set(false);
      },
      error: () => {
        this.loading.set(false);
        this.loadFailed.set(true);
      }
    });
  }

  setPref(key: 'emailOnComplete' | 'emailOnFailure', value: boolean): void {
    const current = this.prefs();
    if (this.saving() || !current) {
      return;
    }

    const next = {
      emailOnSuccess: key === 'emailOnComplete' ? value : current.emailOnSuccess,
      emailOnFailure: key === 'emailOnFailure' ? value : current.emailOnFailure
    };

    this.saving.set(true);
    this.api.updateNotificationPreferences(next).subscribe({
      next: (prefs) => {
        this.prefs.set(prefs);
        this.saving.set(false);
      },
      error: (err) => {
        this.saving.set(false);
        this.toast.error(err?.error?.error?.message ?? 'Could not save notification preferences.');
      }
    });
  }
}
