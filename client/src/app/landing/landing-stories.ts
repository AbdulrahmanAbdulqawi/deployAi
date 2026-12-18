/**
 * The example stories the landing page tells, one per kind of visitor. The page is one template;
 * each story fills it. To add a story, add an id here, an entry in LANDING_STORIES, and it joins
 * the rotation and gets its own link at /for/<id>.
 *
 * Every product claim in a story must be something DeployAt actually does. The people, businesses,
 * addresses and times are invented, and the footer says so. When the product changes, check the
 * stories: a landing page that promises a check DeployAt does not run is the same failure as a
 * health check that reports "passed" for something it never looked at.
 */
export enum LandingStoryId {
  Maker = 'makers',
  VibeCoder = 'vibe-coders',
  Agency = 'agencies',
  /** The plain front page (landing-plain.ts): no story, never in the rotation. */
  Plain = 'everyone'
}

/** A story that can be told; the plain front page is not one. */
export type TellableStory = Exclude<LandingStoryId, LandingStoryId.Plain>;

/** The four states a sign can show, in the product's own words. */
export enum LandingSignState {
  Closed = 'closed',
  Ready = 'ready',
  Open = 'open',
  NeedsYou = 'needs-you'
}

/** Who does a stage. The point of the demo is that most stages are ours. */
export enum LandingActor {
  Them = 'them',
  Client = 'client',
  Us = 'us'
}

/** How a value in the demo's little status panel should read. */
export enum LandingTone {
  Good = 'good',
  Waiting = 'waiting',
  Bad = 'bad',
  Neutral = 'neutral',
  Plain = 'plain'
}

/** The drawn icons a card can carry (see LandingIconComponent). */
export enum LandingIcon {
  Messages = 'messages',
  App = 'app',
  Laptop = 'laptop',
  Address = 'address',
  Database = 'database',
  Key = 'key',
  Alarm = 'alarm',
  Spreadsheet = 'spreadsheet',
  Dice = 'dice',
  Server = 'server',
  Plug = 'plug',
  Nameplate = 'nameplate',
  Photo = 'photo',
  Mail = 'mail',
  Padlock = 'padlock'
}

/** What the little shop beside the steps acts out (see LandingSceneComponent). Used at most once per story. */
export enum LandingScene {
  Laptop = 'laptop',
  Connect = 'connect',
  Read = 'read',
  WireUp = 'wire-up',
  Approve = 'approve',
  Open = 'open',
  Preview = 'preview',
  Name = 'name',
  Watch = 'watch',
  Recover = 'recover',
  GoBack = 'go-back'
}

export interface LandingHeadline {
  before: string;
  accent: string;
  after: string;
}

export interface LandingStatusLine {
  label: string;
  value: string;
  tone: LandingTone;
}

export interface LandingStage {
  name: string;
  scene: LandingScene;
  actor: LandingActor;
  title: string;
  body: string;
  sign: LandingSignState;
  lines: LandingStatusLine[];
  footnote: string;
}

export interface LandingCard {
  icon: LandingIcon;
  badge: string;
  title: string;
  body: string;
  /** An address that ends the body's sentence, set apart and free to wrap. */
  address?: string;
}

export interface LandingLogEntry {
  time: string;
  text: string;
}

