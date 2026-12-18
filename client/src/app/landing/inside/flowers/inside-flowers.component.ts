import { Component, computed, input, output, signal } from '@angular/core';
import { LandingIcon } from '../../landing-stories';
import { LandingRoomComponent, RoomAwning, RoomPart } from '../room/landing-room.component';

interface Flower {
  name: string;
  /** Picks the petal colour in the stylesheet. */
  kind: string;
  stock: number;
  /** The angle each petal sits at. */
  petals: number[];
}

const around = (count: number): number[] => Array.from({ length: count }, (_, i) => (i * 360) / count);

const FLOWERS: Flower[] = [
  { name: 'Dahlias', kind: 'tomato', stock: 8, petals: around(8) },
  { name: 'Sunflowers', kind: 'butter', stock: 12, petals: around(12) },
  { name: 'Zinnias', kind: 'petal', stock: 6, petals: around(8) },
  { name: 'Daisies', kind: 'white', stock: 7, petals: around(10) }
];

/** Anna's example app: pick bunches, reserve them, watch the count go down. Nothing leaves the page. */
@Component({
  selector: 'app-inside-flowers',
  standalone: true,
  imports: [LandingRoomComponent],
  templateUrl: './inside-flowers.component.html',
  styleUrl: './inside-flowers.component.scss'
})
export class InsideFlowersComponent {
  readonly address = input.required<string>();
  readonly leave = output<void>();

  readonly flowers = FLOWERS;
  readonly Awning = RoomAwning;
  /** Three heads to a bunch: where each sits and how big it is. */
  readonly heads = ['translate(30 44) scale(0.8)', 'translate(90 44) scale(0.8)', 'translate(60 34) scale(1.1)'];

  readonly name = signal('');
  readonly reserved = signal(false);
  private readonly picked = signal<number[]>([1, 2, 0, 0]);
  private readonly sold = signal<number[]>([0, 0, 0, 0]);

  readonly left = computed(() =>
    FLOWERS.map((flower, i) => flower.stock - this.sold()[i] - (this.reserved() ? 0 : this.picked()[i]))
  );
  readonly basket = computed(() =>
    FLOWERS.map((flower, i) => (this.picked()[i] ? `${this.picked()[i]} × ${flower.name.toLowerCase()}` : ''))
      .filter(Boolean)
      .join(', ')
  );
  readonly thanks = computed(() => (this.name().trim() ? `Reserved, ${this.name().trim()}.` : 'Reserved.'));
  readonly parts = computed<RoomPart[]>(() => {
    const active = this.reserved();
    return [
      { icon: LandingIcon.Database, name: 'Database', doing: active ? 'Keeps the reservation' : 'Holds the flower list', active },
      { icon: LandingIcon.Photo, name: 'Photo storage', doing: 'Serves the flower photos', active: false },
      { icon: LandingIcon.Mail, name: 'Anna’s email', doing: active ? 'Tells Anna about it' : 'Waiting for a reservation', active }
    ];
  });

  leftLabel(count: number): string {
    return count < 1 ? 'None left' : count === 1 ? '1 bunch left' : `${count} bunches left`;
  }

  add(index: number): void {
    if (this.left()[index] < 1) {
      return;
    }
    // Adding after a reservation starts a fresh basket rather than changing the one already made.
    const basket = this.reserved() ? FLOWERS.map(() => 0) : this.picked();
    this.reserved.set(false);
    this.picked.set(basket.map((count, i) => (i === index ? count + 1 : count)));
  }

  submit(event: Event): void {
    event.preventDefault();
    if (this.reserved()) {
      this.reserved.set(false);
      this.picked.set(FLOWERS.map(() => 0));
      return;
    }
    if (this.basket()) {
      this.sold.update(sold => sold.map((count, i) => count + this.picked()[i]));
      this.reserved.set(true);
    }
  }
}
