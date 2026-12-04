import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';

export type StockAlertAction = 'consent' | 'withdraw' | 'queue' | 'simulate';

export interface StockAlertView {
  readonly variant: string;
  readonly consent: 'none' | 'granted' | 'withdrawn';
  readonly delivery: 'none' | 'pending' | 'cancelled' | 'simulated';
  readonly reason:
    | 'consent_required'
    | 'withdrawn'
    | 'already_simulated'
    | 'customer_merged'
    | 'purchased'
    | 'inventory_unavailable'
    | 'insufficient_stock'
    | 'marketing_paused'
    | null;
  readonly history: readonly {
    readonly action: string;
    readonly at: string;
    readonly actorId: string | null;
    readonly evidenceVersion: string | null;
  }[];
}

@Injectable()
export class StockAlertApi {
  private readonly http = inject(HttpClient);

  preview(tenantId: string, customerId: string, variant: string) {
    return this.http.get<StockAlertView>(this.url(tenantId), { params: { customerId, variant } });
  }

  update(tenantId: string, customerId: string, variant: string, action: StockAlertAction) {
    const body =
      action === 'consent'
        ? { customerId, variant, affirmativeConsent: true }
        : { customerId, variant };
    return this.http.post<StockAlertView>(`${this.url(tenantId)}/${action}`, body);
  }

  private url(tenantId: string): string {
    return `/api/tenants/${tenantId}/marketing/stock-alerts`;
  }
}
