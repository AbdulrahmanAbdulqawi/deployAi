import { AfterViewInit, Component, ElementRef, EventEmitter, Input, OnDestroy, Output, ViewChild } from '@angular/core';
import { ButtonComponent } from '../ui/button/button.component';
import { IconComponent } from '../ui/icon/icon.component';

/**
 * Asks one question over the page. A real <dialog>, because the box it replaced was only drawn on top: the
 * keyboard stayed on the page behind it, so Enter pressed the same button again and Escape did nothing.
 * Opening it lands on Cancel, so a hurried Enter never deletes anything.
 */
@Component({
  selector: 'app-confirm-dialog',
  standalone: true,
  imports: [ButtonComponent, IconComponent],
  templateUrl: './confirm-dialog.component.html',
  styleUrl: './confirm-dialog.component.scss'
})
export class ConfirmDialogComponent implements AfterViewInit, OnDestroy {
  @Input({ required: true }) title = '';
  @Input({ required: true }) message = '';
  @Input() confirmLabel = 'Confirm';
  @Input() cancelLabel = 'Cancel';
  @Input() destructive = false;

  @Output() confirm = new EventEmitter<void>();
  @Output() cancel = new EventEmitter<void>();

  @ViewChild('dialog', { static: true }) dialog!: ElementRef<HTMLDialogElement>;

  /** Letting go outside after selecting some of the words is not a press outside. */
  pressedOutside = false;

  private readonly cameFrom = document.activeElement;

  ngAfterViewInit(): void {
    this.dialog.nativeElement.showModal();
  }

  ngOnDestroy(): void {
    if (this.cameFrom instanceof HTMLElement && this.cameFrom.isConnected) {
      this.cameFrom.focus();
    }
  }
}
