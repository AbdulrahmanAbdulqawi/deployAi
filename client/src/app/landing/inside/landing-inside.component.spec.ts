import { TestBed } from '@angular/core/testing';
import { LANDING_STORIES, LandingStoryId, TellableStory } from '../landing-stories';
import { LandingInsideComponent } from './landing-inside.component';

describe('LandingInsideComponent', () => {
  function render(story: TellableStory) {
    const fixture = TestBed.createComponent(LandingInsideComponent);
    fixture.componentRef.setInput('story', LANDING_STORIES[story]);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const buttons = () => Array.from(root.querySelectorAll<HTMLButtonElement>('button'));
    const button = (label: string) =>
      buttons().find(b => (b.getAttribute('aria-label') ?? b.textContent ?? '').trim() === label)!;
    const press = (label: string) => {
      button(label).click();
      fixture.detectChanges();
    };
    /** The parts behind the counter that are lit up right now. */
    const lit = () => Array.from(root.querySelectorAll('li.is-active b')).map(b => b.textContent);
    return { fixture, root, buttons, button, press, lit, text: () => (root.textContent ?? '').replace(/\s+/g, ' ') };
  }

  describe('Anna’s flowers', () => {
    it('reserves the bunches picked, and keeps them off the shelf afterwards', () => {
      const { fixture, root, press, lit, text } = render(LandingStoryId.Maker);
      expect(text()).toContain('1 × dahlias, 2 × sunflowers.');
      expect(lit()).toEqual([]);

      press('Add a bunch of zinnias');
      const name = root.querySelector('input')!;
      name.value = '  Sam ';
      name.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      press('Reserve for Saturday');

      expect(text()).toContain('Reserved, Sam.');
      expect(text()).toContain('1 × dahlias, 2 × sunflowers, 1 × zinnias.');
      expect(lit()).toEqual(['Database', 'Anna’s email']);

      press('Add a bunch of zinnias');
      expect(text()).toContain('Your bunches1 × zinnias.');
      expect(text()).toContain('4 bunches left');
      expect(text()).toContain('10 bunches left');
      expect(lit()).toEqual([]);
    });

    it('never sells more than there are', () => {
      const { button, press, text } = render(LandingStoryId.Maker);
      for (let i = 0; i < 5; i++) {
        press('Add a bunch of zinnias');
      }
      expect(text()).toContain('1 bunch left');
      press('Add a bunch of zinnias');

      expect(text()).toContain('None left');
      expect(button('Add a bunch of zinnias').disabled).toBeTrue();
    });

    it('cannot reserve an empty basket', () => {
      const { button, press, text } = render(LandingStoryId.Maker);
      press('Reserve for Saturday');
      press('Reserve some more');

      expect(text()).toContain('Nothing yet.');
      expect(button('Reserve for Saturday').disabled).toBeTrue();
    });
  });

  describe('Jade’s flat rota', () => {
    it('ticks a chore off and on', () => {
      const { fixture, root, lit } = render(LandingStoryId.VibeCoder);
      const chore = () => root.querySelectorAll<HTMLButtonElement>('.chore')[1];
      expect(chore().getAttribute('aria-pressed')).toBe('false');

      chore().click();
      fixture.detectChanges();
      expect(chore().getAttribute('aria-pressed')).toBe('true');
      expect(lit()).toEqual(['Database']);

      chore().click();
      fixture.detectChanges();
      expect(chore().getAttribute('aria-pressed')).toBe('false');
    });

    it('splits the receipt three ways and takes it back', () => {
      const { press, lit, text } = render(LandingStoryId.VibeCoder);
      expect(text()).toContain('all square');

      press('Read this one');
      expect(text()).toContain('paid it');
      expect(text().match(/owes €6\.20/g)?.length).toBe(2);
      expect(6.2 * 3).toBeCloseTo(18.6);
      expect(lit()).toEqual(['Database', 'Photo storage', 'OpenAI key']);

      press('Take it back');
      expect(text()).not.toContain('owes €6.20');
      expect(lit()).toEqual([]);
    });
  });

  describe('Kessler Dental’s bookings', () => {
    it('books the time picked, and a new choice is a new booking', () => {
      const { press, lit, text } = render(LandingStoryId.Agency);
      press('Cleaning');
      press('14:30');
      press('Book this time');

      expect(text()).toContain('You’re booked');
      expect(text()).toContain('Tuesday, 14:30');
      expect(lit()).toEqual(['Database', 'Email setting']);

      press('Thursday');
      expect(text()).toContain('Your visit');
      expect(lit()).toEqual([]);
    });

    it('never leaves a taken time selected when the day changes', () => {
      const { root, press, button } = render(LandingStoryId.Agency);
      for (const day of ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday']) {
        press(day);
        const chosen = root.querySelector<HTMLButtonElement>('.picks--times [aria-pressed="true"]')!;
        expect(chosen).withContext(day).not.toBeNull();
        expect(chosen.disabled).withContext(day).toBeFalse();
      }
      press('Wednesday');
      expect(button('10:00').disabled).toBeTrue();
    });
  });
});
