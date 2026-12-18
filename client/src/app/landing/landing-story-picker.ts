import { TellableStory } from './landing-stories';

/** The slice of the Web Storage API the picker uses, so tests can hand it a fake. */
export interface StoryStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
}

/** Holds the story this browser tab is showing, so it stays put for the whole visit. */
export const SESSION_STORY_KEY = 'deployat.landing.story';

/** Holds the story shown on the previous visit, so the next visit can move on to another. */
export const LAST_STORY_KEY = 'deployat.landing.lastStory';

export interface PickStoryInput {
  /** A story named by the link (`/for/agencies`, `?story=agencies`); wins when it names a real one. */
  requested: string | null | undefined;
  session: StoryStorage | null;
  local: StoryStorage | null;
  order: readonly TellableStory[];
  /** Picks the first story for a browser that has never seen one. Math.random outside tests. */
  random: () => number;
}

export interface PickedStory {
  id: TellableStory;
  /** True when a link chose the story, which lets the page use that story's own headline. */
  pinned: boolean;
}

/**
 * Chooses which example story the landing page tells.
 *
 * 1. A link that names a story always gets it — an ad aimed at agencies must land on the agency story.
 * 2. Within one visit the story stays the same, so going back to the page never swaps it mid-read.
 * 3. A new visit moves to the next story in order rather than picking at random: random shows a
 *    returning visitor the same story twice in a row a third of the time.
 * 4. A first-ever visit starts at a random place in the order, so not every newcomer meets the
 *    same story first — otherwise which story converts best could never be told apart from which
 *    story newcomers happened to see.
 *
 * Storage can be missing or throw (private browsing, blocked cookies); every rule then degrades to
 * the next one rather than failing, and the page always gets a story.
 */
export function pickLandingStory(input: PickStoryInput): PickedStory {
  const { order } = input;
  const isKnown = (value: string | null | undefined): value is TellableStory =>
    !!value && (order as readonly string[]).includes(value);

  if (isKnown(input.requested)) {
    remember(input, input.requested);
    return { id: input.requested, pinned: true };
  }

  const current = read(input.session, SESSION_STORY_KEY);
  if (isKnown(current)) {
    return { id: current, pinned: false };
  }

  const last = read(input.local, LAST_STORY_KEY);
  const id = isKnown(last)
    ? order[(order.indexOf(last) + 1) % order.length]
    : order[Math.min(order.length - 1, Math.floor(input.random() * order.length))];

  remember(input, id);
  return { id, pinned: false };
}

function remember(input: PickStoryInput, id: TellableStory): void {
  write(input.session, SESSION_STORY_KEY, id);
  write(input.local, LAST_STORY_KEY, id);
}

function read(storage: StoryStorage | null, key: string): string | null {
  try {
    return storage?.getItem(key) ?? null;
  } catch {
    return null;
  }
}

function write(storage: StoryStorage | null, key: string, value: string): void {
  try {
    storage?.setItem(key, value);
  } catch {
    // Storage refused (quota, private mode). The story still shows; it just won't be remembered.
  }
}
