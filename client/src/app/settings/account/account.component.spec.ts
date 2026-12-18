import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { AccountComponent, AccountSecretName } from './account.component';

const KEY = '-----BEGIN RSA PRIVATE KEY-----\nbWFkZSB1cA==\n-----END RSA PRIVATE KEY-----';

describe('AccountComponent', () => {
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let fixture: ComponentFixture<AccountComponent>;
  const page = () => fixture.nativeElement as HTMLElement;
  const text = () => page().textContent!.replace(/\s+/g, ' ');
  const press = (name: string) => {
    Array.from(page().querySelectorAll('button')).find(b => b.textContent!.trim() === name)!.click();
    fixture.detectChanges();
  };
  const secrets = (appId: string | null, key: boolean) => of({ secrets: [
    { name: AccountSecretName.AppId, isSet: !!appId, isSecret: false, value: appId },
    { name: AccountSecretName.PrivateKey, isSet: key, isSecret: true }
  ] });

  function render(stored = secrets(null, false)): void {
    api = jasmine.createSpyObj<ApiService>('ApiService', ['getAccount', 'getAccountSecrets', 'saveAccountSecrets']);
    confirm = jasmine.createSpyObj<ConfirmService>('ConfirmService', ['ask']);
    api.getAccount.and.returnValue(of({ gitHubLogin: 'anna' }));
    api.getAccountSecrets.and.returnValue(stored);
    TestBed.configureTestingModule({
      imports: [AccountComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: AuthService, useValue: jasmine.createSpyObj('AuthService', ['logout']) }
      ]
    });
    fixture = TestBed.createComponent(AccountComponent);
    fixture.detectChanges();
  }

  it('says whose account is open, and does not claim a connection nobody checked', () => {
    render();
    expect(text()).toContain('Signed in as anna');
    expect(text()).not.toContain('Connected');
  });

  // The form was open and empty after a failed read, and Save then cleared the stored App ID.
  it('offers nothing to save while the saved values could not be read', () => {
    render(throwError(() => ({ status: 500 })) as never);
    expect(text()).toContain('We could not check if you saved one');
    expect(page().querySelector('form, input')).toBeNull();

    api.getAccountSecrets.and.returnValue(secrets('1234567', true));
    press('Try again');
    expect(text()).toContain('App ID 1234567');
    expect(text()).toContain('Key saved');
  });

  it('keeps the form away until someone asks for it', () => {
    render();
    expect(page().querySelector('form')).toBeNull();
    press('Add a GitHub App');
    expect(page().querySelector('form')).not.toBeNull();
  });

  it('takes the key from the file GitHub downloads', async () => {
    render();
    press('Add a GitHub App');
    const component = fixture.componentInstance;
    component.appId = ' 1234567 ';
    await component.chooseKey({ files: [new File([KEY + '\n'], 'flowers.pem')], value: 'x' } as never);
    fixture.detectChanges();
    expect(text()).toContain('flowers.pem is ready to save');

    api.saveAccountSecrets.and.returnValue(secrets('1234567', true));
    component.save();
    fixture.detectChanges();
    expect(api.saveAccountSecrets).toHaveBeenCalledOnceWith({ gitHubAppId: '1234567', gitHubAppPrivateKey: KEY });
    expect(component.privateKey).toBe('');
    expect(page().querySelector('form')).toBeNull();
    expect(text()).toContain('Saved.');
  });

  it('refuses a file that is no key, an App ID that is no number, and half an app', async () => {
    render();
    press('Add a GitHub App');
    const component = fixture.componentInstance;
    await component.chooseKey({ files: [new File(['hello'], 'photo.png')], value: '' } as never);
    expect(component.problem()).toContain('photo.png is not a private key');

    component.appId = 'my-app';
    component.save();
    expect(component.problem()).toContain('The App ID is a number');

    component.appId = '1234567';
    component.save();
    expect(component.problem()).toContain('Choose the key file too');

    component.privateKey = KEY.slice(0, 40);
    component.save();
    expect(component.problem()).toContain('not a whole private key');
    expect(api.saveAccountSecrets).not.toHaveBeenCalled();
  });

  it('does not touch the saved key when only the App ID changes', () => {
    render(secrets('1234567', true));
    press('Change');
    fixture.componentInstance.appId = '7654321';
    api.saveAccountSecrets.and.returnValue(secrets('7654321', true));
    fixture.componentInstance.save();
    expect(api.saveAccountSecrets).toHaveBeenCalledOnceWith({ gitHubAppId: '7654321' });
  });

  it('keeps what was filled in when saving fails', () => {
    render(secrets('1234567', true));
    press('Change');
    fixture.componentInstance.privateKey = KEY;
    api.saveAccountSecrets.and.returnValue(throwError(() => ({ status: 500 })));
    fixture.componentInstance.save();
    fixture.detectChanges();
    expect(page().querySelector('form [role="alert"]')!.textContent).toContain('It was not saved');
    expect(fixture.componentInstance.privateKey).toBe(KEY);
  });

  // GitHub cannot show the key again, and one press used to throw it away.
  it('asks before forgetting a key, and forgets the App ID with it', async () => {
    render(secrets('1234567', true));
    confirm.ask.and.resolveTo(false);
    press('Remove');
    await fixture.whenStable();
    expect(api.saveAccountSecrets).not.toHaveBeenCalled();

    confirm.ask.and.resolveTo(true);
    api.saveAccountSecrets.and.returnValue(secrets(null, false));
    press('Remove');
    await fixture.whenStable();
    fixture.detectChanges();
    expect(confirm.ask.calls.mostRecent().args[0].message).toContain('GitHub cannot show this key again');
    expect(api.saveAccountSecrets).toHaveBeenCalledOnceWith({ gitHubAppId: '', gitHubAppPrivateKey: '' });
    expect(text()).toContain('Add a GitHub App');
  });
});