export interface LandingStory {
  id: LandingStoryId;
  /** Short name for the "other stories" links. */
  label: string;
  /** Who it is for, in the visitor's words. */
  audience: string;
  hero: {
    sticker: string;
    /** Used only when a link chose this story; the rotating home page keeps the brand line. */
    headline: LandingHeadline;
    body: string;
    /** What the sign says before it turns; the shopkeeper's words when left out. */
    closedTop?: string;
    closedNote?: string;
    signTop: string;
    signAddress: string;
    hint?: string;
    cta: string;
  };
  intro: {
    kicker: string;
    title: string;
    paragraphs: string[];
    cards: LandingCard[];
  };
  demo: {
    kicker: string;
    title: string;
    appName: string;
    /** The address shown once a visitor steps inside the open shop. */
    address: string;
    /** Names the visitor's own role in the actor badge, e.g. "Anna does this". */
    themLabel: string;
    clientLabel?: string;
    stages: LandingStage[];
  };
  watch: {
    title: string;
    body: string;
    /** The sticker under the text; the shop's opening hours when left out. */
    hours?: { title: string; rows: { label: string; value: string }[] };
    logTitle: string;
    entries: LandingLogEntry[];
  };
  recover: {
    kicker: string;
    title: string;
    body: string;
    noteBadge: string;
    noteTitle: string;
    noteBody: string;
  };
  places: {
    kicker: string;
    title: string;
    cards: LandingCard[];
  };
  closing: string;
  footnote: string;
}

/** The home page's headline. It fits every story, so rotating the story never changes the promise. */
export const BRAND_HEADLINE: LandingHeadline = { before: 'You built it. Let’s ', accent: 'open', after: ' it.' };

/** Where it runs is the same for every story but the names in it. */
function storyPlaces(ourAddress: string, ownDomain: string): LandingStory['places'] {
  return {
    kicker: 'Where it runs',
    title: 'Your server or ours. Your name or ours.',
    cards: [
      { badge: 'Our servers', icon: LandingIcon.Server, title: 'Nothing to rent.', body: 'Your app runs on DeployAt’s servers, kept apart from everyone else’s, at', address: ourAddress },
      { badge: 'Your server', icon: LandingIcon.Plug, title: 'Already have Coolify?', body: 'Connect it once. Every app you open after that runs there, and we still check each one every hour.' },
      { badge: 'Your name', icon: LandingIcon.Nameplate, title: `On ${ownDomain}.`, body: 'Buy a domain here or bring one you own. The padlock goes on once we’ve checked it really points at your app.' }
    ]
  };
}

const T = LandingTone;
const S = LandingSignState;
const A = LandingActor;
const P = LandingScene;

