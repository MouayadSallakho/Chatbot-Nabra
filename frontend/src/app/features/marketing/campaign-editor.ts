import {
  ChangeDetectionStrategy,
  Component,
  inject,
  input,
  OnInit,
  output,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { toApiError } from '@app/core/api/api-error';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { Campaign, CampaignSpec, Journey, StudioApi } from './studio-api';
import { words } from './studio-words';
import { localInput, messageSuggestion } from './journey-words';

@Component({
  selector: 'app-campaign-editor',
  imports: [FormsModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './campaign-editor.html',
  styleUrl: './studio.scss',
})
export class CampaignEditor implements OnInit {
  readonly tenant = input.required<string>();
  readonly startingJourney = input<string>();
  readonly journeys = input.required<Journey[]>();
  readonly campaign = input<Campaign | null>(null);
  readonly saved = output<Campaign>();
  readonly cancel = output<void>();
  protected readonly w = words;
  protected readonly locale = inject(LocaleFormat);
  private readonly api = inject(StudioApi);
  protected readonly busy = signal(false);
  protected readonly error = signal('');
  protected readonly exampleName = signal('');
  protected draft!: CampaignSpec;
  protected scheduled = '';
  private readonly draftReference = crypto.randomUUID();
  protected readonly uncertain = signal(false);
  private exampleReference = this.newExampleReference();

  private newExampleReference() {
    return 'case-' + crypto.randomUUID().replaceAll('-', '').slice(0, 20);
  }

  ngOnInit() {
    const current = this.campaign();
    const journey =
      this.journeys().find((j) => j.key === this.startingJourney()) ?? this.journeys()[0];
    this.draft = current
      ? { ...current.spec }
      : {
          name: '',
          journey: journey.key,
          subject: '',
          channel: journey.channel,
          message: messageSuggestion(journey.key, this.locale.language),
          scheduledAt: null,
          delayMinutes: journey.defaultDelayMinutes,
          budgetMinor: 1000,
          unitCostMinor: 1,
          currency: 'USD',
          frequencyCap: 3,
          channelCap: 2,
          quietStart: 0,
          quietEnd: 0,
          holdoutPercent: 0,
          templateApproved: false,
          templateVersion: 'local-template-v1',
          language: this.locale.language,
        };
    this.scheduled = localInput(this.draft.scheduledAt);
  }

  protected title(j: Journey) {
    return this.locale.language === 'ar' ? j.titleAr : j.titleEn;
  }
  protected channel(value: string) {
    return value === 'instagram'
      ? words.instagram
      : value === 'messenger'
        ? words.messenger
        : words.whatsapp;
  }
  protected changeJourney(key: string) {
    const j = this.journeys().find((x) => x.key === key);
    if (!j) return;
    const previous = this.draft.journey;
    if (this.draft.message === messageSuggestion(previous, this.draft.language))
      this.draft.message = messageSuggestion(key, this.draft.language);
    this.draft.journey = key;
    this.draft.channel = j.channel;
    this.draft.delayMinutes = j.defaultDelayMinutes;
    this.draft.templateApproved = false;
    this.exampleReference = this.newExampleReference();
    this.exampleName.set('');
  }
  protected changeLanguage(language: string) {
    if (this.draft.message === messageSuggestion(this.draft.journey, this.draft.language))
      this.draft.message = messageSuggestion(this.draft.journey, language);
    this.draft.language = language;
    this.draft.templateApproved = false;
  }
  protected async example() {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const data = await this.api.example(this.tenant(), this.draft.journey, this.exampleReference);
      this.changeLanguage('ar');
      this.draft.templateVersion = 'local-template-v1';
      this.draft.subject = data.subject;
      this.exampleName.set(data.displayName ?? words.testContact);
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  protected async submit() {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const current = this.campaign();
      const spec = {
        ...this.draft,
        name: this.draft.name.trim(),
        subject: this.draft.subject.trim(),
        message: this.draft.message.trim(),
        variantBMessage: this.draft.variantBMessage?.trim() || null,
        scheduledAt: this.scheduled ? new Date(this.scheduled).toISOString() : null,
      };
      const saved = current
        ? await this.api.update(this.tenant(), current, spec)
        : await this.api.create(this.tenant(), spec, this.draftReference);
      this.saved.emit(saved);
    } catch (error) {
      const failure = toApiError(error);
      if (!this.campaign() && (failure.status === 0 || failure.status >= 500)) {
        this.uncertain.set(true);
        this.error.set(
          $localize`:@@studio.draftRetry:Save again to check the same draft after an interrupted confirmation.`,
        );
      } else this.error.set(failure.message);
    } finally {
      this.busy.set(false);
    }
  }
}
