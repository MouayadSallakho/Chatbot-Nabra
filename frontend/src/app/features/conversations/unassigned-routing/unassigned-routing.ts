import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import type { UnassignedRoutingAttempt } from '../conversations-api';

@Component({
  selector: 'app-unassigned-routing',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './unassigned-routing.html',
  styleUrl: './unassigned-routing.scss',
})
export class UnassignedRouting {
  readonly attempt = input.required<UnassignedRoutingAttempt>();
  protected readonly format = inject(LocaleFormat);
}
