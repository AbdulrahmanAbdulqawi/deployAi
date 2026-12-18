import { Component, EventEmitter, Input, OnChanges, Output, SimpleChanges, signal } from '@angular/core';
import { DeploymentPlanAmbiguity, DetectionAnswer, SpecOverrideDeployValue, SpecOverrideField } from '../../core/models/api.models';
import { RepoFolderPickerComponent } from '../../shared/repo-folder-picker/repo-folder-picker.component';

/** More candidates than this and the list stops being a choice; the folder picker takes over. */
export const MaxDetectionChoices = 5;

/** Fields whose answer is a folder, so "somewhere else" can be answered with the folder picker. */
const FolderFields: ReadonlySet<string> = new Set<string>([
  SpecOverrideField.Deploy,
  SpecOverrideField.BuildContext,
  SpecOverrideField.WorkingDirectory,
  SpecOverrideField.OutputDirectory
]);

/** The sentinel radio value for "somewhere else"; never a path, which cannot start with a NUL. */
const Elsewhere = '\u0000elsewhere';

/**
 * One plain question for one field detection could not decide alone.
 *
 * Detection used to settle a tie by silently taking the first candidate, so a repository with two
 * plausible apps deployed whichever sorted first and nothing on screen said there had been a choice.
 * Each candidate is now a choice; when none of them is right, or there are too many to list, the
 * repository's own folders are offered at the ref that was scanned — the same commit the candidates
 * came from, not whatever the branch points at by the time the user answers.
 */
@Component({
  selector: 'app-detection-question',
  standalone: true,
  imports: [RepoFolderPickerComponent],
  templateUrl: './detection-question.component.html',
  styleUrl: './detection-question.component.scss'
})
export class DetectionQuestionComponent implements OnChanges {
  @Input({ required: true }) ambiguity!: DeploymentPlanAmbiguity;
  @Input({ required: true }) owner!: string;
  @Input({ required: true }) repo!: string;
  @Input({ required: true }) gitRef!: string;
  /** The answer already given, if any. */
  @Input() value: string | null = null;
  /** Why the folder picked cannot be used (the question stays open), from the wizard's scan of it. */
  @Input() problem: string | null = null;
  /** Whether the wizard is still reading the folder picked. */
  @Input() checking = false;
  @Output() answered = new EventEmitter<DetectionAnswer>();

  readonly elsewhere = Elsewhere;
  readonly picking = signal(false);
  readonly selected = signal<string | null>(null);
  readonly name = `detection-question-${nextId++}`;

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['value']) {
      this.selected.set(this.value);
    }
    if (changes['ambiguity'] && this.tooManyToList()) {
      this.picking.set(true);
    }
  }

  /** Whether the answer is a folder, so the picker can offer one the candidates missed. */
  offersPicker(): boolean {
    return FolderFields.has(this.ambiguity.field);
  }

  /**
   * A server detection cannot read beside a website it can (plan item 1.43): the one candidate is
   * `deploy=false` on that server's folder, shown as "Publish the website alone", and "Somewhere else…"
   * points at the server's real folder. The classifier used to answer this shape with a plan of its
   * own; a bare "false" radio would have been no better a question.
   */
  isDeployAlone(): boolean {
    return isDeployAloneQuestion(this.ambiguity);
  }

  /** The help line: what detection could not decide, or — for the deploy-alone question — why it asks. */
  reasonText(): string {
    return this.isDeployAlone()
      ? this.ambiguity.reason.charAt(0).toUpperCase() + this.ambiguity.reason.slice(1)
      : `DeployAt couldn't tell by itself: ${this.ambiguity.reason}.`;
  }

  tooManyToList(): boolean {
    return this.offersPicker() && this.ambiguity.candidates.length > MaxDetectionChoices;
  }

  choices(): string[] {
    return this.tooManyToList() ? [] : this.ambiguity.candidates;
  }

  /** Whether the current answer is a folder the user picked rather than one of the candidates. */
  answeredElsewhere(): boolean {
    const value = this.selected();
    return value !== null && !this.ambiguity.candidates.includes(value);
  }

  prompt(): string {
    const unit = folderLabel(this.ambiguity.unitPath);
    switch (this.ambiguity.field) {
      case SpecOverrideField.Deploy:
        return this.isDeployAlone()
          ? `DeployAt can't run the app in ${unit} yet. What should it do?`
          : 'Which folder holds the app you want to publish?';
      case SpecOverrideField.Role:
        return `Is ${unit} a website or a server?`;
      case SpecOverrideField.BuildContext:
        return `Which folder should ${unit} be built from?`;
      case SpecOverrideField.WorkingDirectory:
        return `Which folder does ${unit} run from?`;
      case SpecOverrideField.OutputDirectory:
        return `Where does the build of ${unit} put the finished site?`;
      case SpecOverrideField.Port:
        return `Which port number does ${unit} use?`;
      case SpecOverrideField.Framework:
        return `Which framework does ${unit} use?`;
      case SpecOverrideField.ReleaseCommand:
        return `Which command should run before ${unit} starts?`;
      default:
        return `Which ${this.ambiguity.field} should ${unit} use?`;
    }
  }

  choiceLabel(candidate: string): string {
    if (this.isDeployAlone() && candidate === SpecOverrideDeployValue.False) {
      return 'Publish the website alone';
    }
    if (this.ambiguity.field === SpecOverrideField.Role) {
      switch (candidate.toLowerCase()) {
        case 'website':
          return 'A website';
        case 'server':
          return 'A server';
        default:
          return candidate;
      }
    }
    return this.offersPicker() ? folderLabel(candidate) : candidate;
  }

  choose(candidate: string): void {
    this.picking.set(false);
    this.selected.set(candidate);
    this.emit(candidate);
  }

  chooseElsewhere(): void {
    this.picking.set(true);
  }

  onFolderPicked(path: string): void {
    this.selected.set(path);
    this.emit(path);
  }

  private emit(value: string): void {
    this.answered.emit({ unitPath: this.ambiguity.unitPath, field: this.ambiguity.field, value });
  }
}

let nextId = 0;

/**
 * Whether `ambiguity` is the question about a server detection cannot read: a `deploy` field whose
 * only candidate is `false`. Shared with the wizard, which applies and stores its answer differently
 * from the "which folder holds the app" deploy question.
 */
export function isDeployAloneQuestion(ambiguity: Pick<DeploymentPlanAmbiguity, 'field' | 'candidates'>): boolean {
  return ambiguity.field === SpecOverrideField.Deploy &&
    ambiguity.candidates.length === 1 &&
    ambiguity.candidates[0] === SpecOverrideDeployValue.False;
}

function folderLabel(path: string): string {
  return path === '' ? 'the main folder' : path;
}
