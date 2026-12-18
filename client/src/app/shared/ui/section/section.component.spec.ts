import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { SectionComponent } from './section.component';

@Component({
  standalone: true,
  imports: [SectionComponent],
  template: `
    <app-ui-section heading="Databases" hint="Where your app keeps what it knows." icon="folder">
      <button sectionAction type="button">Check again</button>
      <p class="inside">PostgreSQL</p>
    </app-ui-section>
    <app-ui-section heading="Volumes" />
  `
})
class HostComponent {}

describe('SectionComponent', () => {
  function sections(): HTMLElement[] {
    TestBed.configureTestingModule({ imports: [HostComponent] });
    const fixture = TestBed.createComponent(HostComponent);
    fixture.detectChanges();
    return Array.from((fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('section'));
  }

  it('names each section by its own title, so a screen reader can list them', () => {
    const drawn = sections();

    expect(drawn.map(s => s.querySelector('h2')!.textContent)).toEqual(['Databases', 'Volumes']);
    expect(drawn.map(s => s.getAttribute('aria-labelledby'))).toEqual(drawn.map(s => s.querySelector('h2')!.id));
    expect(new Set(drawn.map(s => s.querySelector('h2')!.id)).size).toBe(2);
  });

  it('puts the action beside the title and everything else in the body', () => {
    const [first] = sections();

    expect(first.querySelector('.panel__action')!.textContent).toContain('Check again');
    expect(first.querySelector('.panel__body .inside')).not.toBeNull();
    expect(first.querySelector('.panel__body')!.textContent).not.toContain('Check again');
  });

  it('draws no sign and no hint when it is given none', () => {
    const [, second] = sections();

    expect(second.querySelector('.panel__sign')).toBeNull();
    expect(second.querySelector('p')).toBeNull();
  });
});
