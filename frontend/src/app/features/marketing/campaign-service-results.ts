import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { CampaignServiceMetrics } from './studio-api';

@Component({
  selector: 'app-campaign-service-results',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './campaign-service-results.html',
  styleUrl: './studio.scss',
})
export class CampaignServiceResults {
  readonly service = input<CampaignServiceMetrics | null | undefined>();
  protected readonly locale = inject(LocaleFormat);
  protected readonly rates = computed(() => {
    const service = this.service();
    return [
      {
        key: 'delivered',
        title: $localize`:@@studio.service.delivery:Delivery rate`,
        count: service?.deliveredPeople,
        base: service?.attemptedPeople,
      },
      {
        key: 'replied',
        title: $localize`:@@studio.service.reply:Customer reply rate`,
        count: service?.repliedPeople,
        base: service?.deliveredPeople,
      },
      {
        key: 'withdrawn',
        title: $localize`:@@studio.service.withdrawal:Withdrawal rate`,
        count: service?.withdrawnPeople,
        base: service?.deliveredPeople,
      },
      {
        key: 'complaints',
        title: $localize`:@@studio.service.complaints:Complaint rate`,
        count: service?.complaintPeople,
        base: service?.deliveredPeople,
      },
    ];
  });
  protected readonly firstReply = computed(() => {
    const service = this.service();
    if (!service?.staffReplySamples || service.averageFirstStaffReplySeconds == null) return '—';
    const seconds = service.averageFirstStaffReplySeconds;
    const unit = seconds < 60 ? 'second' : seconds < 3600 ? 'minute' : 'hour';
    const divisor = unit === 'second' ? 1 : unit === 'minute' ? 60 : 3600;
    return this.locale.number(seconds / divisor, {
      style: 'unit',
      unit,
      unitDisplay: 'long',
      maximumFractionDigits: 1,
    });
  });
}
