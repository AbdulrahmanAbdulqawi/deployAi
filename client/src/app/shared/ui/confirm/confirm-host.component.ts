import { Component } from '@angular/core';
import { ConfirmDialogComponent } from '../../confirm-dialog/confirm-dialog.component';
import { ConfirmService } from './confirm.service';

@Component({
  selector: 'app-ui-confirm-host',
  standalone: true,
  imports: [ConfirmDialogComponent],
  templateUrl: './confirm-host.component.html'
})
export class ConfirmHostComponent {
  constructor(readonly confirm: ConfirmService) {}
}
