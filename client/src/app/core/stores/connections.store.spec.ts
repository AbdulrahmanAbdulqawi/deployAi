import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { ApiService } from '../services/api.service';
import { CredentialSummary, ProviderName } from '../models/api.models';
import { ConnectionsStore } from './connections.store';

/**
 * Settings lists the connections a user brought. Since plan item 6.1 the API also lists DeployAt's own
 * servers so the wizard can offer them; counted here, they would show Coolify as connected to a user who
 * connected nothing, and offer to remove a connection DeployAt recreates on the next load.
 */
describe('ConnectionsStore', () => {
  const platform: CredentialSummary = {
    id: 'platform', providerName: ProviderName.Coolify, label: "DeployAt's servers", isValid: true, isPlatform: true
  };

  function load(credentials: CredentialSummary[]): ConnectionsStore {
    TestBed.configureTestingModule({
      providers: [{
        provide: ApiService,
        useValue: {
          getCredentials: () => of({ credentials }),
          getProviders: () => of({ providers: [] })
        }
      }]
    });
    const store = TestBed.inject(ConnectionsStore);
    store.load();
    return store;
  }

  it('does not count DeployAt servers as a Coolify the user connected', () => {
    const store = load([platform]);

    expect(store.credentials()).toEqual([]);
    expect(store.isConnected(ProviderName.Coolify)).toBeFalse();
    expect(store.platformServers()).toBeTrue();
  });

  it('still lists a Coolify the user connected', () => {
    const own: CredentialSummary = { id: 'own', providerName: ProviderName.Coolify, label: 'Mine', isValid: true };
    const store = load([own, platform]);

    expect(store.credentials().map(c => c.id)).toEqual(['own']);
    expect(store.isConnected(ProviderName.Coolify)).toBeTrue();
  });

  it('does not count on DeployAt servers that are out of reach', () => {
    expect(load([{ ...platform, isValid: false }]).platformServers()).toBeFalse();
  });
});
