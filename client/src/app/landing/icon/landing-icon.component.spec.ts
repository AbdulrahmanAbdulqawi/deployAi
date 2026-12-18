import { TestBed } from '@angular/core/testing';
import { LandingIcon } from '../landing-stories';
import { LandingIconComponent } from './landing-icon.component';

describe('LandingIconComponent', () => {
  it('draws every icon a card can name, hidden from screen readers', () => {
    for (const icon of Object.values(LandingIcon)) {
      const fixture = TestBed.createComponent(LandingIconComponent);
      fixture.componentRef.setInput('name', icon);
      fixture.detectChanges();
      const svg = (fixture.nativeElement as HTMLElement).querySelector('svg')!;

      expect(svg.childElementCount).withContext(icon).toBeGreaterThan(0);
      expect(svg.getAttribute('aria-hidden')).toBe('true');
    }
  });
});
