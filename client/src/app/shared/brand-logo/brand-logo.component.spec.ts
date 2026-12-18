import { TestBed } from '@angular/core/testing';
import { BrandLogoComponent } from './brand-logo.component';

describe('BrandLogoComponent', () => {
  function render(variant: 'wordmark' | 'mark') {
    const fixture = TestBed.createComponent(BrandLogoComponent);
    fixture.componentRef.setInput('variant', variant);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('writes the name as Deploy@ and says it as DeployAt', () => {
    const root = render('wordmark');

    expect(root.textContent?.trim()).toBe('Deploy@');
    expect(root.querySelector('[role="img"]')?.getAttribute('aria-label')).toBe('DeployAt');
  });

  it('keeps the badge out of the way of screen readers', () => {
    const root = render('mark');

    expect(root.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');
    expect(root.textContent?.trim()).toBe('');
  });
});
