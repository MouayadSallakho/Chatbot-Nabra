import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { HoldoutResult } from './studio-api';
import { words } from './studio-words';

@Component({
  selector: 'app-campaign-holdout-results',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './campaign-holdout-results.html',
  styleUrl: './studio.scss',
})
export class CampaignHoldoutResults {
  readonly results = input.required<HoldoutResult[]>();
  protected readonly locale = inject(LocaleFormat);
  protected readonly w = words;
  protected readonly rows = computed(() =>
    this.results().map((result) => {
      const treatment =
        result.treatmentAssigned > 0 ? result.treatmentConverted / result.treatmentAssigned : null;
      const control =
        result.controlAssigned > 0 ? result.controlConverted / result.controlAssigned : null;
      const difference = treatment != null && control != null ? (treatment - control) * 100 : null;
      return { ...result, treatment, control, difference };
    }),
  );
}
