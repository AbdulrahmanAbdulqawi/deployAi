import { Component, ElementRef, OnInit, computed, effect, inject, signal, untracked, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { catchError, forkJoin, of } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import {
  EnvVariable,
  MissingConfigurationItem,
  ProjectServiceView,
  UnreadableEnvTarget
} from '../../../../core/models/api.models';
import { partName } from '../../../../core/utils/part-name';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from '../../project-workspace-context.service';

interface NeededSetting {
  name: string;
  isSecret: boolean;
  reason: string;
}

interface SettingsGroup {
  id: string;
  name: string;
  items: EnvVariable[];
}

/** Names that nearly always hold something private, for when nothing in the code says. */
const SecretName = /(KEY|SECRET|PASSWORD|TOKEN|CREDENTIAL|PWD)/i;

/** A setting DeployAt stores that no part reported back. */
const Unplaced = 'unplaced';

/**
 * The values an app runs with: the ones it needs and does not have, then every one it has. This is the
 * only place they are edited. Each part used to have a second editor for the same values in its menu,
 * which deleted one at a single press.
 */
@Component({
  selector: 'app-project-values-panel',
  standalone: true,
  imports: [FormsModule, ButtonComponent, SectionComponent],
  templateUrl: './project-values-panel.component.html',
  styleUrl: './project-values-panel.component.scss'
})
export class ProjectValuesPanelComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly toast = inject(ToastService);
  private readonly confirm = inject(ConfirmService);
  readonly context = inject(ProjectWorkspaceContext);

  private readonly newValueInput = viewChild<ElementRef<HTMLInputElement>>('newValueInput');

  readonly LoadState = LoadState;

  readonly variables = signal<EnvVariable[]>([]);
  readonly state = signal(LoadState.Loading);
  readonly unreadable = signal<UnreadableEnvTarget[]>([]);
  readonly revealed = signal<Record<string, boolean>>({});
  /** The row being written, or the name being added. */
  readonly savingKey = signal<string | null>(null);
  /** Something was changed here that the running app has not been given yet. */
  readonly waitsForPublish = signal(false);
  drafts: Record<string, string> = {};

  newKey = '';
  newValue = '';
  newSecret = false;
  newTargetId = '';

  readonly missing = signal<MissingConfigurationItem[]>([]);
  readonly missingOn = signal<string | null>(null);
  readonly missingUnreadable = signal<string | null>(null);
  readonly checkingMissing = signal(false);
  /** Looked, and the app named nothing. Saying nothing at all looked like a button that does not work. */
  readonly nothingMissing = signal(false);

  /**
   * Settings the server needs and does not have, by name: what its code reads with no default, and what
   * it said it lacked when it stopped. A Go test app's ADMIN_EMAIL and ADMIN_PASSWORD were known to DeployAt
   * both ways, yet the user had to type each name before its value (2026-12-15).
   */
  readonly needed = signal<NeededSetting[]>([]);
  readonly savingNeeded = signal(false);
  neededValues: Record<string, string> = {};

  readonly parts = computed<ProjectServiceView[]>(() => this.context.services()?.applicationServices ?? []);

  readonly groups = computed<SettingsGroup[]>(() => {
    const groups = new Map<string, SettingsGroup>();
    for (const item of this.variables()) {
      const id = item.targetId ?? Unplaced;
      const group = groups.get(id) ?? {
        id,
        name: item.targetRole ? partName(item.targetRole, '') : 'Not on any part',
        items: []
      };
      group.items.push(item);
      groups.set(id, group);
    }
    return [...groups.values()];
  });

  private get projectId(): string {
    return this.context.projectId() ?? '';
  }

  constructor() {
    effect(
      () => {
        const ready = this.parts().length > 0 && this.context.project();
        untracked(() => {
          if (ready) {
            this.newTargetId ||= (this.parts().find((part) => part.role === 'server') ?? this.parts()[0]).id;
            this.loadNeeded();
          }
        });
      },
      { allowSignalWrites: true }
    );
  }

  ngOnInit(): void {
    this.load();
  }

  partLabel(part: ProjectServiceView): string {
    return partName(part.role, part.providerName);
  }

  roleLabel(role: string): string {
    return partName(role, '').toLowerCase();
  }

  rowId(item: EnvVariable): string {
    return `${item.targetId ?? Unplaced}:${item.key}`;
  }

  changed(item: EnvVariable): boolean {
    return (this.drafts[this.rowId(item)] ?? '') !== item.value;
  }

  isRevealed(item: EnvVariable): boolean {
    return this.revealed()[this.rowId(item)] ?? false;
  }

  toggleReveal(item: EnvVariable): void {
    this.revealed.update((state) => ({ ...state, [this.rowId(item)]: !state[this.rowId(item)] }));
  }

  load(): void {
    if (this.state() === LoadState.Failed) {
      this.state.set(LoadState.Loading);
    }
    this.api.getEnvironment(this.projectId).subscribe({
      next: (response) => {
        // Saving one value reads them all again; what was typed in another and not saved stays typed.
        const typed = new Map(
          this.variables()
            .filter((item) => this.changed(item))
            .map((item) => [this.rowId(item), this.drafts[this.rowId(item)]])
        );
        this.drafts = Object.fromEntries(
          response.variables.map((item) => [this.rowId(item), typed.get(this.rowId(item)) ?? item.value])
        );
        this.variables.set(response.variables);
        this.unreadable.set(response.unreadable ?? []);
        this.state.set(LoadState.Ready);
      },
      error: () => {
        if (this.state() === LoadState.Ready) {
          this.toast.error('That worked, but we could not read the list again. Reload the page to see it.');
        } else {
          this.state.set(LoadState.Failed);
        }
      }
    });
  }

  save(item: EnvVariable): void {
    const value = this.drafts[this.rowId(item)] ?? '';
    if (!value || value === item.value) {
      return;
    }

    this.savingKey.set(this.rowId(item));
    this.api
      .setComposeEnvironment(this.projectId, [{ key: item.key, value, isSecret: item.isSecret }], item.targetId ?? undefined)
      .subscribe({
        next: () => {
          this.variables.update((list) => list.map((other) => (other === item ? { ...item, value } : other)));
          this.written(`${item.key} saved.`);
        },
        error: (err) => this.refused(err, `We could not save ${item.key}.`)
      });
  }

  add(): void {
    const key = this.newKey.trim();
    if (!key || !this.newValue) {
      return;
    }

    this.savingKey.set(key);
    this.api
      .setComposeEnvironment(
        this.projectId,
        [{ key, value: this.newValue, isSecret: this.newSecret }],
        this.newTargetId || undefined
      )
      .subscribe({
        next: () => {
          this.newKey = '';
          this.newValue = '';
          this.newSecret = false;
          this.written(`${key} added.`);
        },
        error: (err) => this.refused(err, `We could not add ${key}.`)
      });
  }

  async remove(item: EnvVariable): Promise<void> {
    const sure = await this.confirm.ask({
      title: `Delete ${item.key}?`,
      message:
        `The value is gone for good, so copy it first if you may need it again. Your ` +
        `${item.targetRole ? this.roleLabel(item.targetRole) : 'app'} stops getting it the next time you publish.`,
      confirmLabel: 'Delete it',
      cancelLabel: 'Keep it',
      destructive: true
    });
    if (!sure) {
      return;
    }

    this.savingKey.set(this.rowId(item));
    this.api.deleteEnvironmentVariable(this.projectId, item.key, item.targetId ?? undefined).subscribe({
      next: () => this.written(`${item.key} deleted.`),
      error: (err) => this.refused(err, `We could not delete ${item.key}.`)
    });
  }

  private written(message: string): void {
    this.savingKey.set(null);
    this.waitsForPublish.set(true);
    this.toast.success(message);
    this.load();
  }

  private refused(err: { error?: { error?: { message?: string } } }, otherwise: string): void {
    this.savingKey.set(null);
    this.toast.error(err?.error?.error?.message ?? otherwise);
  }

  publish(): void {
    this.waitsForPublish.set(false);
    this.context.publish();
  }

  /** A password typed as plain text stays on screen, so a name that sounds private starts out hidden. */
  nameTyped(name: string): void {
    this.newKey = name;
    if (SecretName.test(name)) {
      this.newSecret = true;
    }
  }

  makeUpValue(): void {
    const key = this.newKey.trim();
    if (!key) {
      return;
    }
    this.api.generateEnvValue(this.projectId, key).subscribe({
      next: ({ value }) => {
        this.newValue = value;
        this.newSecret = true;
      },
      error: (err) => this.refused(err, 'We could not make up a value. Try again in a moment.')
    });
  }

  download(): void {
    this.api.exportEnvironment(this.projectId).subscribe({
      next: (blob) => {
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = `${this.context.project()?.name || 'settings'}.env`;
        link.click();
        URL.revokeObjectURL(url);
      },
      error: (err) => this.refused(err, 'We could not make the file. Try again in a moment.')
    });
  }

  /**
   * Asks the running app what it lacks. Repository scanning reads a fixed set of files at a repo's
   * root, so an app whose configuration lives deeper produces nothing to ask for — and then says
   * exactly what it needed in its own startup output. This reads that.
   */
  checkMissing(): void {
    const part = this.parts().find((candidate) => candidate.role === 'server') ?? this.parts()[0];
    if (!part) {
      return;
    }

    const unreadable = "its messages could not be read.";
    this.checkingMissing.set(true);
    this.nothingMissing.set(false);
    this.missingUnreadable.set(null);
    this.missingOn.set(this.partLabel(part));
    this.api.getMissingConfiguration(this.projectId, part.id).subscribe({
      next: (response) => {
        const missing = response.missing ?? [];
        this.checkingMissing.set(false);
        this.missing.set(missing);
        this.missingUnreadable.set(response.readable ? null : (response.message ?? unreadable));
        this.nothingMissing.set(response.readable && missing.length === 0);
      },
      error: (err) => {
        this.checkingMissing.set(false);
        this.missing.set([]);
        this.missingUnreadable.set(err?.error?.error?.message ?? unreadable);
      }
    });
  }

  /** Puts the name in the form below and the cursor in what is left to type. */
  fillIn(item: MissingConfigurationItem): void {
    this.newKey = item.kind === 'section' ? `${item.name}__` : item.name;
    this.newValue = item.suggestedValue;
    this.newSecret = true;
    this.newValueInput()?.nativeElement.focus();
  }

  private neededOn(): ProjectServiceView | null {
    // The service the API names as owning the app's data: a server, or a website that renders on one
    // (the Next.js test app stopped for SESSION_SECRET and nothing here asked for it, 2026-12-15).
    return this.parts().find((part) => part.ownsData) ?? this.parts().find((part) => part.role === 'server') ?? null;
  }

  /** Reads what the server needs and what it has; quiet when either cannot be read -- a guess would ask for set values. */
  private loadNeeded(): void {
    const part = this.neededOn();
    const project = this.context.project();
    if (!part || !project) {
      return;
    }

    const [owner, repo] = project.githubRepoFullName.split('/');
    forkJoin({
      missing: this.api.getMissingConfiguration(this.projectId, part.id).pipe(catchError(() => of(null))),
      env: this.api.listProjectEnvVars(part.credentialId, part.providerProjectId).pipe(catchError(() => of(null))),
      schema:
        owner && repo
          ? this.api
              .getEnvSchema(owner, repo, project.defaultBranch, part.serviceDirectory ?? part.rootDirectory ?? undefined)
              .pipe(catchError(() => of(null)))
          : of(null)
    }).subscribe(({ missing, env, schema }) => {
      if (!env) {
        return;
      }

      const set = new Set(env.envVars.map((variable) => variable.key));
      const secretByName = new Map((schema?.vars ?? []).map((variable) => [variable.name, variable.isSecret]));
      const needed = new Map<string, NeededSetting>();
      for (const item of missing?.missing ?? []) {
        if (item.kind !== 'section' && !set.has(item.name)) {
          needed.set(item.name, {
            name: item.name,
            isSecret: secretByName.get(item.name) ?? SecretName.test(item.name),
            reason: 'Your app stopped because this was missing.'
          });
        }
      }
      for (const variable of schema?.vars ?? []) {
        if (!variable.hasDefault && !set.has(variable.name) && !needed.has(variable.name)) {
          needed.set(variable.name, { name: variable.name, isSecret: variable.isSecret, reason: 'Your code asks for this.' });
        }
      }
      this.needed.set([...needed.values()]);
      // "Add settings" on a deploy that stopped for its settings lands here, not at the top of the page.
      if (needed.size > 0 && this.route.snapshot.fragment === 'needed-settings') {
        setTimeout(() => document.getElementById('needed-settings')?.scrollIntoView({ block: 'start' }));
      }
    });
  }

  get hasNeededValue(): boolean {
    return this.needed().some((setting) => (this.neededValues[setting.name] ?? '').trim().length > 0);
  }

  /** Writes the values typed for needed settings onto the server, then publishes so they reach the app. */
  saveNeededAndPublish(): void {
    const part = this.neededOn();
    const variables = this.needed()
      .map((setting) => ({
        key: setting.name,
        value: (this.neededValues[setting.name] ?? '').trim(),
        isSecret: setting.isSecret
      }))
      .filter((variable) => variable.value.length > 0);
    if (!part || variables.length === 0 || this.savingNeeded()) {
      return;
    }

    this.savingNeeded.set(true);
    this.api.setComposeEnvironment(this.projectId, variables, part.id).subscribe({
      next: () => {
        this.savingNeeded.set(false);
        this.neededValues = {};
        this.needed.update((list) => list.filter((setting) => !variables.some((variable) => variable.key === setting.name)));
        this.load();
        this.context.publish();
      },
      error: (err) => {
        this.savingNeeded.set(false);
        this.toast.error(err?.error?.error?.message ?? 'We could not save those settings.');
      }
    });
  }
}
