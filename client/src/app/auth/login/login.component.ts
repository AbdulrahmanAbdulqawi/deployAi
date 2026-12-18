import { Component, inject } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { AuthService } from '../../core/services/auth.service';
import { AuthFrameComponent } from '../frame/auth-frame.component';

@Component({
  selector: 'app-login',
  standalone: true,
  imports: [AuthFrameComponent],
  templateUrl: './login.component.html',
  styleUrl: './login.component.scss',
  // The Back button can restore this page as it was left, with its button still saying it is leaving.
  host: { '(window:pageshow)': 'leaving = false' }
})
export class LoginComponent {
  private readonly auth = inject(AuthService);

  /** The session ran out, rather than the person choosing to sign out. */
  readonly signedOut = inject(ActivatedRoute).snapshot.queryParamMap.has('expired');
  leaving = false;

  continueWithGitHub(): void {
    this.leaving = true;
    this.auth.loginWithGitHub();
  }
}
