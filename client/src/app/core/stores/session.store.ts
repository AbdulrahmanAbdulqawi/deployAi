import { Injectable, signal } from '@angular/core';

const ACCESS_TOKEN_KEY = 'deployai_access_token';

@Injectable({ providedIn: 'root' })
export class SessionStore {
  readonly isAuthenticated = signal(!!localStorage.getItem(ACCESS_TOKEN_KEY));

  setAuthenticated(value: boolean): void {
    this.isAuthenticated.set(value);
  }

  clear(): void {
    this.isAuthenticated.set(false);
  }
}
