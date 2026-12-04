import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { PermissionService } from '@app/core/authorization/permission-service';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { PageHeader } from '@app/shared/page-header/page-header';
import { Pagination } from '@app/shared/pagination/pagination';
import { StockAlertBatch } from './stock-alert-batch';

interface WaitlistRow {
  readonly customerId: string;
  readonly displayName: string | null;
  readonly requestedAt: string | null;
  readonly reason: string | null;
}

interface WaitlistPreview {
  readonly variant: string;
  readonly quantity: number;
  readonly total: number;
  readonly eligibleCount: number;
  readonly excludedCount: number;
  readonly page: number;
  readonly pageSize: number;
  readonly items: readonly WaitlistRow[];
}

const REASONS: Readonly<Record<string, string>> = {
  withdrawn: $localize`:@@waitlist.why.withdrawn:Request withdrawn`,
  already_simulated: $localize`:@@waitlist.why.simulated:Alert already simulated`,
  customer_merged: $localize`:@@waitlist.why.merged:Customer record merged`,
  insufficient_stock: $localize`:@@waitlist.why.stock:Earlier requests use all available units`,
  staff_simulation: $localize`:@@waitlist.why.staff:Staff simulation only`,
  purchased: $localize`:@@marketing.stock.purchased:The customer bought this size after joining the waitlist`,
  inventory_unavailable: $localize`:@@marketing.stock.feed:Current inventory could not be verified`,
};

@Component({
  selector: 'app-stock-waitlist',
  imports: [PageHeader, Pagination, RouterLink, StockAlertBatch],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './stock-waitlist.html',
  styleUrl: './stock-waitlist.scss',
})
export class StockWaitlist {
  private readonly http = inject(HttpClient);
  private readonly permissions = inject(PermissionService);
  protected readonly workspace = inject(WorkspaceContextService);
  protected readonly anonymous = $localize`:@@waitlist.customer:Customer`;
  protected readonly locale = inject(LocaleFormat);
  protected readonly canView = computed(
    () => this.permissions.has('customers.view') && this.permissions.has('marketing.view'),
  );
  protected readonly variant = signal('');
  protected readonly quantity = signal('1');
  protected readonly valid = computed(() => {
    const qty = this.quantity().trim();
    return (
      !!this.variant().trim() &&
      this.variant().trim().length <= 64 &&
      /^\d+$/.test(qty) &&
      Number(qty) <= 2_147_483_647
    );
  });
  private readonly loaded = signal<{ tenant: string; preview: WaitlistPreview } | null>(null);
  protected readonly preview = computed(() => {
    const result = this.loaded();
    return result && result.tenant === this.workspace.tenantId() && this.canView()
      ? result.preview
      : null;
  });
  protected readonly eligible = computed(
    () => this.preview()?.items.filter((r) => r.reason === null) ?? [],
  );
  protected readonly excluded = computed(
    () => this.preview()?.items.filter((r) => r.reason !== null) ?? [],
  );
  protected readonly busy = signal(false);
  protected readonly error = signal('');
  private generation = 0;

  protected edit(field: 'variant' | 'quantity', value: string): void {
    this[field].set(value);
    this.invalidatePreview();
  }

  protected openBatch(batch: { variant: string; quantity: number; status: string }): void {
    if (
      this.variant() !== batch.variant ||
      this.quantity() !== String(batch.quantity) ||
      batch.status === 'completed'
    ) {
      this.invalidatePreview();
    }
    this.variant.set(batch.variant);
    this.quantity.set(String(batch.quantity));
  }

  private invalidatePreview(): void {
    this.generation++;
    this.loaded.set(null);
    this.error.set('');
    this.busy.set(false);
  }

  protected reason(code: string | null): string {
    if (code === 'insufficient_stock' && this.preview()?.quantity === 0) {
      return $localize`:@@waitlist.why.noStock:No units available for this size`;
    }
    return REASONS[code ?? ''] ?? $localize`:@@waitlist.why.other:Not eligible for this restock`;
  }

  protected async load(page = 1): Promise<void> {
    const tenant = this.workspace.tenantId();
    if (!tenant || !this.canView() || !this.valid() || this.busy()) return;
    const generation = ++this.generation;
    this.busy.set(true);
    this.error.set('');
    try {
      const preview = await firstValueFrom(
        this.http.get<WaitlistPreview>(`/api/tenants/${tenant}/marketing/stock-alerts/waitlist`, {
          params: { variant: this.variant().trim(), quantity: Number(this.quantity()), page },
        }),
      );
      if (generation === this.generation && tenant === this.workspace.tenantId())
        this.loaded.set({ tenant, preview });
    } catch (error) {
      if (generation === this.generation && tenant === this.workspace.tenantId()) {
        this.error.set(toApiError(error).message);
        this.loaded.set(null);
      }
    } finally {
      if (generation === this.generation) this.busy.set(false);
    }
  }
}
