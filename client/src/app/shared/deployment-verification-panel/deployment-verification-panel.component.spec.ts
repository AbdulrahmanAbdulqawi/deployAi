import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { DeploymentDetail, VerificationCheckStatus } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { DeploymentVerificationPanelComponent } from './deployment-verification-panel.component';

type Target = DeploymentDetail['targets'][number];

describe('DeploymentVerificationPanelComponent', () => {
  let fixture: ComponentFixture<DeploymentVerificationPanelComponent>;
  let api: jasmine.SpyObj<ApiService>;

  const target = (providerName: string): Target => ({
    id: providerName,
    deployTargetId: providerName,
    providerName,
    status: 'success',
    deployUrl: `https://${providerName}.example.com`
  });

  async function open(targets: Target[], statuses: VerificationCheckStatus[] = []): Promise<void> {
    api = jasmine.createSpyObj<ApiService>('ApiService', ['verifyDeployment']);
    api.verifyDeployment.and.returnValue(
      of({
        deploymentId: 'd1',
        success: true,
        completedAt: '2026-12-18T09:00:00Z',
        checks: statuses.map((status, i) => ({
          id: `c${i}`,
          target: 'website',
          label: `Check ${i}`,
          status,
          message: '',
          canRequestClaudeFix: false,
          referencedFiles: []
        }))
      }) as unknown as ReturnType<ApiService['verifyDeployment']>
    );
    await TestBed.configureTestingModule({
      imports: [DeploymentVerificationPanelComponent],
      providers: [{ provide: ApiService, useValue: api }]
    }).compileComponents();
    fixture = TestBed.createComponent(DeploymentVerificationPanelComponent);
    fixture.componentRef.setInput('deploymentId', 'd1');
    fixture.componentRef.setInput('deploymentComplete', true);
    fixture.componentRef.setInput('targets', targets);
    fixture.detectChanges();
  }

  // Angular refused the effect that did this (NG0600), so the page threw on every app with one part.
  it('checks the one part an app has, without the page failing', async () => {
    await open([target('vercel')]);

    expect(fixture.componentInstance.verificationScope()).toBe('website');
  });

  it('keeps what the user picked to check', async () => {
    await open([target('vercel'), target('railway')]);
    expect(fixture.componentInstance.verificationScope()).toBe('both');

    fixture.componentInstance.setScope('server');
    fixture.componentInstance.runChecks();

    expect(api.verifyDeployment).toHaveBeenCalledWith('d1', 'server');
  });

  it('counts a check that could not run, apart from the ones that passed', async () => {
    await open([target('vercel')], ['passed', 'inconclusive']);
    fixture.componentInstance.runChecks();
    fixture.detectChanges();

    const text = (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');
    expect(text).toContain('1 passed');
    expect(text).toContain('1 could not be checked');
    expect(text).not.toContain('All checks passed');
  });
});
