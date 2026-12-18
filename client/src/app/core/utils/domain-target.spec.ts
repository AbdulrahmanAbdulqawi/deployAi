import { ProjectTarget } from '../models/api.models';
import { isFreeAddress, pickDomainTargetId } from './domain-target';

describe('pickDomainTargetId', () => {
  it('never puts an address on a database or a file store', () => {
    const part = (id: string, role: string) => ({ id, providerName: 'coolify', config: JSON.stringify({ role }) }) as ProjectTarget;

    expect(pickDomainTargetId([part('db', 'database'), part('api', 'server')])).toBe('api');
    expect(pickDomainTargetId([part('db', 'database'), part('files', 'storage')])).toBeNull();
  });

  const target = (overrides: Partial<ProjectTarget>): ProjectTarget => ({
    id: 'target-id',
    providerName: 'vercel',
    credentialId: 'cred-1',
    providerProjectId: 'proj-1',
    ...overrides
  });

  it('returns null when there are no targets', () => {
    expect(pickDomainTargetId([])).toBeNull();
  });

  it('picks the target whose config role is "website"', () => {
    const api = target({ id: 'api', config: JSON.stringify({ role: 'server' }) });
    const website = target({ id: 'website', config: JSON.stringify({ role: 'website' }) });
    expect(pickDomainTargetId([api, website])).toBe('website');
  });

  it('falls back to the first target when none is marked as website', () => {
    const first = target({ id: 'first' });
    const second = target({ id: 'second' });
    expect(pickDomainTargetId([first, second])).toBe('first');
  });

  it('falls back to the first target when config is not valid JSON', () => {
    const broken = target({ id: 'broken', config: 'not-json' });
    expect(pickDomainTargetId([broken])).toBe('broken');
  });
});

describe('isFreeAddress', () => {
  it('knows the addresses that come with the hosting', () => {
    for (const url of ['https://shop.deployat.com', 'http://a.203.0.113.7.sslip.io/', 'shop.vercel.app', 'https://x.up.railway.app']) {
      expect(isFreeAddress(url)).withContext(url).toBeTrue();
    }
  });

  it('does not mistake a bought name for one', () => {
    for (const url of ['https://shop.example', 'https://notdeployat.com', 'not a url']) {
      expect(isFreeAddress(url)).withContext(url).toBeFalse();
    }
  });
});
