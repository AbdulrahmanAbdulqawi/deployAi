import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ProjectUpload, UploadChange } from '../../core/models/api.models';
import { ApiService } from '../../core/services/api.service';
import { FolderZipError, projectFiles, zipFolder } from '../../core/utils/folder-zip';
import { ButtonComponent } from '../ui/button/button.component';

enum UploadStage {
  Idle = 'idle',
  Packing = 'packing',
  Sending = 'sending'
}

/**
 * Sends a project to DeployAt as a zip or a whole folder, for someone whose code is not on GitHub. With
 * an `uploadId` it replaces that app's files with a newer copy, and shows the changes DeployAt proposed to
 * them, which an app on GitHub has a pull request page for.
 */
@Component({
  selector: 'app-project-upload',
  standalone: true,
  imports: [ButtonComponent],
  templateUrl: './project-upload.component.html',
  styleUrl: './project-upload.component.scss'
})
export class ProjectUploadComponent implements OnInit {
  private readonly api = inject(ApiService);

  /** The app's upload; null to upload a new project. */
  readonly uploadId = input<string | null>(null);
  readonly uploaded = output<ProjectUpload>();

  readonly available = signal(false);
  /** False until the server has said whether uploading is available, so "not available" is never a guess. */
  readonly checked = signal(false);
  readonly stage = signal(UploadStage.Idle);
  readonly error = signal<string | null>(null);
  readonly result = signal<ProjectUpload | null>(null);
  readonly changes = signal<UploadChange[]>([]);
  readonly accepting = signal<number | null>(null);
  private maxBytes = 0;

  readonly busy = computed(() => this.stage() !== UploadStage.Idle);
  readonly progress = computed(() => {
    switch (this.stage()) {
      case UploadStage.Packing:
        return 'Reading your folder…';
      case UploadStage.Sending:
        return 'Uploading your files…';
      default:
        return null;
    }
  });

  ngOnInit(): void {
    this.api.getUploadAvailability().subscribe({
      next: answer => {
        this.maxBytes = answer.maxArchiveBytes;
        this.available.set(answer.available);
        this.checked.set(true);
      },
      error: () => {
        // A new app can still come from GitHub; an app that was uploaded has no other way to change.
        if (this.uploadId()) {
          this.error.set('We could not check if you can upload right now. Reload the page to try again.');
        }
      }
    });
    this.loadChanges();
  }

  async chooseZip(event: Event): Promise<void> {
    const file = this.take(event)[0];
    if (!file) {
      return;
    }
    if (file.size > this.maxBytes) {
      this.error.set(`That zip is larger than ${Math.round(this.maxBytes / 1024 / 1024)} MB. Remove large files your app doesn't need and try again.`);
      return;
    }
    await this.send(file, file.name);
  }

  async chooseFolder(event: Event): Promise<void> {
    const files = this.take(event);
    if (files.length === 0) {
      return;
    }
    this.error.set(null);
    this.stage.set(UploadStage.Packing);
    let zip: Blob;
    try {
      zip = await zipFolder(projectFiles(files), this.maxBytes);
    } catch (error) {
      this.stage.set(UploadStage.Idle);
      this.error.set(error instanceof FolderZipError ? error.message : 'We could not read that folder. Zip it and upload the zip instead.');
      return;
    }
    await this.send(zip, files[0].webkitRelativePath.split('/')[0]);
  }

  accept(change: UploadChange): void {
    this.error.set(null);
    this.accepting.set(change.number);
    this.api.acceptUploadChange(this.uploadId()!, change.number).subscribe({
      next: () => {
        this.accepting.set(null);
        this.loadChanges();
      },
      error: (error: HttpErrorResponse) => {
        this.accepting.set(null);
        this.error.set(error.error?.error?.message ?? 'We could not add that change. Try again in a moment.');
      }
    });
  }

  private loadChanges(): void {
    const id = this.uploadId();
    if (id) {
      this.api.getUpload(id).subscribe({
        next: upload => this.changes.set(upload.openChanges),
        error: () => this.error.set('We could not read this app\'s files. Reload the page to try again.')
      });
    }
  }

  private async send(zip: Blob, name: string): Promise<void> {
    this.error.set(null);
    this.result.set(null);
    this.stage.set(UploadStage.Sending);
    try {
      const id = this.uploadId();
      const result = await firstValueFrom(id ? this.api.uploadProjectVersion(id, zip) : this.api.uploadProject(zip, name));
      this.result.set(result);
      this.uploaded.emit(result);
    } catch (error) {
      const message = error instanceof HttpErrorResponse ? error.error?.error?.message : null;
      this.error.set(message ?? 'The upload did not finish. Check your connection and try again.');
    } finally {
      this.stage.set(UploadStage.Idle);
    }
  }

  /** Takes the picked files and empties the input, so picking the same thing again still counts as a change. */
  private take(event: Event): File[] {
    const picker = event.target as HTMLInputElement;
    const files = Array.from(picker.files ?? []);
    picker.value = '';
    return files;
  }
}
