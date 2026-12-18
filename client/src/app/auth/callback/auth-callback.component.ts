import { Component, OnInit } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';
import { AuthFrameComponent } from '../frame/auth-frame.component';

/**
 * What each refusal means to the person signing in. The API sends GitHub's own reason as
 * `github_<code>`; app.deployat.com's first sign-in (2026-12-17) answered a bare 500 instead, and
 * "Sign in did not go through" would have hidden the difference just as well. A rejected credential
 * is DeployAt's to fix, a spent code is the user's to retry — the screen says which.
 */
const SIGN_IN_REFUSALS: Record<string, string> = {
  github_incorrect_client_credentials:
    'Sign in is not working on our side right now: GitHub did not accept DeployAt\'s own credentials. It is not something you can fix — try again later.',
  github_redirect_uri_mismatch:
    'Sign in is not working on our side right now: GitHub does not recognise DeployAt\'s address. Try again later.',
  github_access_denied:
    'You pressed Cancel on GitHub, so nothing was connected. You can sign in whenever you like.',
  github_bad_verification_code:
    'That sign-in link was already used or expired. Sign in again.',
  invalid_state:
    'Sign in took too long, or the page was opened twice. Sign in again.'
};

const GENERIC_REFUSAL = 'Sign in did not go through. Try again.';

@Component({
  selector: 'app-auth-callback',
  standalone: true,
  imports: [RouterLink, AuthFrameComponent],
  templateUrl: './auth-callback.component.html',
  styleUrl: './auth-callback.component.scss'
})
export class AuthCallbackComponent implements OnInit {
  message = 'GitHub said yes. Taking you to your apps.';
  failed = false;

  constructor(
    private readonly route: ActivatedRoute,
    private readonly auth: AuthService
  ) {}

  ngOnInit(): void {
    const error = this.route.snapshot.queryParamMap.get('error');
    if (error) {
      this.fail(SIGN_IN_REFUSALS[error] ?? GENERIC_REFUSAL);
      return;
    }

    const accessToken = this.route.snapshot.queryParamMap.get('accessToken');
    const refreshToken = this.route.snapshot.queryParamMap.get('refreshToken');
    if (accessToken && refreshToken) {
      this.auth.handleCallback(accessToken, refreshToken);
      return;
    }

    this.fail(GENERIC_REFUSAL);
  }

  /** Stays on screen with a link back: a two-second bounce to the login page was too fast to read. */
  private fail(message: string): void {
    this.message = message;
    this.failed = true;
  }
}
