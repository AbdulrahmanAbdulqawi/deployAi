import { Component } from '@angular/core';
import { ComponentFixture, TestBed, fakeAsync, tick } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ToastHostComponent } from './toast-host.component';
import { ToastService } from './toast.service';

@Component({ standalone: true, template: '' })
class PageComponent {}

describe('ToastHostComponent', () => {
  let fixture: ComponentFixture<ToastHostComponent>;
  let toast: ToastService;
  const texts = () => {
    fixture.detectChanges();
    return Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('p')).map(p => p.textContent);
  };

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [ToastHostComponent],
      providers: [provideRouter([{ path: '**', component: PageComponent }])]
    });
    fixture = TestBed.createComponent(ToastHostComponent);
    toast = TestBed.inject(ToastService);
  });

  // It went after three and a half seconds, and it was the only thing that said what had gone wrong.
  it('keeps an error until someone closes it, while good news leaves by itself', fakeAsync(() => {
    toast.success('Address copied');
    toast.error('Coolify did not answer.');
    tick(5000);
    expect(texts()).toEqual(['Address copied', 'Coolify did not answer.']);
    tick(60_000);
    expect(texts()).toEqual(['Coolify did not answer.']);

    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('[aria-label="Close this message"]')!.click();
    expect(texts()).toEqual([]);
  }));

  it('takes an error away with the page it was about, not with a change in the address behind the question mark', async () => {
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/settings?vercel=error');
    toast.error('Vercel was not connected.');
    await router.navigateByUrl('/settings');
    expect(texts()).toEqual(['Vercel was not connected.']);
    await router.navigateByUrl('/dashboard');
    expect(texts()).toEqual([]);
  });

  it('says the same thing once, however often it goes wrong', () => {
    toast.error('Publishing did not start.');
    toast.error('Publishing did not start.');
    expect(texts()).toEqual(['Publishing did not start.']);
  });

  it('waits while someone is reading', fakeAsync(() => {
    toast.success('Address copied');
    const box = (fixture.nativeElement as HTMLElement).querySelector('.toasts')!;
    box.dispatchEvent(new Event('mouseenter'));
    tick(60_000);
    expect(texts()).toEqual(['Address copied']);
    box.dispatchEvent(new Event('mouseleave'));
    tick(60_000);
    expect(texts()).toEqual([]);
  }));
});
