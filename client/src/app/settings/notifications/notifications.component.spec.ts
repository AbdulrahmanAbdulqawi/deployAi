import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { NotificationsComponent } from './notifications.component';

describe('NotificationsComponent', () => {
  let api: jasmine.SpyObj<ApiService>;

  beforeEach(() => {
    api = jasmine.createSpyObj<ApiService>('ApiService', ['getNotificationPreferences', 'updateNotificationPreferences']);
    TestBed.configureTestingModule({
      imports: [NotificationsComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['error']) }
      ]
    });
  });

  // Both switches showed as on when the saved choices could not be read.
  it('shows no switch at all until it knows how they are set', () => {
    api.getNotificationPreferences.and.returnValue(throwError(() => ({ status: 500 })));
    const fixture = TestBed.createComponent(NotificationsComponent);
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;

    expect(page.querySelectorAll('input').length).toBe(0);
    expect(page.textContent).toContain('We could not load your choices');

    const saved = { emailOnSuccess: false, emailOnFailure: true, emailOnComplete: false };
    api.getNotificationPreferences.and.returnValue(of(saved));
    fixture.componentInstance.load();
    fixture.detectChanges();
    expect(Array.from(page.querySelectorAll('input')).map(i => i.checked)).toEqual([false, true]);
  });
});
