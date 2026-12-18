import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Router } from '@angular/router';
import { catchError, finalize, Observable, of, shareReplay, tap } from 'rxjs';
import { SessionStore } from '../stores/session.store';

const ACCESS_TOKEN_KEY = 'deployai_access_token';
const REFRESH_TOKEN_KEY = 'deployai_refresh_token';
const RETURN_TO_KEY = 'deployai_return_to';

type RefreshResponse = { accessToken: string; refreshToken: string; expiresIn: number };

@Injectable({ providedIn: 'root' })
export class AuthService {
  private refreshRequest$: Observable<RefreshResponse> | null = null;

  constructor(
    private readonly http: HttpClient,
    private readonly router: Router,
    private readonly session: SessionStore
  ) {}

  get isAuthenticated() {
    return this.session.isAuthenticated;
  }

  get accessToken(): string | null {
    return localStorage.getItem(ACCESS_TOKEN_KEY);
  }

  get refreshToken(): string | null {
    return localStorage.getItem(REFRESH_TOKEN_KEY);
  }

  loginWithGitHub(): void {
    window.location.href = '/api/auth/github/login';
  }

  handleCallback(accessToken: string, refreshToken: string): void {
    localStorage.setItem(ACCESS_TOKEN_KEY, accessToken);
    localStorage.setItem(REFRESH_TOKEN_KEY, refreshToken);
    this.session.setAuthenticated(true);
    const returnTo = sessionStorage.getItem(RETURN_TO_KEY);
    sessionStorage.removeItem(RETURN_TO_KEY);
    void this.router.navigateByUrl(returnTo ?? '/dashboard');
  }

  /** Remembers the page someone was on their way to, such as an app named in an email, until they have signed in. */
  rememberReturnTo(url: string): void {
    sessionStorage.setItem(RETURN_TO_KEY, url);
  }

  refreshSession() {
    const refreshToken = this.refreshToken;
    if (!refreshToken) {
      throw new Error('No refresh token');
    }

    if (!this.refreshRequest$) {
      this.refreshRequest$ = this.http.post<RefreshResponse>(
        '/api/auth/refresh',
        { refreshToken }
      ).pipe(
        tap((response) => {
          localStorage.setItem(ACCESS_TOKEN_KEY, response.accessToken);
          localStorage.setItem(REFRESH_TOKEN_KEY, response.refreshToken);
          this.session.setAuthenticated(true);
        }),
        shareReplay(1),
        finalize(() => {
          this.refreshRequest$ = null;
        })
      );
    }

    return this.refreshRequest$;
  }

  logout(): void {
    const refreshToken = this.refreshToken;
    if (refreshToken) {
      // Whatever the server answers: someone who pressed Sign out on a shared computer must not be
      // left signed in because a request failed.
      this.http.post('/api/auth/logout', { refreshToken }).pipe(
        catchError(() => of(null)),
        finalize(() => this.clearSession())
      ).subscribe();
    } else {
      this.clearSession();
    }
  }

  clearSession(): void {
    this.forget();
    void this.router.navigate(['/login']);
  }

  private forget(): void {
    localStorage.removeItem(ACCESS_TOKEN_KEY);
    localStorage.removeItem(REFRESH_TOKEN_KEY);
    // Holds the app list. The next person to sign in on this tab must not see the last one's.
    sessionStorage.clear();
    this.session.clear();
  }

  /** The session ran out while someone was using the app: say so, and keep their place. */
  sessionExpired(): void {
    // Several requests usually fail together; only the first still knows where the person was.
    if (!this.session.isAuthenticated()) {
      return;
    }
    const here = this.router.url;
    this.forget();
    this.rememberReturnTo(here);
    void this.router.navigate(['/login'], { queryParams: { expired: 1 } });
  }
}
