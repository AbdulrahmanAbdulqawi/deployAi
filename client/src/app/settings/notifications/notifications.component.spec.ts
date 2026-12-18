import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import { NotificationPreferencesResponse } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { NotificationsComponent } from './notifications.component';

describe('NotificationsComponent', () => {
  const saved: NotificationPreferencesResponse = {
    emailOnSuccess: false, emailOnFailure: true, emailOnComplete: false, emailAddress: 'anna@example.com', canSendEmail: true
  };
  let api: jasmine.SpyObj<ApiService>;
  let fixture: ComponentFixture<NotificationsComponent>;
  const page = () => fixture.nativeElement as HTMLElement;
  const text = () => page().textContent!.replace(/\s+/g, ' ');
  const switches = () => Array.from(page().querySelectorAll('input'));

  beforeEach(() => {
    api = jasmine.createSpyObj<ApiService>('ApiService', ['getNotificationPreferences', 'updateNotificationPreferences']);
    TestBed.configureTestingModule({ imports: [NotificationsComponent], providers: [{ provide: ApiService, useValue: api }] });
  });

  function render(prefs: Partial<NotificationPreferencesResponse> = {}): void {
    api.getNotificationPreferences.and.returnValue(of({ ...saved, ...prefs }));
    fixture = TestBed.createComponent(NotificationsComponent);
    fixture.detectChanges();
  }

  // Both switches showed as on when the saved choices could not be read.
  it('shows no switch at all until it knows how they are set', () => {
    api.getNotificationPreferences.and.returnValue(throwError(() => ({ status: 500 })));
    fixture = TestBed.createComponent(NotificationsComponent);
    fixture.detectChanges();

    expect(switches().length).toBe(0);
    expect(text()).toContain('We could not load your choices');

    api.getNotificationPreferences.and.returnValue(of(saved));
    fixture.componentInstance.load();
    fixture.detectChanges();
    expect(switches().map(i => i.checked)).toEqual([false, true]);
  });

  it('names the address emails go to', () => {
    render();
    expect(text()).toContain('They go to anna@example.com');
  });

  // It said emails went to "the address on your GitHub account" to people GitHub gave us none for.
  it('says that nothing is sent without an address, and how to give one', () => {
    render({ emailAddress: null });
    expect(text()).toContain('so you get no emails');
    expect(page().querySelector('a')!.getAttribute('href')).toBe('https://github.com/settings/profile');
    expect(text()).not.toContain('They go to');
  });

  it('says that nothing is sent where email is not set up, and sends nobody to GitHub for it', () => {
    render({ canSendEmail: false, emailAddress: null });
    expect(text()).toContain('No emails go out at the moment');
    expect(page().querySelector('a')).toBeNull();
  });

  // The browser moves a switch by itself, so a change that was refused stayed on screen as if it was kept.
  it('puts the switch back when the change was not saved', () => {
    render();
    api.updateNotificationPreferences.and.returnValue(throwError(() => ({ status: 500 })));
    switches()[0].click();
    fixture.detectChanges();

    expect(switches()[0].checked).toBeFalse();
    expect(page().querySelector('[role="alert"]')!.textContent).toContain('That change was not saved');
  });

  it('holds still, without losing the keyboard, while a change is being saved', () => {
    render();
    const answer = new Subject<NotificationPreferencesResponse>();
    api.updateNotificationPreferences.and.returnValue(answer);
    switches()[0].click();
    fixture.detectChanges();
    switches()[1].click();

    expect(switches().map(i => i.checked)).toEqual([true, true]);
    expect(switches().some(i => i.disabled)).toBeFalse();
    expect(api.updateNotificationPreferences).toHaveBeenCalledOnceWith({ emailOnSuccess: true, emailOnFailure: true });

    answer.next({ ...saved, emailOnSuccess: true, emailOnComplete: true });
    fixture.detectChanges();
    expect(text()).toContain('Saved.');
  });
});
