import { Component, computed, input, output, signal } from '@angular/core';
import { LandingIcon } from '../../landing-stories';
import { LandingRoomComponent, RoomAwning, RoomPart } from '../room/landing-room.component';

/** Jade's example app: tick chores off, and split a receipt three ways. Nothing leaves the page. */
@Component({
  selector: 'app-inside-rota',
  standalone: true,
  imports: [LandingRoomComponent],
  templateUrl: './inside-rota.component.html',
  styleUrl: './inside-rota.component.scss'
})
export class InsideRotaComponent {
  readonly address = input.required<string>();
  readonly leave = output<void>();

  readonly Awning = RoomAwning;
  readonly chores = signal([
    { what: 'Take the bins out', who: 'Jade', done: true },
    { what: 'Clean the bathroom', who: 'Omar', done: false },
    { what: 'Water the plants', who: 'Mina', done: false }
  ]);
  readonly split = signal(false);
  private readonly ticked = signal(false);

  /** Jade paid the €18.60, so the other two owe her a third each. */
  readonly balances = computed(() =>
    ['Jade', 'Omar', 'Mina'].map((who, i) => ({
      who,
      owes: this.split() && i > 0,
      says: !this.split() ? 'all square' : i === 0 ? 'paid it' : 'owes €6.20'
    }))
  );
  readonly parts = computed<RoomPart[]>(() => {
    const split = this.split();
    const saved = split || this.ticked();
    return [
      { icon: LandingIcon.Database, name: 'Database', doing: saved ? 'Saved for all three' : 'Holds chores and bills', active: saved },
      { icon: LandingIcon.Photo, name: 'Photo storage', doing: split ? 'Keeps the receipt photo' : 'Ready for receipts', active: split },
      { icon: LandingIcon.Key, name: 'OpenAI key', doing: split ? 'Read the total' : 'Jade added it once', active: split }
    ];
  });

  toggle(index: number): void {
    this.ticked.set(true);
    this.chores.update(chores => chores.map((chore, i) => (i === index ? { ...chore, done: !chore.done } : chore)));
  }
}
