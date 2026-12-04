import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  inject,
  input,
  OnInit,
  output,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { PermissionService } from '@app/core/authorization/permission-service';
import { currencyExponent, LocaleFormat } from '@app/core/i18n/locale-format';
import { toApiError } from '@app/core/api/api-error';
import { MarketingReplySimulator } from '@app/features/customers/stock-waitlist/marketing-reply-simulator';
import { Campaign, Lifecycle, Preview, ProviderOutcome, Report, StudioApi } from './studio-api';
import { words } from './studio-words';
import { channelLabel } from './journey-words';
import { studioLabel } from './journey-labels';
import { CampaignServiceResults } from './campaign-service-results';
import { CampaignHoldoutResults } from './campaign-holdout-results';

@Component({
  selector: 'app-campaign-review',
  imports: [
    FormsModule,
    RouterLink,
    MarketingReplySimulator,
    CampaignServiceResults,
    CampaignHoldoutResults,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './campaign-review.html',
  styleUrl: './studio.scss',
})
export class CampaignReview implements OnInit {
  readonly tenant = input.required<string>();
  readonly campaign = input.required<Campaign>();
  readonly journeyName = input.required<string>();
  readonly attributionDays = input.required<number>();
  readonly stopped = input(false);
  readonly changed = output<Campaign>();
  readonly edit = output<void>();
  readonly events = output<string | null>();
  readonly back = output<void>();
  private readonly api = inject(StudioApi);
  private readonly life = inject(DestroyRef);
  protected readonly permissions = inject(PermissionService);
  protected readonly locale = inject(LocaleFormat);
  protected readonly w = words;
  protected readonly label = studioLabel;
  protected readonly channel = channelLabel;
  protected readonly audience = signal<Preview | null>(null);
  protected readonly report = signal<Report | null>(null);
  protected readonly busy = signal(false);
  protected readonly stale = signal(false);
  protected readonly message = signal('');
  protected readonly error = signal('');
  protected readonly nextGroupTime = signal('');
  private paceTimer?: ReturnType<typeof setTimeout>;
  protected peopleOffset = 0;
  protected receiptOffset = 0;
  protected outcome: ProviderOutcome = 'delivered';
  protected limit = 100;
  ngOnInit() {
    this.life.onDestroy(() => clearTimeout(this.paceTimer));
    void this.refresh();
  }
  protected async refresh() {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const current = await this.api.campaign(this.tenant(), this.campaign().id);
      await this.results(current);
      this.changed.emit(current);
      this.stale.set(false);
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  private async results(current: Campaign) {
    const [audience, report] = await Promise.all([
      this.api.preview(this.tenant(), current.id, this.peopleOffset),
      this.api.report(this.tenant(), current.id, this.receiptOffset),
    ]);
    this.audience.set(audience);
    this.report.set(report);
  }
  protected async act(action: Lifecycle | 'run' | 'reconcile') {
    if (this.busy() || this.stale() || (action === 'run' && this.nextGroupTime())) return;
    this.busy.set(true);
    this.message.set('');
    this.error.set('');
    try {
      const c = this.campaign();
      if (action === 'run') await this.api.run(this.tenant(), c, this.outcome, this.limit);
      else if (action === 'reconcile') await this.api.reconcile(this.tenant(), c);
      else {
        const changed = await this.api.action(this.tenant(), c, action);
        this.changed.emit(changed);
      }
      this.peopleOffset = 0;
      this.receiptOffset = 0;
      await this.results(c);
      this.message.set(words.reportUpdated);
    } catch (error) {
      const failure = toApiError(error);
      if (action === 'run' && failure.status === 429 && failure.code === 'marketing.bulk.paced') {
        const delay = (failure.retryAfterSeconds ?? 15) * 1000;
        if (!this.life.destroyed) {
          const nextTime = new Intl.DateTimeFormat(this.locale.language, {
            hour: 'numeric',
            minute: '2-digit',
            second: '2-digit',
            numberingSystem: 'latn',
          }).format(Date.now() + delay);
          this.nextGroupTime.set(nextTime);
          clearTimeout(this.paceTimer);
          this.paceTimer = setTimeout(() => this.nextGroupTime.set(''), delay);
        }
        return;
      }
      if (
        failure.status === 0 ||
        failure.status >= 500 ||
        failure.kind === 'conflict' ||
        failure.kind === 'stale'
      ) {
        this.stale.set(true);
        this.error.set(
          failure.status === 409 || failure.status === 412
            ? words.versionConflict
            : words.outcomeUnconfirmed,
        );
      } else this.error.set(failure.message);
    } finally {
      this.busy.set(false);
    }
  }
  protected async page(which: 'audience' | 'receipts', offset: number) {
    if (this.busy() || offset < 0) return;
    this.busy.set(true);
    this.error.set('');
    try {
      if (which === 'audience') {
        const rows = await this.api.preview(this.tenant(), this.campaign().id, offset);
        this.peopleOffset = offset;
        this.audience.set(rows);
      } else {
        const rows = await this.api.report(this.tenant(), this.campaign().id, offset);
        this.receiptOffset = offset;
        this.report.set(rows);
      }
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  protected cost(minor: number) {
    const currency = this.campaign().spec.currency;
    return this.locale.currency(minor / 10 ** currencyExponent(currency), currency);
  }
  protected net(revenue: Record<string, number>) {
    return (
      Object.entries(revenue)
        .map(([currency, value]) => this.locale.currency(value, currency))
        .join(' · ') || '—'
    );
  }
}
