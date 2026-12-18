import {
  LandingActor as A,
  LandingIcon,
  LandingScene as P,
  LandingSignState as S,
  LandingStory,
  LandingStoryId,
  LandingTone as T
} from './landing-stories';

/**
 * The front page's own text: the same page, signs and drawings as the stories, with what DeployAt
 * does said plainly and nobody's story around it.
 *
 * Every sentence is a claim about the product, so check it against the code before changing it. The
 * stories once said "we never change your project without asking", while publishing a .NET server
 * commits DeployAt's own Dockerfile.
 */
export const PLAIN_PAGE: LandingStory = {
  id: LandingStoryId.Plain,
  label: 'Without a story',
  audience: 'The short version',
  hero: {
    sticker: 'From GitHub to a live address',
    headline: { before: 'Put your GitHub project ', accent: 'online.', after: '' },
    body: 'DeployAt reads your code, works out what it needs, and publishes the website, the server and the database together. Then it checks on your app every hour.',
    closedTop: 'Your app is',
    closedNote: 'only on your computer',
    signTop: 'Your app is',
    signAddress: 'yourapp.deployat.com',
    hint: 'Press the sign to turn it.',
    cta: 'Get started'
  },
  intro: {
    kicker: 'What it does',
    title: 'Hosting, set up for you.',
    paragraphs: [
      'An app needs more than its code to run: a server, often a database, the right settings and a web address. DeployAt finds out which of these yours needs, sets them up and connects them.'
    ],
    cards: [
      { badge: 'Your code', icon: LandingIcon.App, title: 'Reads the project.', body: 'It finds the website, the server and any background work, and how each part is built. You do not write configuration.' },
      { badge: 'What it needs', icon: LandingIcon.Database, title: 'Adds the rest.', body: 'It creates the database, connects it, and fills in the settings it can. You are asked only for what only you know.' },
      { badge: 'Online', icon: LandingIcon.Address, title: 'Gives it an address.', body: 'Your app gets its own address with a security certificate. Use your own domain whenever you like.' }
    ]
  },
  demo: {
    kicker: 'How it works',
    title: 'From sign-in to live, step by step.',
    appName: 'Your app',
    address: 'yourapp.deployat.com',
    themLabel: 'You do this',
    stages: [
      { name: 'Start', scene: P.Laptop, actor: A.Them, sign: S.Closed, title: 'Your app works on your computer.', body: 'If its code is on GitHub, you have everything you need. You do not need a server or an account with a hosting company.', footnote: 'No one else can open it yet.', lines: [{ label: 'Where it runs', value: 'Your computer', tone: T.Bad }, { label: 'Who can open it', value: 'Only you', tone: T.Bad }] },
      { name: 'Connect', scene: P.Connect, actor: A.Them, sign: S.Closed, title: 'Connect GitHub and pick the project.', body: 'Sign in with GitHub once, then choose a project from your list.', footnote: 'We never edit your own code without asking.', lines: [{ label: 'GitHub', value: 'Connected', tone: T.Good }, { label: 'Project', value: 'your-project', tone: T.Plain }] },
      { name: 'Scan', scene: P.Read, actor: A.Us, sign: S.Closed, title: 'DeployAt works out what is in it.', body: 'It reads the code and lists each part it found and what is still needed. If something is unclear, it asks you rather than guessing.', footnote: 'You see this plan before anything is published.', lines: [{ label: 'Website', value: 'Found', tone: T.Good }, { label: 'Server', value: 'Found', tone: T.Good }, { label: 'Database', value: 'Needed', tone: T.Waiting }, { label: 'Email key', value: 'Needed from you', tone: T.Waiting }] },
      { name: 'Set up', scene: P.WireUp, actor: A.Us, sign: S.Ready, title: 'It creates and connects what is missing.', body: 'The database is created and connected to the server. You fill in the settings only you can know, such as the key for a service you use.', footnote: 'Settings DeployAt can work out are filled in for you.', lines: [{ label: 'Database', value: 'Created and connected', tone: T.Good }, { label: 'Email key', value: 'You entered it', tone: T.Good }] },
      { name: 'Approve', scene: P.Approve, actor: A.Them, sign: S.Ready, title: 'You approve the setup files.', body: 'If your project needs files that tell a server how to run it, DeployAt names them and asks once. They go in as a pull request, so you can always see what was added.', footnote: 'The files are yours, in your own repository.', lines: [{ label: 'Files to add', value: '2', tone: T.Plain }, { label: 'Your answer', value: 'Approved', tone: T.Good }] },
      { name: 'Publish', scene: P.Open, actor: A.Us, sign: S.Open, title: 'Your app is online.', body: 'DeployAt builds it, puts it online and opens its pages to see that they load. Watch it happen, or close the page and get an email when it is done.', footnote: 'The example behind the door works. Try it.', lines: [{ label: 'Address', value: 'yourapp.deployat.com', tone: T.Plain }, { label: 'Pages', value: 'Load', tone: T.Good }, { label: 'Certificate', value: 'Valid', tone: T.Good }] },
      { name: 'Monitor', scene: P.Watch, actor: A.Us, sign: S.Open, title: 'It is checked every hour.', body: 'DeployAt opens your app, looks for errors, and makes sure its settings and certificate are still in place. You get an email when something changes.', footnote: '“Could not check” is shown as exactly that.', lines: [{ label: '15:00', value: 'All good', tone: T.Good }, { label: '14:00', value: 'All good', tone: T.Good }, { label: '13:00', value: 'Could not check', tone: T.Neutral }] },
      { name: 'Recover', scene: P.Recover, actor: A.Us, sign: S.Open, title: 'A failed update does not take it down.', body: 'If a new version does not build, people keep using the one before it. You see the reason in plain words and, where possible, a suggested fix to approve.', footnote: 'You can also go back to an earlier version yourself.', lines: [{ label: 'What visitors see', value: 'The last working version', tone: T.Good }, { label: 'New version', value: 'Did not build', tone: T.Bad }] }
    ]
  },
  watch: {
    title: 'Publishing is one day. Running it is every day after.',
    body: 'Once an hour DeployAt checks that your app opens, that its settings are still there, that it is not logging errors and that its certificate is valid. You hear from it when an answer changes, not every hour.',
    hours: {
      title: 'Checked every hour',
      rows: [
        { label: 'Pages', value: 'Do they open?' },
        { label: 'Settings', value: 'Are they all there?' },
        { label: 'Certificate', value: 'Is it valid?' }
      ]
    },
    logTitle: 'Example: one afternoon',
    entries: [
      { time: '16:00', text: 'All checks passed.' },
      { time: '15:00', text: 'All checks passed.' },
      { time: '14:00', text: 'The database could not be reached to check it. Everything else passed.' },
      { time: '13:00', text: 'All checks passed.' }
    ]
  },
  recover: {
    kicker: 'When something goes wrong',
    title: 'You are told what happened and what to do.',
    body: 'Error logs are there if you want them, but you should not need them. DeployAt says which part failed, why, and whether you or DeployAt can put it right. Recent versions are kept, so you can go back to one that worked.',
    noteBadge: 'Example: needs you',
    noteTitle: 'The new version did not build.',
    noteBody: 'Your app is still online on the version before it. The new code has an error in it. DeployAt can suggest a fix as a pull request, for you to accept or ignore.'
  },
  places: {
    kicker: 'Where it runs',
    title: 'On our servers or on yours.',
    cards: [
      { badge: 'Our servers', icon: LandingIcon.Server, title: 'Nothing to set up.', body: 'Your app runs on DeployAt’s servers, kept apart from everyone else’s, at', address: 'yourapp.deployat.com' },
      { badge: 'Your server', icon: LandingIcon.Plug, title: 'Connect Coolify.', body: 'If you already run a server with Coolify, connect it once and publish there. The hourly checks are the same.' },
      { badge: 'Your domain', icon: LandingIcon.Nameplate, title: 'Use your own name.', body: 'Buy a domain in DeployAt or connect one you own. The certificate is set up once the domain points at your app.' }
    ]
  },
  closing: 'Ready when you are.',
  footnote: 'The examples on this page use made-up names, addresses and times.'
};
