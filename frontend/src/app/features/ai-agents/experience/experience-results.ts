import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { LocalNumberPipe } from '@app/core/i18n/locale-pipes';
import { ExperienceMetric, modeNames } from './experience-settings';

const groupings = [
  {
    label: $localize`:@@experience.comparison:Website comparison`,
    modes: [
      ['compare-instant', modeNames.instant],
      ['compare-paced', modeNames.paced],
      ['compare-natural', modeNames.natural],
    ],
  },
  {
    label: $localize`:@@experience.regular:Replies outside comparisons`,
    modes: [
      ['instant', modeNames.instant],
      ['natural', modeNames.natural],
      ['detailed', modeNames.detailed],
      ['custom', modeNames.custom],
    ],
  },
] as const;

@Component({
  selector: 'app-experience-results',
  imports: [LocalNumberPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './experience-results.html',
  styleUrl: './experience-results.scss',
})
export class ExperienceResults {
  readonly metrics = input.required<readonly ExperienceMetric[]>();
  readonly refreshDisabled = input.required<boolean>();
  readonly refresh = output<void>();
  protected readonly groups = computed(() => {
    const byMode = new Map(this.metrics().map((m) => [m.mode, m]));
    return groupings
      .map((group) => ({
        label: group.label,
        columns: group.modes.flatMap(([mode, label]) => {
          const metric = byMode.get(mode);
          return metric ? [{ label, metric }] : [];
        }),
      }))
      .filter((group) => group.columns.length);
  });
  protected readonly rows = [
    ['conversations', $localize`:@@experience.conversations:Conversations`],
    ['messages', $localize`:@@experience.messages:Visitor messages`],
    ['grouped', $localize`:@@experience.grouped:Messages grouped`],
    ['replies', $localize`:@@experience.replies:AI replies`],
    ['meanReplyMs', $localize`:@@experience.mean:Average reply time (seconds)`],
    ['interrupted', $localize`:@@experience.interrupted:Replies interrupted`],
    ['handoffs', $localize`:@@experience.handoffs:Messages with the team`],
    ['helpful', $localize`:@@experience.helpful:Helpful ratings / all ratings`],
  ] as const;
}
