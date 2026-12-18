import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ConfirmHostComponent } from '../ui/confirm/confirm-host.component';
import { ConfirmService } from '../ui/confirm/confirm.service';

describe('ConfirmDialogComponent', () => {
  let fixture: ComponentFixture<ConfirmHostComponent>;
  let confirm: ConfirmService;
  let behind: HTMLButtonElement;
  const dialog = () => (fixture.nativeElement as HTMLElement).querySelector('dialog');
  const press = (name: string) =>
    Array.from(dialog()!.querySelectorAll('button')).find(b => b.textContent!.trim() === name)!.click();

  beforeEach(() => {
    fixture = TestBed.createComponent(ConfirmHostComponent);
    confirm = TestBed.inject(ConfirmService);
    behind = document.body.appendChild(document.createElement('button'));
    behind.focus();
  });

  afterEach(() => {
    confirm.resolve(false);
    fixture.detectChanges();
    behind.remove();
  });

  function ask(): Promise<boolean> {
    const answer = confirm.ask({ title: 'Delete Bakery?', message: 'One.\nTwo.', confirmLabel: 'Delete it', destructive: true });
    fixture.detectChanges();
    return answer;
  }

  // The keyboard stayed on the page behind, so Enter pressed the same Delete again instead of answering.
  it('takes the keyboard, on the answer that changes nothing', () => {
    void ask();
    expect(dialog()!.matches(':modal')).toBeTrue();
    expect(document.activeElement!.textContent!.trim()).toBe('Cancel');
  });

  it('gives the keyboard back to what opened it', async () => {
    const answer = ask();
    press('Cancel');
    fixture.detectChanges();
    expect(await answer).toBeFalse();
    expect(dialog()).toBeNull();
    expect(document.activeElement).toBe(behind);
  });

  it('answers yes only when that button is pressed', async () => {
    const answer = ask();
    press('Delete it');
    expect(await answer).toBeTrue();
  });

  it('takes Escape as no', async () => {
    const answer = ask();
    dialog()!.dispatchEvent(new Event('cancel', { cancelable: true }));
    expect(await answer).toBeFalse();
  });

  it('takes a press beside it as no, but not letting go there after selecting its words', async () => {
    const answer = ask();
    const box = dialog()!;
    box.querySelector('p')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    box.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    expect(confirm.request()).not.toBeNull();

    box.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    box.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    expect(await answer).toBeFalse();
  });

  it('is read out with its title and every consequence', () => {
    void ask();
    const box = dialog()!;
    expect(box.querySelector('#' + box.getAttribute('aria-labelledby'))!.textContent).toBe('Delete Bakery?');
    expect(box.querySelectorAll('#' + box.getAttribute('aria-describedby') + ' p').length).toBe(2);
  });
});