export const LANDING_STORIES: Record<TellableStory, LandingStory> = {
  [LandingStoryId.Maker]: {
    id: LandingStoryId.Maker,
    label: 'Anna’s flower farm',
    audience: 'You built an app with AI',
    hero: {
      sticker: 'Built it with AI? Perfect.',
      headline: BRAND_HEADLINE,
      body: 'Turn your GitHub project into a working app anyone can visit. We set up what it needs, put it online and check on it every hour.',
      signTop: 'Come on in, we’re',
      signAddress: 'annasflowers.deployat.com',
      cta: 'Open my app'
    },
    intro: {
      kicker: 'Meet Anna',
      title: 'She grows flowers. Then, over a few evenings, she built an app.',
      paragraphs: [
        'Every Friday Anna spent hours answering messages, sending photos of what was in bloom and keeping track of reservations for Saturday’s market.',
        'So she asked AI to help her build something better. She can upload her flowers, set what’s available and take reservations. There was just one problem: it worked on her laptop, and her customers couldn’t see it.'
      ],
      cards: [
        { badge: 'Friday', icon: LandingIcon.Messages, title: 'Fifty messages.', body: 'Photos of what’s in bloom, sent one customer at a time.' },
        { badge: 'A few evenings later', icon: LandingIcon.App, title: 'An app that works.', body: 'Flowers, availability and reservations, exactly how she wanted.' },
        { badge: 'The catch', icon: LandingIcon.Laptop, title: 'Only on her laptop.', body: 'Servers, databases, domains: none of it was why she started.' }
      ]
    },
    demo: {
      kicker: 'How Anna opened, in eight steps',
      title: 'Only three are hers.',
      appName: 'Anna’s Flowers',
      address: 'annasflowers.deployat.com',
      themLabel: 'Anna does this',
      stages: [
        { name: 'Closed', scene: P.Laptop, actor: A.Them, sign: S.Closed, title: 'Anna built an app. Only she can use it.', body: 'Flowers, photos, availability, reservations: all working, all on one laptop. Her customers are still sending messages.', footnote: 'Where most AI-built apps stop.', lines: [{ label: 'Where it runs', value: 'Anna’s laptop', tone: T.Bad }, { label: 'Who can visit', value: 'Only Anna', tone: T.Bad }] },
        { name: 'Connect', scene: P.Connect, actor: A.Them, sign: S.Closed, title: 'She connects her GitHub project.', body: 'One sign-in with GitHub, then she picks “flower-reservations” from her list. No settings, no hosting words.', footnote: 'We add the files it needs. We never edit her code without asking.', lines: [{ label: 'GitHub', value: 'Connected', tone: T.Good }, { label: 'Project', value: 'flower-reservations', tone: T.Plain }] },
        { name: 'Discover', scene: P.Read, actor: A.Us, sign: S.Closed, title: 'We find everything her app needs.', body: 'We read the project and say, in plain words, what is in it and what it needs to run for real.', footnote: 'Here’s what we found. Nobody had to name these parts.', lines: [{ label: 'The page customers see', value: 'Found', tone: T.Good }, { label: 'The part that takes reservations', value: 'Found', tone: T.Good }, { label: 'A place for flowers and bookings', value: 'Needed', tone: T.Waiting }, { label: 'A place for the photos', value: 'Needed', tone: T.Waiting }] },
        { name: 'Prepare', scene: P.WireUp, actor: A.Us, sign: S.Ready, title: 'We set up and connect what’s missing.', body: 'The database and the photo storage are created and wired in. We ask Anna the one thing only she knows: where new reservations should be emailed.', footnote: 'The whole form: one question.', lines: [{ label: 'Database', value: 'Created, connected', tone: T.Good }, { label: 'Photo storage', value: 'Created, connected', tone: T.Good }, { label: 'Email for reservations', value: 'Anna typed it', tone: T.Good }] },
        { name: 'Approve', scene: P.Approve, actor: A.Them, sign: S.Ready, title: 'Anna reviews the changes.', body: 'Two small setup files go to her project as a pull request. She reads what each one is for and approves it on GitHub.', footnote: 'Nothing is pushed behind her back.', lines: [{ label: 'Setup files', value: '2, as a pull request', tone: T.Plain }, { label: 'Anna’s answer', value: 'Approved', tone: T.Good }] },
        { name: 'Open', scene: P.Open, actor: A.Us, sign: S.Open, title: 'Her customers can now reserve flowers.', body: 'We build it, open the real pages and only then turn the sign. Anna shares one link instead of answering fifty messages.', footnote: 'The door works. Go on in.', lines: [{ label: 'Address', value: 'annasflowers.deployat.com', tone: T.Plain }, { label: 'Flower list', value: 'Loads', tone: T.Good }, { label: 'Padlock', value: 'On', tone: T.Good }] },
        { name: 'Monitor', scene: P.Watch, actor: A.Us, sign: S.Open, title: 'We check on her shop every hour.', body: 'Every hour, Friday rush included, we look in: does it load, are its settings all there, is the padlock fine. She hears from us only when something changes.', footnote: 'Couldn’t check is never reported as broken.', lines: [{ label: '20:00', value: 'All good', tone: T.Good }, { label: '19:00', value: 'All good', tone: T.Good }, { label: '18:00', value: 'Couldn’t check photos', tone: T.Neutral }] },
        { name: 'Recover', scene: P.Recover, actor: A.Us, sign: S.Open, title: 'An update fails. Her shop stays open.', body: 'Anna’s new “choose a pickup time” version didn’t build. Customers keep reserving on last week’s version while we offer to write the fix.', footnote: 'One email, one button: write the fix for me.', lines: [{ label: 'What customers see', value: 'Last week’s version', tone: T.Good }, { label: 'New version', value: 'Needs a fix', tone: T.Bad }] }
      ]
    },
    watch: {
      title: 'We check on it every hour. Fridays too.',
      body: 'Does it load? Are the settings it needs all there? Is the padlock valid? If anything changes, Anna gets one email in plain words, not a dashboard to decode.',
      logTitle: 'Friday’s logbook',
      entries: [
        { time: '20:00', text: 'Flower list loads. Padlock valid.' },
        { time: '19:00', text: 'All good, in the busiest hour of the week.' },
        { time: '18:00', text: 'Couldn’t reach the flower photos to check them. Everything else looked fine.' },
        { time: '17:00', text: 'All good.' }
      ]
    },
    recover: {
      kicker: 'When an update goes wrong',
      title: 'Her shop stays open.',
      body: 'Anna asked AI to let customers choose a pickup time. The new version didn’t build. Her customers never noticed: they kept reserving on the version from before.',
      noteBadge: 'Needs you, when you have a minute',
      noteTitle: '“Choose a pickup time” didn’t make it up.',
      noteBody: 'Customers still see last week’s version, and they can still reserve. The change has a mistake in it, so we can write the fix for you to approve.'
    },
    places: storyPlaces('annasflowers.deployat.com', 'annasflowers.com'),
    closing: 'Your app is ready. Your customers are waiting.',
    footnote: 'Anna and her farm are an example story.'
  },

  [LandingStoryId.VibeCoder]: {
    id: LandingStoryId.VibeCoder,
    label: 'Jade’s flat app',
    audience: 'You vibe-coded it',
    hero: {
      sticker: 'For apps your AI wrote',
      headline: { before: 'It works on localhost. Let’s ', accent: 'open', after: ' it.' },
      body: 'Your AI wrote the app. We do the part it skipped: a real address, a real database, your settings off your laptop, and a check every hour once people use it.',
      signTop: 'Come on in, we’re',
      signAddress: 'flatrota.deployat.com',
      cta: 'Open my app'
    },
    intro: {
      kicker: 'Meet Jade',
      title: 'She’s a designer. Last month she vibe-coded an app for her flat.',
      paragraphs: [
        'Flat Rota: chores, shared bills, receipt photos, and an AI that reads the receipts. Her flatmates loved the demo on her laptop. Then they asked for the link.'
      ],
      cards: [
        { badge: 'localhost:3000', icon: LandingIcon.Address, title: 'Its own address.', body: 'With the padlock. Share one link instead of a screen recording.' },
        { badge: 'dev.db', icon: LandingIcon.Database, title: 'A real database.', body: 'Created and connected. Nothing to sign up for, nothing to copy across.' },
        { badge: '.env', icon: LandingIcon.Key, title: 'Settings off your laptop.', body: 'Kept encrypted. The secrets we can make, we make. We ask only for keys another service gave you.' }
      ]
    },
    demo: {
      kicker: 'From localhost to open',
      title: 'Your AI wrote the app. Nobody wrote the rest.',
      appName: 'Flat Rota',
      address: 'flatrota.deployat.com',
      themLabel: 'Jade does this',
      stages: [
        { name: 'Localhost', scene: P.Laptop, actor: A.Them, sign: S.Closed, title: 'It works. On localhost:3000.', body: 'Sign-in, bills, chores, receipt photos. Everything runs, as long as her laptop is open and you’re sitting next to it.', footnote: 'Where most vibe-coded apps stop.', lines: [{ label: 'Address', value: 'localhost:3000', tone: T.Bad }, { label: 'Database', value: 'dev.db, a file', tone: T.Neutral }, { label: 'Settings', value: '.env on her laptop', tone: T.Neutral }] },
        { name: 'Push', scene: P.Connect, actor: A.Them, sign: S.Closed, title: 'Her AI already put it on GitHub.', body: 'Jade signs in to DeployAt with GitHub and picks flat-rota. No build command, no port, no framework dropdown.', footnote: 'We read the project. We don’t edit her code without asking.', lines: [{ label: 'GitHub', value: 'Connected', tone: T.Good }, { label: 'Project', value: 'flat-rota', tone: T.Plain }] },
        { name: 'Read', scene: P.Read, actor: A.Us, sign: S.Closed, title: 'We read what the AI wrote.', body: 'A Next.js app, a database it expects, an uploads folder, and the settings the code actually reads. In plain words, not a config file.', footnote: 'Here’s what we found.', lines: [{ label: 'The app itself', value: 'Next.js', tone: T.Good }, { label: 'A database', value: 'Needed', tone: T.Waiting }, { label: 'Receipt photo storage', value: 'Needed', tone: T.Waiting }, { label: 'Settings the code reads', value: '4 found', tone: T.Plain }] },
        { name: 'Wire up', scene: P.WireUp, actor: A.Us, sign: S.Ready, title: 'We create what’s missing and plug it in.', body: 'The database and storage are made and connected, and the session secret is generated. The one thing we can’t make is her OpenAI key, so that is the one thing we ask for.', footnote: 'Settings typed by hand: one.', lines: [{ label: 'Database', value: 'Created, connected', tone: T.Good }, { label: 'Photo storage', value: 'Created, connected', tone: T.Good }, { label: 'Session secret', value: 'Generated', tone: T.Good }, { label: 'OpenAI key', value: 'Jade added it', tone: T.Good }] },
        { name: 'Approve', scene: P.Approve, actor: A.Them, sign: S.Ready, title: 'Jade approves one pull request.', body: 'Two setup files, each explained in a sentence. Nothing is pushed to her main branch behind her back.', footnote: 'Merged on GitHub, like any other change.', lines: [{ label: 'Setup files', value: '2, as a pull request', tone: T.Plain }, { label: 'Jade’s answer', value: 'Merged', tone: T.Good }] },
        { name: 'Open', scene: P.Open, actor: A.Us, sign: S.Open, title: 'Her flatmates get a link.', body: 'We build it and load a real page like a visitor would, then turn the sign. The padlock is on from the first minute.', footnote: 'The door works. Go on in.', lines: [{ label: 'Loads', value: 'Yes', tone: T.Good }, { label: 'Padlock', value: 'On', tone: T.Good }] },
        { name: 'Watch', scene: P.Watch, actor: A.Us, sign: S.Open, title: 'We check on it every hour.', body: 'She keeps building; we keep looking. When her code starts reading a setting that isn’t set, she hears about it before her flatmates do.', footnote: 'Couldn’t check is never reported as broken.', lines: [{ label: '22:00', value: 'All good', tone: T.Good }, { label: '20:00', value: 'A setting is missing', tone: T.Bad }, { label: '19:00', value: 'Couldn’t check photos', tone: T.Neutral }] },
        { name: 'Recover', scene: P.Recover, actor: A.Us, sign: S.Open, title: 'Her AI breaks it. Nobody notices.', body: 'The “monthly summary” update didn’t build. Flat Rota stays on yesterday’s version while we write the fix, or hand the details to her AI.', footnote: 'The live app never went down.', lines: [{ label: 'What flatmates see', value: 'Yesterday’s version', tone: T.Good }, { label: 'New version', value: 'Didn’t build', tone: T.Bad }] }
      ]
    },
    watch: {
      title: 'We check on it every hour, so you can keep building.',
      body: 'Does it load? Is a setting your code needs missing? Is the padlock about to run out? One plain email when something changes.',
      logTitle: 'Flat Rota’s logbook',
      entries: [
        { time: '22:00', text: 'Loads. Settings all there. Padlock valid.' },
        { time: '21:00', text: 'All good.' },
        { time: '20:00', text: 'Your code reads a setting called RESEND_API_KEY that isn’t set. Emails won’t send.' },
        { time: '19:00', text: 'Couldn’t reach the receipt photos to check them. Everything else looked fine.' }
      ]
    },
    recover: {
      kicker: 'When your AI breaks it',
      title: 'Your flatmates won’t notice.',
      body: 'Jade asked for a monthly summary. The new code didn’t build. Flat Rota stayed on the version that worked, and DeployAt wrote down exactly what failed.',
      noteBadge: 'Needs you, no rush',
      noteTitle: '“Monthly summary” didn’t make it up.',
      noteBody: 'Flat Rota is still open on yesterday’s version. The new code has a mistake in it, so we can write the fix for you to approve.'
    },
    places: storyPlaces('flatrota.deployat.com', 'flatrota.app'),
    closing: 'Stop sending people screenshots of localhost.',
    footnote: 'Jade and Flat Rota are an example story.'
  },

  [LandingStoryId.Agency]: {
    id: LandingStoryId.Agency,
    label: 'Studio Ferro, a small agency',
    audience: 'You build apps for clients',
    hero: {
      sticker: 'For studios that build apps for clients',
      headline: { before: 'Hear it from us, not from your ', accent: 'client.', after: '' },
      body: 'Open every app you build for clients, on your own server or ours. We check each one every hour, so when something changes, you know first.',
      signTop: 'Every client app,',
      signAddress: 'checked every hour',
      cta: 'Bring a client app'
    },
    intro: {
      kicker: 'Meet Studio Ferro',
      title: 'Two people. Twelve client apps. Six different places they lived.',
      paragraphs: [
        'Lina and Marco build apps for local businesses: bookings for a dental practice, class sign-ups for a gym, a loyalty card for a café. Building them was the fun part. Keeping all twelve running was not.'
      ],
      cards: [
        { badge: 'Before', icon: LandingIcon.Alarm, title: 'The 7am text.', body: '“Is the booking page down?” Their client noticed first. Every time.' },
        { badge: 'Before', icon: LandingIcon.Spreadsheet, title: 'A spreadsheet of logins.', body: 'Each app on whichever host was easiest that month, each with its own dashboard.' },
        { badge: 'Before', icon: LandingIcon.Dice, title: 'Every change, a gamble.', body: 'Ship a small fix on Friday, hope nothing else broke, find out on Monday.' }
      ]
    },
    demo: {
      kicker: 'One client app, start to finish',
      title: 'A dental practice’s booking app, the DeployAt way.',
      appName: 'Kessler Dental · bookings',
      address: 'kessler.deployat.com',
      themLabel: 'Studio Ferro does this',
      clientLabel: 'The client does this',
      stages: [
        { name: 'Built', scene: P.Laptop, actor: A.Them, sign: S.Closed, title: 'Marco finishes the booking app.', body: 'Patients pick a time, get a confirmation email, and the practice sees the day’s list. It’s on GitHub, in the studio’s account.', footnote: 'The part agencies are good at.', lines: [{ label: 'Project', value: 'kessler-bookings', tone: T.Plain }, { label: 'Where it runs', value: 'Marco’s laptop', tone: T.Bad }] },
        { name: 'Connect', scene: P.Connect, actor: A.Them, sign: S.Ready, title: 'Pick it, pick the server.', body: 'Marco picks the project and says where it should run: the studio’s own Coolify server. We read what it needs and create the database.', footnote: 'No build command, no port, no dashboard tour.', lines: [{ label: 'Server', value: 'Studio Ferro’s Coolify', tone: T.Plain }, { label: 'Database', value: 'Created', tone: T.Good }, { label: 'Settings the code reads', value: 'Filled in', tone: T.Good }] },
        { name: 'Open', scene: P.Open, actor: A.Us, sign: S.Open, title: 'It opens, and we check it like a patient would.', body: 'We build it, open the booking page for real, and only then turn the sign. The padlock is on from the start.', footnote: 'Hourly checks start now. The door works: go on in.', lines: [{ label: 'Booking page', value: 'Loads', tone: T.Good }, { label: 'Padlock', value: 'On', tone: T.Good }] },
        { name: 'Preview', scene: P.Preview, actor: A.Client, sign: S.Open, title: 'The practice signs off on a preview.', body: 'For a new calendar view, Marco opens a pull request. It gets its own preview link with an empty database, so the practice can click around without touching real bookings.', footnote: 'Merge the pull request and it opens for patients.', lines: [{ label: 'Preview', value: 'New calendar view', tone: T.Plain }, { label: 'Data', value: 'Empty, never real bookings', tone: T.Good }, { label: 'Practice', value: 'Approved it', tone: T.Good }] },
        { name: 'Their name', scene: P.Name, actor: A.Us, sign: S.Open, title: 'On the practice’s own domain.', body: 'The practice already owns its name. We connect it, check it really points at the app, then turn the padlock on.', footnote: 'The client keeps their name.', lines: [{ label: 'Domain', value: 'Connected', tone: T.Good }, { label: 'Points at the app', value: 'Checked', tone: T.Good }, { label: 'Padlock', value: 'On', tone: T.Good }] },
        { name: 'Watch', scene: P.Watch, actor: A.Us, sign: S.Open, title: 'Every hour, alongside eleven others.', body: 'Kessler Dental joins the studio’s board. Lina hears about a problem before anyone at the practice does.', footnote: 'Couldn’t check is never reported as broken.', lines: [{ label: '08:00', value: 'All good', tone: T.Good }, { label: '07:00', value: 'All good', tone: T.Good }, { label: '06:00', value: 'Couldn’t check', tone: T.Neutral }] },
        { name: 'Go back', scene: P.GoBack, actor: A.Them, sign: S.Open, title: 'A Friday fix goes wrong. One click back.', body: 'A small change stops confirmation emails. Lina goes back to the version before from Activity while Marco looks at it on Monday.', footnote: 'Patients kept booking the whole time.', lines: [{ label: 'Live now', value: 'The version before', tone: T.Good }, { label: 'Friday’s change', value: 'Parked', tone: T.Waiting }] }
      ]
    },
    watch: {
      title: 'Twelve apps. One look over coffee.',
      body: 'Whatever needs you sits at the top. Then anything we couldn’t check, kept apart, because “couldn’t look” isn’t “broken”. When a check changes its mind, you get one email, not one an hour.',
      logTitle: 'This morning, 12 apps',
      entries: [
        { time: '06:02', text: 'Harbour Gym is logging errors from class sign-ups. We told Lina.' },
        { time: '06:00', text: 'Nordlicht Café’s padlock runs out in 9 days and hasn’t renewed yet.' },
        { time: '06:00', text: 'Couldn’t reach Atelier Moss’s server. That isn’t the same as down.' },
        { time: '06:00', text: '9 more apps: all open.' }
      ]
    },
    recover: {
      kicker: 'When a change goes wrong',
      title: 'Your client won’t be the one who tells you.',
      body: 'Every version that opened is kept as a release. Go back to the one before in a click, while you work out what changed.',
      noteBadge: 'Harbour Gym needs you',
      noteTitle: 'Errors from class sign-ups since 06:00.',
      noteBody: 'The site still opens. The only change before the errors started is yesterday’s “Show waiting list”. Go back to Monday’s version?'
    },
    places: storyPlaces('yourclient.deployat.com', 'your client’s own domain'),
    closing: 'Be the first to know. Every time.',
    footnote: 'Studio Ferro and its clients are an example story.'
  }
};

/** Rotation order; also the order of the "other stories" links. */
export const LANDING_STORY_ORDER: readonly TellableStory[] = [
  LandingStoryId.Maker,
  LandingStoryId.VibeCoder,
  LandingStoryId.Agency
];
