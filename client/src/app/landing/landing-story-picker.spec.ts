import { LandingStoryId } from './landing-stories';
import {
  LAST_STORY_KEY,
  PickStoryInput,
  SESSION_STORY_KEY,
  StoryStorage,
  pickLandingStory
} from './landing-story-picker';

class MemoryStorage implements StoryStorage {
  readonly values = new Map<string, string>();
  getItem(key: string): string | null {
    return this.values.get(key) ?? null;
  }
  setItem(key: string, value: string): void {
    this.values.set(key, value);
  }
}

class BrokenStorage implements StoryStorage {
  getItem(): string | null {
    throw new Error('SecurityError: storage is disabled');
  }
  setItem(): void {
    throw new Error('QuotaExceededError');
  }
}

const ORDER = [LandingStoryId.Maker, LandingStoryId.VibeCoder, LandingStoryId.Agency] as const;

describe('pickLandingStory', () => {
  let session: MemoryStorage;
  let local: MemoryStorage;

  const pick = (overrides: Partial<PickStoryInput> = {}) =>
    pickLandingStory({ requested: null, session, local, order: ORDER, random: () => 0, ...overrides });

  beforeEach(() => {
    session = new MemoryStorage();
    local = new MemoryStorage();
  });

  it('gives a link the story it names, marked as pinned', () => {
    session.setItem(SESSION_STORY_KEY, LandingStoryId.Maker);

    expect(pick({ requested: 'agencies' })).toEqual({ id: LandingStoryId.Agency, pinned: true });
  });

  it('keeps the linked story for the rest of the visit', () => {
    pick({ requested: 'agencies' });

    expect(pick()).toEqual({ id: LandingStoryId.Agency, pinned: false });
  });

  it('ignores a link naming a story that does not exist', () => {
    expect(pick({ requested: 'florists', random: () => 0.5 })).toEqual({ id: LandingStoryId.VibeCoder, pinned: false });
  });

  it('shows the same story every time within one visit', () => {
    const first = pick({ random: () => 0.9 });

    expect(pick({ random: () => 0 }).id).toBe(first.id);
    expect(pick({ random: () => 0.5 }).id).toBe(first.id);
  });

  it('moves to the next story on the next visit', () => {
    local.setItem(LAST_STORY_KEY, LandingStoryId.Maker);

    expect(pick().id).toBe(LandingStoryId.VibeCoder);
  });

  it('never shows a returning visitor the story they saw last time', () => {
    let last = pick().id;
    for (let visit = 0; visit < 6; visit++) {
      session = new MemoryStorage(); // a new visit: new tab, same browser
      const next = pick().id;
      expect(next).not.toBe(last);
      last = next;
    }
  });

  it('wraps from the last story back to the first', () => {
    local.setItem(LAST_STORY_KEY, LandingStoryId.Agency);

    expect(pick().id).toBe(LandingStoryId.Maker);
  });

  it('starts a first-ever visit at a random place in the order', () => {
    expect(pick({ random: () => 0 }).id).toBe(LandingStoryId.Maker);
    session = new MemoryStorage();
    local = new MemoryStorage();
    expect(pick({ random: () => 0.99 }).id).toBe(LandingStoryId.Agency);
  });

  it('stays inside the list when random returns exactly 1', () => {
    expect(pick({ random: () => 1 }).id).toBe(LandingStoryId.Agency);
  });

  it('remembers the story for this visit and for the next one', () => {
    pick({ random: () => 0.5 });

    expect(session.getItem(SESSION_STORY_KEY)).toBe(LandingStoryId.VibeCoder);
    expect(local.getItem(LAST_STORY_KEY)).toBe(LandingStoryId.VibeCoder);
  });

  it('still picks a story when storage throws', () => {
    const broken = new BrokenStorage();

    expect(pickLandingStory({ requested: null, session: broken, local: broken, order: ORDER, random: () => 0.5 }))
      .toEqual({ id: LandingStoryId.VibeCoder, pinned: false });
    expect(pickLandingStory({ requested: 'agencies', session: broken, local: broken, order: ORDER, random: () => 0 }))
      .toEqual({ id: LandingStoryId.Agency, pinned: true });
  });

  it('still picks a story when there is no storage at all', () => {
    expect(pickLandingStory({ requested: null, session: null, local: null, order: ORDER, random: () => 0 }).id)
      .toBe(LandingStoryId.Maker);
  });
});
