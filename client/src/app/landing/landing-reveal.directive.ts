import { DestroyRef, Directive, ElementRef, afterNextRender, inject } from '@angular/core';
import { LandingMotion } from './landing-motion.service';

/**
 * Marks an element to rise into view the first time it scrolls on screen. The motion itself is CSS
 * (`.lp-reveal` / `.lp-reveal.is-in` in the landing stylesheet); this only adds `is-in` at the right
 * moment, once.
 *
 * Shown at once, with no motion, while the page is holding still or when the browser has no
 * IntersectionObserver: content that waits for an observer that never fires is content nobody sees.
 */
@Directive({
  selector: '[lpReveal]',
  standalone: true,
  host: { class: 'lp-reveal' }
})
export class LandingRevealDirective {
  constructor() {
    const element = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    const destroyRef = inject(DestroyRef);
    const motion = inject(LandingMotion);

    afterNextRender(() => {
      const view = element.ownerDocument.defaultView;
      if (!view || !motion.on() || typeof view.IntersectionObserver !== 'function') {
        element.classList.add('is-in');
        return;
      }

      const observer = new view.IntersectionObserver(
        entries => {
          if (entries.some(entry => entry.isIntersecting)) {
            element.classList.add('is-in');
            observer.disconnect();
          }
        },
        { threshold: 0.08, rootMargin: '0px 0px -6% 0px' }
      );
      observer.observe(element);
      destroyRef.onDestroy(() => observer.disconnect());
    });
  }
}
