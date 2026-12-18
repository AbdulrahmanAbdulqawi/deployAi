import { HttpErrorResponse } from '@angular/common/http';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ProjectUpload } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { ProjectUploadComponent } from './project-upload.component';

describe('ProjectUploadComponent', () => {
  const answer: ProjectUpload = {
    id: 'u1', name: 'shop', repositoryFullName: '_uploads/u1', defaultBranch: 'main', commitSha: 'c', changed: true,
    fileCount: 2, secretFiles: ['.env'], skippedCount: 0, replacedChanges: []
  };
  let api: jasmine.SpyObj<ApiService>;

  function create(uploadId: string | null = null): ComponentFixture<ProjectUploadComponent> {
    TestBed.configureTestingModule({ imports: [ProjectUploadComponent], providers: [{ provide: ApiService, useValue: api }] });
    const fixture = TestBed.createComponent(ProjectUploadComponent);
    fixture.componentRef.setInput('uploadId', uploadId);
    fixture.detectChanges();
    return fixture;
  }

  const pick = (...files: File[]) => ({ target: { files, value: 'x' } }) as unknown as Event;
  const text = (fixture: ComponentFixture<ProjectUploadComponent>) => {
    fixture.detectChanges();
    return (fixture.nativeElement as HTMLElement).textContent!;
  };

  beforeEach(() => {
    api = jasmine.createSpyObj<ApiService>(
      'ApiService', ['getUploadAvailability', 'uploadProject', 'uploadProjectVersion', 'getUpload', 'acceptUploadChange']);
    api.getUploadAvailability.and.returnValue(of({ available: true, maxArchiveBytes: 1000 }));
    api.getUpload.and.returnValue(of({ id: 'u1', name: 'shop', updatedAt: '', openChanges: [] }));
    api.uploadProject.and.returnValue(of(answer));
    api.uploadProjectVersion.and.returnValue(of(answer));
  });

  it('offers nothing when DeployAt has no storage for uploads', () => {
    api.getUploadAvailability.and.returnValue(of({ available: false, maxArchiveBytes: 1000 }));

    expect(create().nativeElement.querySelector('button')).toBeNull();
  });

  it('sends a zip, hands on the result, and says which secrets were left out', async () => {
    const fixture = create();
    const results: ProjectUpload[] = [];
    fixture.componentInstance.uploaded.subscribe(result => results.push(result));

    await fixture.componentInstance.chooseZip(pick(new File(['zip'], 'shop.zip')));

    expect(api.uploadProject).toHaveBeenCalledOnceWith(jasmine.any(Blob), 'shop.zip');
    expect(results).toEqual([answer]);
    expect(text(fixture)).toContain('We left out .env');
  });

  it('zips a folder and names the app after it', async () => {
    const fixture = create();
    const file = Object.defineProperty(new File(['x'], 'a.js'), 'webkitRelativePath', { value: 'my-shop/a.js' });

    await fixture.componentInstance.chooseFolder(pick(file));

    expect(api.uploadProject).toHaveBeenCalledOnceWith(jasmine.any(Blob), 'my-shop');
    expect(fixture.componentInstance.busy()).toBeFalse();
  });

  it('refuses a zip over the limit without sending it', async () => {
    const fixture = create();

    await fixture.componentInstance.chooseZip(pick(new File([new Uint8Array(1001)], 'shop.zip')));

    expect(api.uploadProject).not.toHaveBeenCalled();
    expect(text(fixture)).toContain('larger than');
  });

  it('shows the reason DeployAt gave for refusing', async () => {
    api.uploadProject.and.returnValue(
      throwError(() => new HttpErrorResponse({ status: 400, error: { error: { message: 'This zip is damaged.' } } })));
    const fixture = create();

    await fixture.componentInstance.chooseZip(pick(new File(['zip'], 'shop.zip')));

    expect(text(fixture)).toContain('This zip is damaged.');
  });

  it('replaces the files of an existing app, and says when nothing changed', async () => {
    api.uploadProjectVersion.and.returnValue(of({ ...answer, changed: false, secretFiles: [] }));
    const fixture = create('u1');

    await fixture.componentInstance.chooseZip(pick(new File(['zip'], 'shop.zip')));

    expect(api.uploadProjectVersion).toHaveBeenCalledOnceWith('u1', jasmine.any(Blob));
    expect(text(fixture)).toContain('nothing changed');
  });

  it('lets the owner add a change DeployAt proposed', () => {
    api.getUpload.and.returnValues(
      of({ id: 'u1', name: 'shop', updatedAt: '', openChanges: [{ number: 3, title: 'Add worker build stages' }] }),
      of({ id: 'u1', name: 'shop', updatedAt: '', openChanges: [] }));
    api.acceptUploadChange.and.returnValue(of(undefined));
    const fixture = create('u1');
    expect(text(fixture)).toContain('Add worker build stages');

    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.upload__changes button')!.click();

    expect(api.acceptUploadChange).toHaveBeenCalledOnceWith('u1', 3);
    expect(text(fixture)).not.toContain('Add worker build stages');
  });
});
