import { Component } from '@angular/core';
import { IconComponent, IconName } from '../icon/icon.component';
import { ToastKind, ToastService } from './toast.service';

@Component({
  selector: 'app-ui-toast-host',
  standalone: true,
  imports: [IconComponent],
  templateUrl: './toast-host.component.html',
  styleUrl: './toast-host.component.scss'
})
export class ToastHostComponent {
  readonly icons: Record<ToastKind, IconName> = {
    [ToastKind.Success]: 'check',
    [ToastKind.Error]: 'alert',
    [ToastKind.Info]: 'info'
  };

  constructor(readonly toast: ToastService) {}
}
