import { ComponentFixture, TestBed } from '@angular/core/testing';
import { DropdownMenuComponent } from './dropdown-menu.component';

describe('DropdownMenuComponent', () => {
  let fixture: ComponentFixture<DropdownMenuComponent>;
  let dots: HTMLButtonElement;
  const on = () => document.activeElement!.textContent!.trim();
  const key = (name: string) =>
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true }));

  beforeEach(() => {
    fixture = TestBed.createComponent(DropdownMenuComponent);
    document.body.appendChild(fixture.nativeElement);
    fixture.componentRef.setInput('ariaLabel', 'More for PostgreSQL');
    fixture.componentRef.setInput('items', [
      { id: 'restart', label: 'Restart' }, { id: 'wait', label: 'Wait', disabled: true }, { id: 'delete', label: 'Delete', destructive: true }
    ]);
    fixture.detectChanges();
    dots = fixture.nativeElement.querySelector('.dropdown__trigger');
    dots.focus();
    dots.click();
    fixture.detectChanges();
  });

  // The menu is hung at the end of the page, so from the dots the keyboard had the whole page to get through first.
  it('opens on its first choice, and the arrows go round the ones that can be picked', () => {
    expect(on()).toBe('Restart');
    key('ArrowDown');
    expect(on()).toBe('Delete');
    key('ArrowDown');
    expect(on()).toBe('Restart');
    key('ArrowUp');
    expect(on()).toBe('Delete');
  });

  it('closes on Escape and on Tab, back to the dots', () => {
    for (const name of ['Escape', 'Tab']) {
      key(name);
      fixture.detectChanges();
      expect(fixture.componentInstance.open()).toBeFalse();
      expect(document.activeElement).toBe(dots);
      dots.click();
      fixture.detectChanges();
    }
  });

  it('goes back to the dots once something is picked, so a question it opens can return there', () => {
    const picked: string[] = [];
    fixture.componentInstance.select.subscribe(id => picked.push(id));
    (document.activeElement as HTMLElement).click();
    expect(picked).toEqual(['restart']);
    expect(fixture.componentInstance.open()).toBeFalse();
    expect(document.activeElement).toBe(dots);
  });

  it('leaves the keyboard alone when Escape is meant for something else', () => {
    key('Escape');
    const other = document.body.appendChild(document.createElement('button'));
    other.focus();
    key('Escape');
    expect(document.activeElement).toBe(other);
    other.remove();
  });
});
