import { TestBed } from '@angular/core/testing';
import { LANDING_STORY_ORDER, LandingStoryId } from '../landing-stories';
import { LandingCharacterComponent } from './landing-character.component';

describe('LandingCharacterComponent', () => {
  function render(story: LandingStoryId, decorative = false) {
    const fixture = TestBed.createComponent(LandingCharacterComponent);
    fixture.componentRef.setInput('story', story);
    fixture.componentRef.setInput('decorative', decorative);
    fixture.detectChanges();
    return (fixture.nativeElement as HTMLElement).querySelector('svg')!;
  }

  it('draws a character for every story', () => {
    for (const story of LANDING_STORY_ORDER) {
      expect(render(story).querySelector('.c-eyes')).withContext(story).not.toBeNull();
    }
  });

  it('describes the drawing to screen readers', () => {
    const svg = render(LandingStoryId.Maker);

    expect(svg.getAttribute('role')).toBe('img');
    expect(svg.getAttribute('aria-label')).toContain('Anna');
  });

  it('is hidden from screen readers when it repeats a drawing already described', () => {
    const svg = render(LandingStoryId.Agency, true);

    expect(svg.getAttribute('aria-hidden')).toBe('true');
    expect(svg.hasAttribute('aria-label')).toBeFalse();
  });
});
