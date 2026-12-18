import { FleetCheckState } from '../models/api.models';
import { timeAgo } from './publish-state';
import { providerLabel } from './target-config';

/** One check of the hourly look, the way a person would say it. */
export interface CheckWords {
  /** What was found, or for a check that could not run, what we wanted to know. */
  title: string;
  /** What that means for the people using the app. */
  meaning: string | null;
  /** What the check itself said, for whoever wants the detail. Null when `meaning` already says it. */
  exact: string | null;
}

interface Phrases {
  good: string;
  bad: string;
  ask: string;
  /** Set where the check's own message is written for developers; it is then kept as `exact`. */
  meaning?: string;
  /** When a warning is a different thing from a failure, not a milder one. */
  warning?: string;
}

/**
 * `who` is the part the check is about ("server"), `what` the thing named in its id (a web address)
 * and `where` the provider.
 */
type Phrasing = (names: { who: string; what: string; where: string }) => Phrases;

const PHRASES: Record<string, Phrasing> = {
  'website.reachable': () => ({
    good: 'Your website opens',
    bad: 'Your website does not open',
    ask: 'Does your website open?',
    meaning: 'Visitors see an error, or nothing at all.'
  }),
  'website.spa_shell': () => ({
    good: 'Your homepage loads your app',
    bad: 'Your homepage may be empty',
    ask: 'Does your homepage load your app?',
    meaning: 'It opens, but it does not load any of your app’s code. Open it and look: if you see your page, all is well.'
  }),
  'website.split_origin_wiring': () => ({
    good: 'Your website knows where your server is',
    bad: 'Your website may not know where your server is',
    ask: 'Does your website know where your server is?',
    meaning: 'Pages can open and still show no data.'
  }),
  'server.reachable': () => ({
    good: 'Your server answers',
    bad: 'Your server does not answer',
    ask: 'Does your server answer?',
    meaning: 'Anything that needs it, such as signing in or saving something, will not work.'
  }),
  'server.health': () => ({
    good: 'Your server says it is fine',
    bad: 'Your server did not say it is fine',
    ask: 'Does your server say it is fine?',
    meaning: 'We asked at the address where servers usually tell how they are doing. An app without such an address shows this too.'
  }),
  'connection.api_health': () => ({
    good: 'Your server is ready for your website',
    bad: 'Your server is not ready for your website',
    ask: 'Is your server ready for your website?',
    meaning: 'Pages may open without their data.'
  }),
  'connection.website_proxy': () => ({
    good: 'Your website reaches your server',
    bad: 'Your website does not reach your server',
    ask: 'Does your website reach your server?',
    meaning: 'Pages open, but signing in or loading data will not work.'
  }),
  'connection.cors': () => ({
    good: 'Your server lets your website in',
    bad: 'Your server turns your website away',
    ask: 'Does your server let your website in?',
    meaning: 'Pages open, but signing in or loading data may not work.'
  }),
  'provider.application_exists': ({ who, where }) => ({
    good: `Your ${who} is in its place on ${where}`,
    bad: `Your ${who} is not running`,
    ask: `Is your ${who} running?`,
    warning: `Your ${who} is being put online right now`
  }),
  'runtime.exceptions': ({ who }) => ({
    good: `Your ${who} reports no errors`,
    bad: `Your ${who} reports errors while it runs`,
    ask: `Does your ${who} report errors?`,
    meaning: 'Something inside your app goes wrong when people use it.'
  }),
  'config.required': ({ who }) => ({
    good: `Your ${who} has the settings it needs`,
    bad: `Your ${who} is missing a setting it needs`,
    ask: `Does your ${who} have the settings it needs?`
  }),
  'config.drift': () => ({
    good: 'Your settings are the ones you last published',
    bad: 'Settings changed since you last published',
    ask: 'Did settings change since you last published?'
  }),
  'provider.connection': ({ where }) => ({
    good: `DeployAt can sign in to ${where}`,
    bad: `DeployAt can no longer sign in to ${where}`,
    ask: `Can DeployAt sign in to ${where}?`
  }),
  'domain.certificate': ({ what }) => ({
    good: `${what} is safe to visit`,
    bad: `Browsers warn people about ${what}`,
    ask: `Is ${what} safe to visit?`,
    warning: `The certificate of ${what} runs out soon`
  }),
  'domain.dns': ({ what }) => ({
    good: `${what} leads to your app`,
    bad: `${what} does not lead to your app`,
    ask: `Does ${what} lead to your app?`,
    warning: `${what} may not lead straight to your app`
  }),
  'platform.isolation': () => ({
    good: 'Your app is kept apart from other people’s apps',
    bad: 'Your app is not kept apart from other people’s apps',
    ask: 'Is your app kept apart from other people’s apps?'
  }),
  'deployment.never_succeeded': () => ({
    good: 'Your app is online',
    bad: 'Your app is not online yet',
    ask: 'Your app has no address to open yet'
  }),
  contributor: () => ({
    good: 'All our checks ran',
    bad: 'Some of our checks did not run',
    ask: 'Some of our checks did not run',
    meaning: 'This is on our side. We try again every hour.'
  })
};

