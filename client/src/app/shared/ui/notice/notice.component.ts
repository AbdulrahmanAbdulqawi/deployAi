import { Component, input } from '@angular/core';
import { IconComponent } from '../icon/icon.component';

/** A note pinned above a screen: something to know, and at most one thing to do about it (`noticeAction`). */
@Component({
  selector: 'app-ui-notice',
  standalone: true,
  imports: [IconComponent],
  templateUrl: './notice.component.html',
  styleUrl: './notice.component.scss'
})
export class NoticeComponent {
  readonly title = input<string>();
  /** True when something is wrong or held up; false for a thing that is only good to know. */
  readonly warning = input(true);
}
