import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { HttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, RouterStateSnapshot, provideRouter } from '@angular/router';
import { authGuard } from '../guards/auth.guard';
import { authInterceptor } from '../interceptors/auth.interceptor';
import { AuthService } from './auth.service';

/** Coming and going: what is kept, what is forgotten, and where someone ends up. */
describe('AuthService', () => {
  const CACHE = 'deployai_projects_cache';
  let auth: AuthService;
  let http: HttpTestingController;
  let navigateByUrl: jasmine.Spy;
  let navigate: jasmine.Spy;

  beforeEach(() => {
    sessionStorage.clear();
    localStorage.setItem('deployai_access_token', 'old');
    localStorage.setItem('deployai_refresh_token', 'old-refresh');
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(withInterceptors([authInterceptor])), provideHttpClientTesting()]
    });
    auth = TestBed.inject(AuthService);
    http = TestBed.inject(HttpTestingController);
    const router = TestBed.inject(Router);
    navigateByUrl = spyOn(router, 'navigateByUrl').and.resolveTo(true);
    navigate = spyOn(router, 'navigate').and.resolveTo(true);
  });

  afterEach(() => {
    sessionStorage.clear();
    localStorage.removeItem('deployai_access_token');
    localStorage.removeItem('deployai_refresh_token');
  });

  it('lands on the apps after an ordinary sign-in', () => {
    auth.handleCallback('a', 'r');

    expect(navigateByUrl).toHaveBeenCalledOnceWith('/dashboard');
  });

  it('carries on to the page someone was going to, once', () => {
    auth.clearSession();
    TestBed.runInInjectionContext(() => authGuard(null!, { url: '/projects/p1/activity' } as RouterStateSnapshot));
    auth.handleCallback('a', 'r');
    auth.handleCallback('b', 's');

    expect(navigateByUrl.calls.allArgs()).toEqual([['/projects/p1/activity'], ['/dashboard']]);
  });

  // Sign out used to wait for the server to say yes: with it down, the button did nothing at all.
  it('signs out even when the server cannot be told', () => {
    sessionStorage.setItem(CACHE, '[]');
    auth.logout();
    http.expectOne('/api/auth/logout').flush(null, { status: 503, statusText: 'Down' });

    expect(auth.accessToken).toBeNull();
    expect(auth.isAuthenticated()).toBeFalse();
    expect(sessionStorage.getItem(CACHE)).withContext('the last person’s app list').toBeNull();
    expect(navigate).toHaveBeenCalledOnceWith(['/login']);
  });

  it('explains a session that ran out, once, and keeps the person’s place', () => {
    spyOnProperty(TestBed.inject(Router), 'url').and.returnValue('/projects/p1/settings');
    const client = TestBed.inject(HttpClient);
    client.get('/api/one').subscribe({ error: () => undefined });
    client.get('/api/two').subscribe({ error: () => undefined });

    const refused = { status: 401, statusText: 'Unauthorized' };
    http.expectOne('/api/one').flush(null, refused);
    http.expectOne('/api/two').flush(null, refused);
    http.expectOne('/api/auth/refresh').flush(null, refused);

    expect(navigate).toHaveBeenCalledOnceWith(['/login'], { queryParams: { expired: 1 } });
    expect(sessionStorage.getItem('deployai_return_to')).toBe('/projects/p1/settings');
  });
});