/** The check without what it is about: `coolify+coolify:website.reachable` and `config.required:<id>` both lose the rest. */
export function checkKind(checkId: string): string {
  const withoutPair = checkId.replace(/^[\w-]+\+[\w-]+:/, '');
  return withoutPair.startsWith('contributor.') ? 'contributor' : withoutPair.split(':')[0];
}

/**
 * The checks were written for whoever builds DeployAt ("SPA shell", "CORS", "Split-origin bundle wiring"),
 * and the people reading them publish apps without knowing those words. A check this list has never heard
 * of keeps its own label and message.
 *
 * `who` is the part it is about, when the caller knows it from the check's target.
 */
export function checkWords(check: Pick<FleetCheckState, 'checkId' | 'label' | 'status' | 'message'>, who = 'app'): CheckWords {
  const message = readable(check.message);
  const phrasing = PHRASES[checkKind(check.checkId)];
  if (!phrasing) {
    return { title: withProviderNames(check.label), meaning: message || null, exact: null };
  }

  const phrases = phrasing({
    who: who.toLowerCase(),
    what: check.checkId.split(':').pop() ?? '',
    where: providerIn(check.label) ?? 'your host'
  });

  switch (check.status) {
    case 'passed':
      return { title: phrases.good, meaning: null, exact: message || null };
    case 'failed':
    case 'warning':
      return {
        title: (check.status === 'warning' && phrases.warning) || phrases.bad,
        meaning: phrases.meaning ?? (message || null),
        exact: phrases.meaning ? message || null : null
      };
    default:
      // Could not look: the reason is the only news, and it is about us, not about the app.
      return checkKind(check.checkId) === 'contributor'
        ? { title: phrases.ask, meaning: phrases.meaning ?? null, exact: null }
        : { title: phrases.ask, meaning: message || null, exact: null };
  }
}

/** Since when a problem has been there; for a check that could not run, what the last one that could found. */
export function checkSince(
  check: Pick<FleetCheckState, 'status' | 'statusChangedAt' | 'lastConclusiveStatus' | 'lastConclusiveAt'>
): string | null {
  if (check.status === 'failed' || check.status === 'warning') {
    const when = timeAgo(check.statusChangedAt);
    return when ? `We first saw this ${when}.` : null;
  }
  if (check.status === 'inconclusive') {
    const when = timeAgo(check.lastConclusiveAt);
    switch (when && check.lastConclusiveStatus) {
      case 'passed':
        return `The last time we could look, ${when}, it was fine.`;
      case 'failed':
      case 'warning':
        return `The last time we could look, ${when}, something was wrong with it.`;
    }
  }
  return null;
}

const PROVIDER = /\b(coolify|railway|vercel)\b/gi;

function providerIn(label: string): string | null {
  const found = label.match(PROVIDER)?.pop();
  return found ? providerLabel(found.toLowerCase()) : null;
}

/** The messages carry the name of the error for our own log, and "9 day(s)". */
function readable(text: string): string {
  return withProviderNames(text)
    .replace(/ \(\w*Exception\)/g, '')
    .replace(/\b(\d+) (\w+)\(s\)/g, (_all, count: string, noun: string) => `${count} ${noun}${count === '1' ? '' : 's'}`);
}

/** Stored names are lower case; "The app exists on coolify" reads like a typo. Web addresses are left alone. */
function withProviderNames(text: string): string {
  return text.replace(PROVIDER, (name, _group, at: number) => {
    const before = text[at - 1] ?? ' ';
    const after = text.slice(at + name.length, at + name.length + 2);
    const inAddress = /[./@-]/.test(before) || /^(\.\w|[/-])/.test(after);
    return inAddress ? name : providerLabel(name.toLowerCase());
  });
}
