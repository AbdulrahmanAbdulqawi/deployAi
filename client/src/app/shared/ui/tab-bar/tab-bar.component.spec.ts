import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { TabBarComponent } from './tab-bar.component';

const ITEMS = ['Overview', 'Activity', 'Domains', 'Troubleshoot', 'Settings'].map((label) => ({ label, path: '/' + label.toLowerCase() }));

@Component({ standalone: true, imports: [TabBarComponent], templateUrl: './tab-bar.spec-host.html' })
class HostComponent {
  readonly items = ITEMS;
}

describe('TabBarComponent', () => {
  // On a phone the row scrolls, and the tab you were on was cut off at the edge: "T".
  it('scrolls the open tab into sight, and back again', async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', component: HostComponent }])] });
    const harness = await RouterTestingHarness.create();

    const inSight = async (path: string) => {
      await harness.navigateByUrl(path);
      await harness.fixture.whenStable();
      const row = harness.routeNativeElement!.querySelector('nav')!.getBoundingClientRect();
      const tab = harness.routeNativeElement!.querySelector('a.active')!.getBoundingClientRect();
      return tab.left >= row.left - 1 && tab.right <= row.right + 1;
    };

    expect(await inSight('/settings')).toBeTrue();
    expect(await inSight('/overview')).toBeTrue();
    expect(await inSight('/troubleshoot')).toBeTrue();
  });
});
