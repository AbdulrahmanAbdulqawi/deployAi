import { Component, Input } from '@angular/core';
import { IconComponent, IconName } from '../icon/icon.component';

/** The colour behind a section's little sign. It only decorates: no colour here means a status. */
export enum SectionTone {
  Butter = 'butter',
  Mint = 'mint',
  Peach = 'peach'
}

/**
 * One block of an inside page: a white board with a title, a line saying what it is for, and what it
 * holds. Each page used to draw its own (seven copies of the same title style), which is why they
 * drifted apart from the rest of the app. The rows, chips and notes that go inside are global classes
 * in `styles/_rows.scss`, so a page needs no styles of its own for them.
 *
 * An element marked `sectionAction` sits beside the title.
 */
@Component({
  selector: 'app-ui-section',
  standalone: true,
  imports: [IconComponent],
  templateUrl: './section.component.html',
  styleUrl: './section.component.scss'
})
export class SectionComponent {
  private static count = 0;

  @Input({ required: true }) heading!: string;
  @Input() hint?: string | null;
  @Input() icon?: IconName;
  @Input() tone: SectionTone | `${SectionTone}` = SectionTone.Butter;

  readonly headingId = `section-${++SectionComponent.count}`;
}
