import { Component, EventEmitter, Input, Output, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ApiService } from '../../core/services/api.service';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { DomainAvailability, DomainSearchResult } from '../../core/models/api.models';

/** The errors this screen answers differently. Values match the API. */
enum BuyError {
  NoSeller = 'domain_registrar_not_connected',
  /** The seller did not answer, which on a purchase leaves open whether it went through. */
  Unreachable = 'dns_provider_unreachable',
}

/**
 * Finding a domain and buying it, without leaving the product.
 *
 * Two things shape this. The registrar allows one availability check every ten seconds, so search
 * runs on a deliberate action and never on a keystroke. And buying spends real money that cannot
 * be refunded, so it goes through a confirmation that states the renewal price as prominently as
 * the first-year one — the renewal is the figure people are surprised by, and a promotional first
 * year is exactly when they are least likely to look for it.
 */
@Component({
  selector: 'app-domain-buy',
  standalone: true,
  imports: [FormsModule, RouterLink, ButtonComponent],
  templateUrl: './domain-buy.component.html',
  styleUrl: './domain-buy.component.scss',
})
export class DomainBuyComponent {
  @Input({ required: true }) projectId!: string;
  @Input({ required: true }) deployTargetId!: string;

  /** Raised once a domain is bought, so the panel can show it moving through setup. */
  @Output() bought = new EventEmitter<string>();

  private readonly api = inject(ApiService);

  readonly typed = signal('');
  readonly searching = signal(false);
  readonly buying = signal(false);
  readonly result = signal<DomainSearchResult | null>(null);
  readonly error = signal<string | null>(null);
  readonly confirming = signal<DomainSearchResult | null>(null);
  readonly purchased = signal<string | null>(null);
  /** Bought, but not put on this app: the server says so by leaving out the address it would have made. */
  readonly purchasedUnattached = signal(false);
  /** No connected company sells domains, so the next step is on another page. */
  readonly needsSeller = signal(false);
  /** Nobody knows whether the money was spent. */
  readonly unsure = signal(false);

  readonly Availability = DomainAvailability;

  readonly canSearch = computed(() => this.typed().trim().length > 2 && !this.searching());

  search(): void {
    if (!this.canSearch()) {
      return;
    }

    this.searching.set(true);
    this.error.set(null);
    this.needsSeller.set(false);
    this.unsure.set(false);
    this.confirming.set(null);
    this.result.set(null);
    this.purchased.set(null);

    this.api
      .searchDomains(this.projectId, {
        name: this.typed().trim(),
        deployTargetId: this.deployTargetId,
      })
      .subscribe({
        next: (response) => {
          this.result.set(response.results[0] ?? null);
          this.searching.set(false);
        },
        error: (response) => {
          this.searching.set(false);
          this.needsSeller.set(response?.error?.error?.code === BuyError.NoSeller);
          this.error.set(response?.error?.error?.message ?? 'We could not look that name up. Try again in a moment.');
        },
      });
  }

  /** Opens the confirmation. Nothing is spent until it is accepted. */
  askToBuy(offer: DomainSearchResult): void {
    this.confirming.set(offer);
  }

  cancel(): void {
    this.confirming.set(null);
  }

  confirmBuy(): void {
    const offer = this.confirming();
    if (!offer?.quoteId || this.buying()) {
      return;
    }

    this.buying.set(true);
    this.error.set(null);

    this.api
      .purchaseDomain(this.projectId, { quoteId: offer.quoteId, agreeToTerms: true })
      .subscribe({
        next: (response) => {
          this.buying.set(false);
          this.confirming.set(null);

          if (!response.succeeded) {
            // The server's message says which of the several refusals it was — a price that moved,
            // insufficient funds, a name taken since the search.
            this.error.set(response.message);
            return;
          }

          this.result.set(null);
          this.typed.set('');
          this.purchased.set(response.hostname);
          this.purchasedUnattached.set(!response.domainId);
          this.bought.emit(response.hostname);
        },
        error: (response) => {
          this.buying.set(false);
          this.confirming.set(null);
          const code = response?.error?.error?.code;
          if (!code || code === BuyError.Unreachable) {
            // No answer is not a refusal. "Could not be completed" invited a second purchase of something
            // that may already be paid for, so the offer goes away until somebody has looked.
            this.result.set(null);
            this.unsure.set(true);
            return;
          }
          this.error.set(response.error.error.message ?? 'The domain was not bought.');
        },
      });
  }

  money(cents: number | null): string {
    return cents === null ? '' : `$${(cents / 100).toFixed(2)}`;
  }
}
