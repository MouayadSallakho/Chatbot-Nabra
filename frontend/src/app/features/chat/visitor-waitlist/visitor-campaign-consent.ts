import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  inject,
  input,
  OnChanges,
  signal,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { Check } from '@app/shared/choice/choice';
import {
  HostedChatApi,
  VisitorCampaignChoices,
  VisitorCampaignEnrollment,
} from '../hosted-chat-api';

@Component({
  selector: 'app-visitor-campaign-consent',
  imports: [Check],
  templateUrl: './visitor-campaign-consent.html',
  styleUrl: './visitor-waitlist.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class VisitorCampaignConsent implements OnChanges {
  readonly publicKey = input.required<string>();
  readonly variant = input.required<string>();
  private readonly api = inject(HostedChatApi);
  private readonly locale = inject(LocaleFormat);
  private readonly life = inject(DestroyRef);
  protected readonly state = signal<
    'loading' | 'ready' | 'saving' | 'retry' | 'failed' | 'inaccessible'
  >('loading');
  protected readonly saved = signal<VisitorCampaignChoices>({
    stockAlert: false,
    welcomeOffers: false,
  });
  protected readonly stock = signal(false);
  protected readonly welcome = signal(false);
  protected readonly justSaved = signal(false);
  private attempt: VisitorCampaignEnrollment | null = null;
  private generation = 0;

  ngOnChanges() {
    void this.read();
  }
  protected async read() {
    const generation = ++this.generation;
    this.attempt = null;
    this.justSaved.set(false);
    this.state.set('loading');
    this.saved.set({ stockAlert: false, welcomeOffers: false });
    this.stock.set(false);
    this.welcome.set(false);
    try {
      const current = await firstValueFrom(
        this.api.visitorCampaignChoices(this.publicKey(), this.variant()),
      );
      if (!this.life.destroyed && generation === this.generation) this.accept(current);
    } catch (error) {
      if (!this.life.destroyed && generation === this.generation)
        this.state.set(toApiError(error).status === 404 ? 'inaccessible' : 'failed');
    }
  }
  protected change(choice: keyof VisitorCampaignChoices, value: boolean) {
    if (this.state() !== 'ready' || this.saved()[choice]) return;
    if (choice === 'stockAlert') this.stock.set(value);
    else this.welcome.set(value);
    this.justSaved.set(false);
    this.attempt = null;
  }
  protected changed() {
    return (
      (this.stock() && !this.saved().stockAlert) || (this.welcome() && !this.saved().welcomeOffers)
    );
  }
  protected async save() {
    const state = this.state();
    if ((state !== 'ready' && state !== 'retry') || !this.changed()) return;
    const generation = this.generation;
    this.attempt ??= {
      variant: this.variant(),
      eventId: crypto.randomUUID(),
      stockAlert: this.stock() && !this.saved().stockAlert,
      welcomeOffers: this.welcome() && !this.saved().welcomeOffers,
      language: this.locale.language,
      timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
    };
    this.state.set('saving');
    try {
      const current = await firstValueFrom(
        this.api.enrollVisitorCampaign(this.publicKey(), this.attempt),
      );
      if (this.life.destroyed || generation !== this.generation) return;
      this.accept(current);
      this.justSaved.set(true);
    } catch (error) {
      if (this.life.destroyed || generation !== this.generation) return;
      this.state.set(toApiError(error).status === 404 ? 'inaccessible' : 'retry');
    }
  }
  private accept(current: VisitorCampaignChoices) {
    this.saved.set(current);
    this.stock.set(current.stockAlert);
    this.welcome.set(current.welcomeOffers);
    this.attempt = null;
    this.state.set('ready');
  }
}
