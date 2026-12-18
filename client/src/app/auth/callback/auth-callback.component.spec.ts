import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';
import { AuthCallbackComponent } from './auth-callback.component';

/**
 * The sign-in callback screen. app.deployat.com's first sign-in (2026-12-17) failed and the user saw a
 * bare 500; now the API sends GitHub's reason back, and this screen has to say it and leave it on screen
 * long enough to read — it used to bounce to the login page after two seconds whatever the reason.
 */
describe('AuthCallbackComponent', () => {
  function render(query: Record<string, string>) {
    const handleCallback = jasmine.createSpy('handleCallback');
    TestBed.configureTestingModule({
      imports: [AuthCallbackComponent],
      providers: [
        provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query) } } },
        { provide: AuthService, useValue: { handleCallback } }
      ]
    });
    const navigate = spyOn(TestBed.inject(Router), 'navigate').and.resolveTo(true);
    const fixture = TestBed.createComponent(AuthCallbackComponent);
    fixture.detectChanges();
    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    return { fixture, text, navigate, handleCallback };
  }

  it('says a rejected DeployAt credential is a problem on DeployAt\'s side, not the user\'s', () => {
    const { text } = render({ error: 'github_incorrect_client_credentials' });
    expect(text).toContain('on our side');
  });

  it('says a spent or expired code is fixed by signing in again', () => {
    const { text } = render({ error: 'github_bad_verification_code' });
    expect(text).toContain('already used or expired');
  });

  it('says an expired or reused sign-in state is fixed by starting again', () => {
    const { text } = render({ error: 'invalid_state' });
    expect(text).toContain('took too long');
  });

  it('does not treat a pressed Cancel as something going wrong', () => {
    const { text } = render({ error: 'github_access_denied' });
    expect(text).toContain('You pressed Cancel on GitHub');
    expect(text).not.toContain('did not go through');
  });

  it('keeps the reason on screen with a way back instead of bouncing to the login page', () => {
    jasmine.clock().install();
    try {
      const { fixture, navigate } = render({ error: 'github_incorrect_client_credentials' });
      jasmine.clock().tick(10_000);
      expect(navigate).not.toHaveBeenCalled();
      const link = (fixture.nativeElement as HTMLElement).querySelector('a[href="/login"]');
      expect(link?.textContent).toContain('Try again');
    } finally {
      jasmine.clock().uninstall();
    }
  });

  it('still hands tokens to the auth service when sign-in worked', () => {
    const { handleCallback } = render({ accessToken: 'a', refreshToken: 'r' });
    expect(handleCallback).toHaveBeenCalledWith('a', 'r');
  });
});
