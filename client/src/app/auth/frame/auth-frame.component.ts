import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AwningComponent } from '../../shared/awning/awning.component';
import { BrandLogoComponent } from '../../shared/brand-logo/brand-logo.component';

/** The shopfront around everything that happens before someone is signed in. */
@Component({
  selector: 'app-auth-frame',
  standalone: true,
  imports: [RouterLink, AwningComponent, BrandLogoComponent],
  templateUrl: './auth-frame.component.html',
  styleUrl: './auth-frame.component.scss'
})
export class AuthFrameComponent {}
