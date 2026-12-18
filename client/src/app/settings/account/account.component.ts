import { Component, OnInit, computed, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { AccountSecret } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { SectionComponent } from '../../shared/ui/section/section.component';

export enum AccountSecretName {
  AppId = 'GITHUB_APP_ID',
  PrivateKey = 'GITHUB_APP_PRIVATE_KEY'
}

/** What GitHub's key file holds. Anything else typed or picked here would break every app it is filled in for. */
const KEY_FILE = /^-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]+-----END [A-Z ]*PRIVATE KEY-----$/;

@Component({
  selector: 'app-account',
  standalone: true,
  imports: [FormsModule, ButtonComponent, SectionComponent],
  templateUrl: './account.component.html'
})
export class AccountComponent implements OnInit {
  readonly login = signal<string | null>(null);

  readonly loading = signal(true);
  /** Nothing can be changed until it was read: saving a form that only looked empty wiped the App ID. */
  readonly loadFailed = signal(false);
  readonly savedAppId = signal('');
  /** True once a key is stored. The key itself never comes back, so this is all the page knows. */
  readonly keyStored = signal(false);
  readonly hasApp = computed(() => this.keyStored() || !!this.savedAppId());

  readonly editing = signal(false);
  readonly saving = signal(false);
  readonly saved = signal(false);
  readonly problem = signal<string | null>(null);
  readonly keyFile = signal<string | null>(null);

  appId = '';
  privateKey = '';

  constructor(
    private readonly api: ApiService,
    private readonly auth: AuthService,
    private readonly confirm: ConfirmService
  ) {}

  ngOnInit(): void {
    // Only a name beside the sign-out button. Without it the page still says how they signed in.
    this.api.getAccount().subscribe({ next: account => this.login.set(account.gitHubLogin), error: () => undefined });
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.loadFailed.set(false);
    this.api.getAccountSecrets().subscribe({
      next: (response) => {
        this.apply(response.secrets);
        this.loading.set(false);
      },
      error: () => {
        this.loadFailed.set(true);
        this.loading.set(false);
      }
    });
  }

  private apply(secrets: AccountSecret[]): void {
    this.savedAppId.set(secrets.find(s => s.name === AccountSecretName.AppId)?.value ?? '');
    this.keyStored.set(secrets.find(s => s.name === AccountSecretName.PrivateKey)?.isSet ?? false);
  }

  edit(): void {
    this.appId = this.savedAppId();
    this.clearKey();
    this.problem.set(null);
    this.saved.set(false);
    this.editing.set(true);
  }

  close(): void {
    this.clearKey();
    this.problem.set(null);
    this.editing.set(false);
  }

  private clearKey(): void {
    this.privateKey = '';
    this.keyFile.set(null);
  }

  async chooseKey(input: HTMLInputElement): Promise<void> {
    const file = input.files?.[0];
    input.value = '';
    if (!file) {
      return;
    }
    const text = (await file.text()).trim();
    if (!KEY_FILE.test(text)) {
      this.problem.set(`${file.name} is not a private key. Choose the file GitHub downloaded, which ends in .pem.`);
      return;
    }
    this.problem.set(null);
    this.privateKey = text;
    this.keyFile.set(file.name);
  }

  save(): void {
    if (this.saving()) {
      return;
    }
    const appId = this.appId.trim();
    const key = this.privateKey.trim();
    if (!/^\d+$/.test(appId)) {
      this.problem.set('The App ID is a number, like 1234567. It is on the settings page of your GitHub App.');
      return;
    }
    if (key ? !KEY_FILE.test(key) : !this.keyStored()) {
      this.problem.set(key
        ? 'That is not a whole private key. It starts with -----BEGIN and ends with PRIVATE KEY-----.'
        : 'Choose the key file too. An app needs both.');
      return;
    }

    this.saving.set(true);
    this.problem.set(null);
    // A key left alone must not be sent: an empty one means "forget it".
    this.api.saveAccountSecrets(key ? { gitHubAppId: appId, gitHubAppPrivateKey: key } : { gitHubAppId: appId }).subscribe({
      next: (response) => {
        this.apply(response.secrets);
        this.saving.set(false);
        this.saved.set(true);
        this.close();
      },
      error: () => {
        this.problem.set('It was not saved. What you filled in is still here, so try again in a moment.');
        this.saving.set(false);
      }
    });
  }

  async remove(): Promise<void> {
    const sure = await this.confirm.ask({
      title: 'Remove your GitHub App?',
      message: 'We forget its App ID and its key, and stop filling them in for new apps. Apps that already have them keep ' +
        'them. GitHub cannot show this key again, so to add the app back you may need to make a new one.',
      confirmLabel: 'Remove',
      destructive: true
    });
    if (!sure || this.saving()) {
      return;
    }

    this.close();
    this.saving.set(true);
    this.saved.set(false);
    this.api.saveAccountSecrets({ gitHubAppId: '', gitHubAppPrivateKey: '' }).subscribe({
      next: (response) => {
        this.apply(response.secrets);
        this.saving.set(false);
      },
      error: () => {
        this.problem.set('It was not removed. Try again in a moment.');
        this.saving.set(false);
      }
    });
  }

  signOut(): void {
    this.auth.logout();
  }
}
