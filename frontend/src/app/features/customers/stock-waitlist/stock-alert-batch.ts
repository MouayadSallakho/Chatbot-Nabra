import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  inject,
  input,
  OnChanges,
  output,
  signal,
  SimpleChanges,
} from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { PermissionService } from '@app/core/authorization/permission-service';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { Pagination } from '@app/shared/pagination/pagination';
import { MarketingReplySimulator } from './marketing-reply-simulator';

interface StockBatch {
  readonly eventId: string;
  readonly variant: string;
  readonly quantity: number;
  readonly status: 'prepared' | 'completed';
  readonly preparedAt: string;
  readonly completedAt: string | null;
  readonly selectedCount: number;
  readonly simulatedCount: number;
  readonly skippedCount: number;
  readonly replayed: boolean;
  readonly page: number;
  readonly pageSize: number;
  readonly items: readonly {
    customerId: string;
    displayName: string | null;
    requestedAt: string;
    status: 'pending' | 'simulated' | 'skipped';
    reason: string | null;
  }[];
}

const SKIP_REASONS: Readonly<Record<string, string>> = {
  withdrawn: $localize`:@@stockBatch.withdrawn:Customer withdrew before the simulation ran`,
  already_simulated: $localize`:@@waitlist.why.simulated:Alert already simulated`,
  customer_merged: $localize`:@@waitlist.why.merged:Customer record merged`,
  consent_required: $localize`:@@stockBatch.noConsent:No active request for this size`,
  purchased: $localize`:@@marketing.stock.purchased:The customer bought this size after joining the waitlist`,
  inventory_unavailable: $localize`:@@marketing.stock.feed:Current inventory could not be verified`,
  insufficient_stock: $localize`:@@marketing.stock.reduced:Current stock is insufficient for this request`,
};

type BatchAction = 'prepare' | 'lookup' | 'run';

@Component({
  selector: 'app-stock-alert-batch',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Pagination, RouterLink, MarketingReplySimulator],
  templateUrl: './stock-alert-batch.html',
  styleUrl: './stock-alert-batch.scss',
})
export class StockAlertBatch implements OnChanges {
  readonly tenantId = input.required<string | null>();
  readonly variant = input.required<string>();
  readonly quantity = input.required<string>();
  readonly stockValid = input.required<boolean>();
  readonly opened = output<Pick<StockBatch, 'variant' | 'quantity' | 'status'>>();

  private readonly http = inject(HttpClient);
  private readonly permissions = inject(PermissionService);
  private readonly life = inject(DestroyRef);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  protected readonly locale = inject(LocaleFormat);
  protected readonly canManage = computed(() => this.permissions.has('marketing.manage'));
  protected readonly reference = signal('');
  protected readonly validRef = computed(() => {
    const id = this.reference().trim();
    return /^[a-zA-Z0-9._-]{1,128}$/.test(id) && id !== '.' && id !== '..';
  });
  protected readonly view = signal<StockBatch | null>(null);
  protected readonly pending = signal<BatchAction | null>(null);
  protected readonly error = signal('');
  protected readonly anonymous = $localize`:@@waitlist.customer:Customer`;
  protected readonly skipReason = (reason: string | null) =>
    SKIP_REASONS[reason ?? ''] ?? $localize`:@@stockBatch.skipped:Skipped`;
  private generation = 0;

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['tenantId']) {
      this.reset();
      const query = this.route.snapshot.queryParamMap;
      const saved = query.get('workspace') === this.tenantId() ? query.get('batch') : null;
      this.reference.set(saved ?? '');
      if (saved && this.validRef()) void this.perform('lookup');
      return;
    }
    // A saved receipt restores the fields above. User edits to a different restock
    // must clear the old receipt and supersede any outstanding response.
    const saved = this.view();
    if (
      !saved ||
      saved.variant !== this.variant().trim() ||
      String(saved.quantity) !== this.quantity().trim()
    )
      this.reset();
  }

  protected edit(value: string): void {
    this.reference.set(value);
    this.reset();
  }

  private reset(): void {
    this.generation++;
    this.pending.set(null);
    this.view.set(null);
    this.error.set('');
  }

  protected async perform(action: BatchAction, page = 1): Promise<void> {
    const tenant = this.tenantId();
    const id = this.reference().trim();
    const current = this.view();
    if (!tenant || this.pending() || !this.validRef()) return;
    if (action !== 'lookup' && !this.canManage()) return;
    if (action === 'run' && current?.status !== 'prepared') return;
    if (action === 'prepare' && !current && !this.stockValid()) return;

    const revision = ++this.generation;
    const base = `/api/tenants/${tenant}/marketing/stock-alerts/batches`;
    const url = `${base}/${encodeURIComponent(id)}`;
    this.pending.set(action);
    this.error.set('');
    try {
      let request;
      if (action === 'lookup') {
        request = this.http.get<StockBatch>(url, { params: { page } });
      } else if (action === 'run') {
        request = this.http.post<StockBatch>(url + '/run', {});
      } else {
        request = this.http.post<StockBatch>(base, {
          eventId: id,
          variant: current?.variant ?? this.variant().trim(),
          quantity: current?.quantity ?? Number(this.quantity()),
        });
      }
      const result = await firstValueFrom(request);
      if (revision !== this.generation || this.life.destroyed) return;
      this.view.set(result);
      const query = this.route.snapshot.queryParamMap;
      if (query.get('batch') !== result.eventId || query.get('workspace') !== tenant) {
        void this.router.navigate([], {
          relativeTo: this.route,
          replaceUrl: true,
          queryParamsHandling: 'merge',
          queryParams: { batch: result.eventId, workspace: tenant },
        });
      }
      this.opened.emit(result);
    } catch (failure) {
      if (revision !== this.generation || this.life.destroyed) return;
      const error = toApiError(failure);
      this.view.set(null);
      if (error.code === 'marketing.emergency.paused') {
        this.error.set(
          $localize`:@@marketing.stock.paused:The team has paused marketing simulations`,
        );
      } else if (error.kind === 'conflict') {
        this.error.set(
          $localize`:@@stockBatch.conflict:This reference was saved with different restock details. Open the saved batch to review it.`,
        );
      } else if (error.kind === 'notFound') {
        this.error.set(
          $localize`:@@stockBatch.notFound:This workspace has no batch with that reference.`,
        );
      } else if (action !== 'lookup' && (error.status === 0 || error.status >= 500)) {
        this.error.set(
          $localize`:@@stockBatch.unconfirmed:The outcome could not be confirmed. Open the saved batch with this reference to check its status.`,
        );
      } else {
        this.error.set(error.message);
      }
    } finally {
      if (revision === this.generation) this.pending.set(null);
    }
  }
}
