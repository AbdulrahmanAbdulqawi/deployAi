import { VerificationCheckStatus } from '../models/api.models';
import { checkKind, checkWords } from './check-words';

describe('checkWords', () => {
  const words = (checkId: string, status: VerificationCheckStatus, label = 'Label', message = 'A message.', who?: string) =>
    checkWords({ checkId, label, status, message }, who);

  it('says what a failed check means and keeps the exact message', () => {
    const cors = words('connection.cors', 'failed', 'CORS', 'Access-Control-Allow-Origin is missing.');

    expect(cors.title).toBe('Your server turns your website away');
    expect(cors.meaning).toContain('signing in');
    expect(cors.exact).toBe('Access-Control-Allow-Origin is missing.');
  });

  // Two pairs of parts in one project put their providers in front of the id.
  it('knows a check whatever is written around its name', () => {
    expect(checkKind('vercel+railway:website.reachable')).toBe('website.reachable');
    expect(checkKind('config.required:3f0c')).toBe('config.required');
    expect(checkKind('contributor.live_urls')).toBe('contributor');
  });

  it('asks rather than answers when the check could not run, and gives the reason', () => {
    const blind = words('server.reachable', 'inconclusive', 'API reachable', 'DeployAt could not reach coolify.');

    expect(blind.title).toBe('Does your server answer?');
    expect(blind.meaning).toBe('DeployAt could not reach Coolify.');
  });

  it('names the part and the provider', () => {
    const gone = words(
      'provider.application_exists:t1',
      'failed',
      'API exists on coolify',
      'The app exists on coolify but is not running ("exited").',
      'Server'
    );

    expect(gone.title).toBe('Your server is not running');
    expect(gone.meaning).toContain('exists on Coolify');
    expect(gone.exact).toBeNull();
  });

  it('does not call a warning a failure where they are different things', () => {
    expect(words('provider.application_exists:t1', 'warning', 'API exists on coolify', 'x', 'Server').title).toContain('being put online');
    expect(words('domain.certificate:shop.example.com', 'warning').title).toBe('The certificate of shop.example.com runs out soon');
  });

  it('leaves web addresses alone when it writes a provider name properly', () => {
    const text = words('something.new', 'failed', 'Label', 'coolify answered at https://coolify.example.com and my-coolify.dev').meaning;

    expect(text).toBe('Coolify answered at https://coolify.example.com and my-coolify.dev');
  });

  it('leaves out the name of the error and counts properly', () => {
    expect(words('server.reachable', 'inconclusive', 'x', 'DeployAt could not check this app with coolify (HttpRequestException).').meaning)
      .toBe('DeployAt could not check this app with Coolify.');
    expect(words('domain.certificate:a.com', 'warning', 'x', 'It expires in 9 day(s).').meaning).toBe('It expires in 9 days.');
    expect(words('domain.certificate:a.com', 'warning', 'x', 'It expires in 1 day(s).').meaning).toBe('It expires in 1 day.');
  });

  it('says that checks which did not run are our side of things', () => {
    expect(words('contributor.runtime', 'inconclusive').meaning).toContain('on our side');
  });

  it('keeps the words of a check it has never heard of', () => {
    expect(words('something.new', 'failed', 'A new check', 'It broke.')).toEqual({ title: 'A new check', meaning: 'It broke.', exact: null });
  });
});
