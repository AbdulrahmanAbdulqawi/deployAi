import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';
import { LoginComponent } from './login.component';

describe('LoginComponent', () => {
  function render(query: Record<string, string> = {}) {
    const loginWithGitHub = jasmine.createSpy('loginWithGitHub');
    TestBed.configureTestingModule({
      imports: [LoginComponent],
      providers: [
        provideRouter([]),
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(query) } } },
        { provide: AuthService, useValue: { loginWithGitHub } }
      ]
    });
    const fixture = TestBed.createComponent(LoginComponent);
    fixture.detectChanges();
    return { fixture, root: fixture.nativeElement as HTMLElement, loginWithGitHub };
  }

  it('goes to GitHub once, and says so', () => {
    const { fixture, root, loginWithGitHub } = render();
    const button = root.querySelector<HTMLButtonElement>('.github')!;

    button.click();
    fixture.detectChanges();
    button.click();

    expect(loginWithGitHub).toHaveBeenCalledTimes(1);
    expect(button.textContent).toContain('Taking you to GitHub');
  });

  it('says what GitHub is about to ask for', () => {
    expect(render().root.textContent).toContain('read and write your projects');
  });

  it('explains a session that ran out, and only then', () => {
    expect(render().root.textContent).not.toContain('signed out');
    TestBed.resetTestingModule();
    expect(render({ expired: '1' }).root.textContent).toContain('signed out after some time away');
  });

  it('has no link that goes nowhere', () => {
    const links = Array.from(render().root.querySelectorAll('a')).map(a => a.getAttribute('href'));

    expect(links).toEqual(['/']);
  });
});
