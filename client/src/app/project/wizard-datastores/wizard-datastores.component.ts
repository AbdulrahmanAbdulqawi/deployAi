import { Component, EventEmitter, Input, OnChanges, Output, SimpleChanges, computed, signal } from '@angular/core';
import {
  DatastoreEngine,
  DeploymentPlanDeclaredDatastore,
  RequestedDatastore
} from '../../core/models/api.models';
import { ButtonComponent } from '../../shared/ui/button/button.component';

/** The engines provisioned only on Coolify (plan 3.27), offered here and nowhere else. */
export const COOLIFY_ONLY_ENGINES: readonly DatastoreEngine[] = [
  DatastoreEngine.MySql,
  DatastoreEngine.MariaDb,
  DatastoreEngine.MongoDb
];

const ENGINE_LABELS: Record<DatastoreEngine, string> = {
  [DatastoreEngine.Postgres]: 'PostgreSQL',
  [DatastoreEngine.Redis]: 'Redis',
  [DatastoreEngine.MySql]: 'MySQL',
  [DatastoreEngine.MariaDb]: 'MariaDB',
  [DatastoreEngine.MongoDb]: 'MongoDB'
};

export function datastoreEngineLabel(engine: DatastoreEngine | string): string {
  return ENGINE_LABELS[engine as DatastoreEngine] ?? engine;
}

const declaredKey = (datastore: DeploymentPlanDeclaredDatastore): string =>
  `${datastore.sourcePath}:${datastore.name}`;

/**
 * The databases the wizard offers beside a server on Coolify (plan 3.39). A declared MySQL,
 * MariaDB or MongoDB starts ticked — the repository naming a `mysql:8` service is the app saying
 * it needs one. Declared Postgres and Redis are only acknowledged: the database-profile flow
 * (`includePostgres` / `includeRedis`) already creates them, and sending them from here too would
 * put a second Postgres beside the first.
 */
@Component({
  selector: 'app-wizard-datastores',
  standalone: true,
  imports: [ButtonComponent],
  templateUrl: './wizard-datastores.component.html',
  styleUrl: './wizard-datastores.component.scss'
})
export class WizardDatastoresComponent implements OnChanges {
  @Input() declared: DeploymentPlanDeclaredDatastore[] = [];
  /** Whether the server deploys on Coolify, the only provider that runs these engines so far. */
  @Input() coolify = false;
  @Output() readonly selectionChange = new EventEmitter<RequestedDatastore[]>();

  readonly addableEngines = COOLIFY_ONLY_ENGINES;
  readonly engineLabel = datastoreEngineLabel;

  private readonly declaredRows = signal<DeploymentPlanDeclaredDatastore[]>([]);
  private readonly unticked = signal<ReadonlySet<string>>(new Set());
  readonly added = signal<DatastoreEngine[]>([]);
  readonly isCoolify = signal(false);

  readonly selectable = computed(() =>
    this.declaredRows().filter(d => COOLIFY_ONLY_ENGINES.includes(d.engine))
  );
  readonly automatic = computed(() =>
    this.declaredRows().filter(d => d.engine === DatastoreEngine.Postgres || d.engine === DatastoreEngine.Redis)
  );

  ngOnChanges(changes: SimpleChanges): void {
    this.isCoolify.set(this.coolify);
    // A new plan starts the choice over: a tick made against another plan must not request a
    // database this one never declared. The provider flipping with the plan unchanged (the user
    // moves a server part off Coolify and back) keeps the choices; they are simply not emitted
    // while the server is off Coolify.
    if (changes['declared']) {
      this.declaredRows.set(this.declared ?? []);
      this.unticked.set(new Set());
      this.added.set([]);
    }
    this.emit();
  }

  label(datastore: DeploymentPlanDeclaredDatastore): string {
    const version = datastore.version ? ` ${datastore.version}` : '';
    return `${datastoreEngineLabel(datastore.engine)}${version} from ${datastore.sourcePath}`;
  }

  isTicked(datastore: DeploymentPlanDeclaredDatastore): boolean {
    return !this.unticked().has(declaredKey(datastore));
  }

  toggle(datastore: DeploymentPlanDeclaredDatastore, ticked: boolean): void {
    this.unticked.update(keys => {
      const next = new Set(keys);
      if (ticked) {
        next.delete(declaredKey(datastore));
      } else {
        next.add(declaredKey(datastore));
      }
      return next;
    });
    this.emit();
  }

  add(engine: string, select?: HTMLSelectElement): void {
    if (select) {
      select.value = '';
    }
    if (!COOLIFY_ONLY_ENGINES.includes(engine as DatastoreEngine)) {
      return;
    }
    this.added.update(engines => [...engines, engine as DatastoreEngine]);
    this.emit();
  }

  remove(index: number): void {
    this.added.update(engines => engines.filter((_, i) => i !== index));
    this.emit();
  }

  private emit(): void {
    if (!this.isCoolify()) {
      this.selectionChange.emit([]);
      return;
    }
    const declared: RequestedDatastore[] = this.selectable()
      .filter(d => this.isTicked(d))
      .map(d => ({
        engine: d.engine,
        name: d.name,
        ...(d.version ? { version: d.version } : {}),
        declaredIn: d.sourcePath
      }));
    // No version: Coolify's default image tag is used, and the screen says so.
    const added: RequestedDatastore[] = this.added().map(engine => ({ engine }));
    this.selectionChange.emit([...declared, ...added]);
  }
}
