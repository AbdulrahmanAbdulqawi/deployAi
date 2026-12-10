import { ComponentFixture, TestBed, fakeAsync, flush } from '@angular/core/testing';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import {
  AppService,
  AppServiceOrigin,
  ProjectVolume,
  ProjectVolumeOrigin,
  ServiceKind
} from '../../../../core/models/api.models';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ProjectVolumesPanelComponent } from './project-volumes-panel.component';

/**
 * A project's persistent volumes (plan 3.45 over 3.42's API). A row never claims more than is true:
 * a declared volume waits for the user's OK, an agreed one is created on the next deploy, and a removed
 * one keeps its files until the removal is approved in Removals. There is no host path, anywhere.
 */
describe('ProjectVolumesPanelComponent', () => {
  let fixture: ComponentFixture<ProjectVolumesPanelComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;

  const warning =
    'A volume keeps files on one server, so deploys of this service stop it briefly and it cannot run on ' +
    'more than one machine. For uploads and other files, object storage is usually the better choice.';

  const waiting: ProjectVolume = {
    id: 'v-wait',
    serviceId: 's-api',
    serviceName: 'api',
    name: 'uploads',
    mountPath: '/app/uploads',
    origin: ProjectVolumeOrigin.Declared,
    declaredIn: 'docker-compose.yml',
    confirmed: false,
    removed: false,
    created: false
  };
  const nextDeploy: ProjectVolume = {
    id: 'v-next',
    serviceId: 's-api',
    serviceName: 'api',
    name: 'cache',
    mountPath: '/app/cache',
    origin: ProjectVolumeOrigin.User,
    confirmed: true,
    removed: false,
    created: false
  };
  const created: ProjectVolume = {
    id: 'v-made',
    serviceId: 's-worker',
    serviceName: 'worker',
    name: 'spool',
    mountPath: '/var/spool/app',
    origin: ProjectVolumeOrigin.User,
    confirmed: true,
    removed: false,
    created: true
  };
  const removing: ProjectVolume = {
    id: 'v-gone',
    serviceId: 's-worker',
    serviceName: 'worker',
    name: 'old',
    mountPath: '/data/old',
    origin: ProjectVolumeOrigin.User,
    confirmed: true,
    removed: true,
    created: true
  };

  const service = (id: string, name: string, kind: ServiceKind): AppService => ({
    id,
    name,
    kind,
    kindSetBy: 'detected',
    origin: AppServiceOrigin.Target,
    confirmed: true
  });
  const services: AppService[] = [
    service('s-api', 'api', ServiceKind.Web),
    service('s-site', 'site', ServiceKind.Static),
    service('s-worker', 'worker', ServiceKind.Worker),
    service('s-cron', 'nightly', ServiceKind.Cron),
    service('s-internal', 'internal', ServiceKind.Private)
  ];

  const el = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const text = (): string => el().textContent ?? '';
  const row = (id: string): HTMLElement | null => el().querySelector(`[data-volume-id="${id}"]`);
  const button = (scope: Element | null, label: string): HTMLButtonElement | undefined =>
    Array.from(scope?.querySelectorAll('button') ?? []).find(b => b.textContent?.trim().includes(label)) as
      | HTMLButtonElement
      | undefined;
  const count = (haystack: string, needle: string): number => haystack.split(needle).length - 1;

  function create(volumes: ProjectVolume[]): void {
    api.getProjectVolumes.and.returnValue(of({ volumes, warning }) as any);
    api.listAppServices.and.returnValue(of({ services }) as any);
    fixture = TestBed.createComponent(ProjectVolumesPanelComponent);
    fixture.detectChanges();
  }

  function openForm(): void {
    button(el(), 'Add a volume')!.click();
    fixture.detectChanges();
  }

  function type(selector: string, value: string): void {
    const input = el().querySelector(selector) as HTMLInputElement | HTMLSelectElement;
    input.value = value;
    input.dispatchEvent(new Event(input instanceof HTMLSelectElement ? 'change' : 'input'));
    fixture.detectChanges();
  }

  function submit(): void {
    (el().querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    fixture.detectChanges();
  }

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', [
      'getProjectVolumes',
      'listAppServices',
      'addProjectVolume',
      'confirmProjectVolume',
      'removeProjectVolume'
    ]);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.returnValue(Promise.resolve(true));
    await TestBed.configureTestingModule({
      imports: [ProjectVolumesPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } } }
      ]
    }).compileComponents();
  });

  it('lists each volume under its service with where it came from and what state it is in', () => {
    create([waiting, nextDeploy, created, removing]);

    expect(api.getProjectVolumes).toHaveBeenCalledWith('proj-1');
    const apiGroup = el().querySelector('[data-volume-service="s-api"]');
    const workerGroup = el().querySelector('[data-volume-service="s-worker"]');
    expect(apiGroup?.textContent).toContain('api');
    expect(apiGroup?.querySelector('[data-volume-id="v-wait"]')).not.toBeNull();
    expect(workerGroup?.querySelector('[data-volume-id="v-made"]')).not.toBeNull();

    expect(row('v-wait')!.textContent).toContain('uploads');
    expect(row('v-wait')!.textContent).toContain('/app/uploads');
    expect(row('v-wait')!.textContent).toContain('from docker-compose.yml');
    expect(row('v-wait')!.textContent).toContain('waiting for your OK');
    expect(row('v-next')!.textContent).toContain('added by you');
    expect(row('v-next')!.textContent).toContain('created on next deploy');
    expect(row('v-made')!.textContent).toContain('created');
    expect(row('v-made')!.textContent).not.toContain('next deploy');
    expect(row('v-gone')!.textContent).toContain('removal pending your approval in Removals');
  });

  it('offers Confirm only on a declared volume still waiting for the OK', () => {
    create([waiting, nextDeploy, created, removing]);

    expect(button(row('v-wait'), 'Confirm')).toBeDefined();
    expect(button(row('v-next'), 'Confirm')).toBeUndefined();
    expect(button(row('v-made'), 'Confirm')).toBeUndefined();
    expect(button(row('v-gone'), 'Confirm')).toBeUndefined();
    expect(button(row('v-gone'), 'Remove')).toBeUndefined();
  });

  it('confirms through the API and shows the volume as created on the next deploy', () => {
    create([waiting]);
    api.confirmProjectVolume.and.returnValue(of({ ...waiting, confirmed: true }) as any);

    button(row('v-wait'), 'Confirm')!.click();
    fixture.detectChanges();

    expect(api.confirmProjectVolume).toHaveBeenCalledWith('proj-1', 'v-wait');
    expect(row('v-wait')!.textContent).toContain('created on next deploy');
    expect(button(row('v-wait'), 'Confirm')).toBeUndefined();
  });

  it('offers only servers and workers to add a volume to', () => {
    create([]);
    openForm();

    const options = Array.from(el().querySelectorAll('select[name="volumeService"] option')).map(
      o => (o as HTMLOptionElement).value
    );
    expect(options).toEqual(['s-api', 's-worker', 's-internal']);
  });

  it('posts a new volume and lists it', () => {
    create([]);
    openForm();
    const added: ProjectVolume = { ...created, id: 'v-new', created: false, name: 'data', mountPath: '/app/data' };
    api.addProjectVolume.and.returnValue(of(added) as any);

    type('select[name="volumeService"]', 's-worker');
    type('input[name="volumeName"]', ' data ');
    type('input[name="volumeMountPath"]', '/app/data');
    submit();

    expect(api.addProjectVolume).toHaveBeenCalledWith('proj-1', {
      serviceId: 's-worker',
      name: 'data',
      mountPath: '/app/data'
    });
    expect(row('v-new')!.textContent).toContain('created on next deploy');
  });

  it("shows the API's 409 message verbatim when the path is taken", () => {
    create([created]);
    openForm();
    const message = 'worker already has a volume at /var/spool/app.';
    api.addProjectVolume.and.returnValue(
      throwError(
        () => new HttpErrorResponse({ status: 409, error: { error: { code: 'volume_exists', message } } })
      ) as any
    );

    type('input[name="volumeName"]', 'again');
    type('input[name="volumeMountPath"]', '/var/spool/app');
    submit();

    expect(text()).toContain(message);
  });

  it("shows the API's 400 message verbatim for a mount path it will not use", () => {
    create([]);
    openForm();
    const message = 'Mount the volume at an absolute path inside the app, such as /app/data.';
    api.addProjectVolume.and.returnValue(
      throwError(
        () => new HttpErrorResponse({ status: 400, error: { error: { code: 'invalid_mount_path', message } } })
      ) as any
    );

    type('input[name="volumeName"]', 'data');
    type('input[name="volumeMountPath"]', 'relative');
    submit();

    expect(text()).toContain(message);
  });

  it('shows the warning once, with a pointer to object storage, when a volume exists', () => {
    create([waiting, created]);

    expect(count(text(), warning)).toBe(1);
    expect(el().querySelector('[data-volume-warning]')?.textContent).toMatch(/object storage/i);
  });

  it('shows the warning when the add form is open, and not before, on an app with no volumes', () => {
    create([]);
    expect(text()).not.toContain(warning);

    openForm();
    expect(count(text(), warning)).toBe(1);
  });

  it('has no host path field anywhere', () => {
    create([waiting]);
    openForm();

    const names = Array.from(el().querySelectorAll('input, select, textarea')).map(i => i.getAttribute('name'));
    expect(names).toEqual(['volumeService', 'volumeName', 'volumeMountPath']);
    expect(text()).not.toMatch(/host path/i);
  });

  it('removes only after a confirmation that says files are deleted only after approving in Removals', fakeAsync(() => {
    create([created]);
    api.removeProjectVolume.and.returnValue(
      of({ deleted: false, volume: { ...created, removed: true }, message: 'The volume is marked for removal.' }) as any
    );

    button(row('v-made'), 'Remove')!.click();
    flush();
    fixture.detectChanges();

    expect(confirm.ask).toHaveBeenCalled();
    const message = confirm.ask.calls.mostRecent().args[0].message;
    expect(message).toMatch(/files/i);
    expect(message).toMatch(/only after/i);
    expect(message).toContain('Removals');
    expect(api.removeProjectVolume).toHaveBeenCalledWith('proj-1', 'v-made');
    expect(row('v-made')!.textContent).toContain('removal pending your approval in Removals');
  }));

  it('does not remove when the confirmation is declined', fakeAsync(() => {
    create([created]);
    confirm.ask.and.returnValue(Promise.resolve(false));

    button(row('v-made'), 'Remove')!.click();
    flush();

    expect(confirm.ask).toHaveBeenCalled();
    expect(api.removeProjectVolume).not.toHaveBeenCalled();
  }));

  it('drops a volume that was never created once it is removed', fakeAsync(() => {
    create([nextDeploy]);
    api.removeProjectVolume.and.returnValue(
      of({ deleted: true, volume: null, message: 'The volume was removed; nothing had been created yet.' }) as any
    );

    button(row('v-next'), 'Remove')!.click();
    flush();
    fixture.detectChanges();

    expect(row('v-next')).toBeNull();
  }));

  it('shows a retry line, not an empty panel, when the volumes cannot be loaded', () => {
    api.getProjectVolumes.and.returnValue(throwError(() => new HttpErrorResponse({ status: 500 })) as any);
    api.listAppServices.and.returnValue(of({ services }) as any);
    fixture = TestBed.createComponent(ProjectVolumesPanelComponent);
    fixture.detectChanges();

    expect(text()).toContain("Couldn't load this app's volumes");
    expect(button(el(), 'Try again')).toBeDefined();
    expect(button(el(), 'Add a volume')).toBeUndefined();
  });
});
