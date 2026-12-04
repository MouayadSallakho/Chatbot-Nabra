import {
  ChangeDetectionStrategy,
  Component,
  OnChanges,
  computed,
  inject,
  input,
  signal,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { PermissionService } from '@app/core/authorization/permission-service';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { Check } from '@app/shared/choice/choice';
import { StockAlertAction, StockAlertApi, StockAlertView } from './stock-alert-api';

const CONSENT = {
  none: $localize`:@@stockAlert.consent.none:No request recorded`,
  granted: $localize`:@@stockAlert.consent.granted:One alert requested`,
  withdrawn: $localize`:@@stockAlert.consent.withdrawn:Withdrawn`,
};
const DELIVERY = {
  none: $localize`:@@stockAlert.delivery.none:Not queued`,
  pending: $localize`:@@stockAlert.delivery.pending:Queued for simulation`,
  simulated: $localize`:@@stockAlert.delivery.simulated:Simulated locally`,
  cancelled: $localize`:@@stockAlert.delivery.cancelled:Cancelled`,
};
const REASONS = {
  purchased: $localize`:@@marketing.stock.purchased:The customer bought this size after joining the waitlist`,
  inventory_unavailable: $localize`:@@marketing.stock.feed:Current inventory could not be verified`,
  insufficient_stock: $localize`:@@marketing.stock.reduced:Current stock is insufficient for this request`,
  marketing_paused: $localize`:@@marketing.stock.paused:The team has paused marketing simulations`,
  consent_required: $localize`:@@stockAlert.reason.consentRequired:The simulation needs a request for this exact variant.`,
  withdrawn: $localize`:@@stockAlert.reason.withdrawn:The customer withdrew their request for this variant.`,
  already_simulated: $localize`:@@stockAlert.reason.alreadySimulated:The one-time alert has already been simulated.`,
  customer_merged: $localize`:@@stockAlert.reason.customerMerged:This customer record was merged. Its request cannot be used.`,
};
const EVENTS: Readonly<Record<string, string>> = {
  visitor_requested: $localize`:@@waitlist.history.requested:Requested by the customer`,
  visitor_withdrawn: $localize`:@@waitlist.history.withdrawn:Withdrawn by the customer`,
  granted: $localize`:@@stockAlert.event.granted:Request recorded`,
  withdrawn: $localize`:@@stockAlert.event.withdrawn:Request withdrawn`,
  queued: $localize`:@@stockAlert.event.queued:Local alert queued`,
  simulated: $localize`:@@stockAlert.event.simulated:Simulation completed`,
  cancelled_merged: $localize`:@@stockAlert.event.cancelledMerged:Cancelled after customer records were merged`,
};

@Component({
  selector: 'app-customer-stock-alert',
  imports: [Check],
  templateUrl: './customer-stock-alert.html',
  styleUrl: './customer-stock-alert.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [StockAlertApi],
})
export class CustomerStockAlert implements OnChanges {
  readonly tenantId = input.required<string>();
  readonly customerId = input.required<string>();
  private readonly api = inject(StockAlertApi);
  private readonly permissions = inject(PermissionService);
  protected readonly locale = inject(LocaleFormat);

  protected readonly canManage = computed(() => this.permissions.has('marketing.manage'));
  protected readonly variant = signal('');
  protected readonly confirmed = signal(false);
  protected readonly view = signal<StockAlertView | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal('');
  protected readonly consentWords = CONSENT;
  protected readonly deliveryWords = DELIVERY;
  protected readonly reasons = REASONS;
  private generation = 0;

  ngOnChanges(): void {
    this.editVariant('');
  }

  protected editVariant(value: string): void {
    this.generation++;
    this.variant.set(value);
    this.view.set(null);
    this.error.set('');
    this.confirmed.set(false);
    this.busy.set(false);
  }

  protected async run(action: 'preview' | StockAlertAction): Promise<void> {
    const tenantId = this.tenantId();
    const customerId = this.customerId();
    const variant = this.variant().trim();
    if (!tenantId || !customerId || !variant || variant.length > 64 || this.busy()) return;

    if (action !== 'preview' && (!this.canManage() || !this.view())) return;
    if (action === 'consent' && !this.confirmed()) return;

    const generation = ++this.generation;
    this.busy.set(true);
    this.error.set('');
    try {
      const current = await firstValueFrom(
        action === 'preview'
          ? this.api.preview(tenantId, customerId, variant)
          : this.api.update(tenantId, customerId, variant, action),
      );
      if (generation !== this.generation) return;
      this.view.set(current);
      this.confirmed.set(false);
    } catch (error: unknown) {
      if (generation !== this.generation) return;
      this.view.set(null);
      this.confirmed.set(false);
      this.error.set(toApiError(error).message);
    } finally {
      if (generation === this.generation) this.busy.set(false);
    }
  }

  protected eventWord(action: string): string {
    return EVENTS[action] ?? $localize`:@@stockAlert.event.other:Request updated`;
  }
}
