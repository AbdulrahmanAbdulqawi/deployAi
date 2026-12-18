import { Component, computed, input } from '@angular/core';

/** The sign on the app's door: what somebody visiting its address would find. */
export enum ShopSign {
  Open = 'OPEN',
  /** Being put online for the first time. */
  Soon = 'SOON',
  Closed = 'CLOSED',
  /** Nobody could look, so the sign says neither. */
  Unknown = '?'
}

/** The app drawn as a shop. Decoration only: the words beside it say the same thing. */
@Component({
  selector: 'app-shop-front',
  standalone: true,
  templateUrl: './shop-front.component.html',
  styleUrl: './shop-front.component.scss'
})
export class ShopFrontComponent {
  readonly name = input.required<string>();
  readonly sign = input.required<ShopSign>();

  readonly open = computed(() => this.sign() === ShopSign.Open);
  readonly board = computed(() => {
    const name = this.name().trim();
    return name.length > 20 ? `${name.slice(0, 19).trim()}…` : name;
  });
  readonly slats = [84, 96, 108, 120, 132, 144, 156];
}
