import { partName } from './part-name';

describe('partName', () => {
  it('names two parts on one provider by what they do', () => {
    expect(partName('website', 'coolify')).toBe('Website');
    expect(partName('Server', 'coolify')).toBe('Server');
    expect(partName('worker', 'coolify')).toBe('Background work');
  });

  it('falls back to the provider only where it can mean one thing', () => {
    expect(partName(null, 'vercel')).toBe('Website');
    expect(partName(undefined, 'railway')).toBe('Server');
    expect(partName(null, 'coolify')).toBe('App');
  });
});
