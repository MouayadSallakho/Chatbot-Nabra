import {
  afterNextRender,
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  ElementRef,
  inject,
  input,
  linkedSignal,
  OnInit,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { Check } from '@app/shared/choice/choice';
import { VisitorCampaignConsent } from './visitor-campaign-consent';
import { HostedChatApi, VisitorStockRequest, VisitorWaitlistOwner } from '../hosted-chat-api';

interface CheckedRequest {
  owner: VisitorWaitlistOwner;
  entry: VisitorStockRequest;
}

@Component({
  selector: 'app-visitor-waitlist',
  imports: [Check, VisitorCampaignConsent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './visitor-waitlist.html',
  styleUrl: './visitor-waitlist.scss',
})
export class VisitorWaitlist implements OnInit {
  readonly workspaceName = input.required<string>();
  readonly initialVariant = input('');
  readonly acceptsRequests = input(true);
  readonly publicKey = input.required<string>();
  readonly legacyConversationId = input<string | null>(null);
  readonly back = output<void>();
  private readonly api = inject(HostedChatApi);
  private readonly life = inject(DestroyRef);
  private readonly heading = viewChild.required<ElementRef<HTMLHeadingElement>>('heading');

  protected readonly variant = linkedSignal(() => this.initialVariant());
  protected readonly confirmed = signal(false);
  private readonly checked = signal<CheckedRequest | null>(null);
  private revision = 0;
  protected readonly result = computed(() => this.checked()?.entry ?? null);
  protected readonly standalone = computed(() => {
    const request = this.checked();
    return request &&
      'publicKey' in request.owner &&
      request.owner.publicKey === this.publicKey() &&
      request.entry.variant.toUpperCase() === this.variant().trim().toUpperCase() &&
      request.entry.consent === 'granted'
      ? request.entry.variant
      : null;
  });
  private readonly pending = signal<'check' | 'request' | 'withdraw' | null>(null);
  protected readonly busy = computed(() => this.pending() !== null);
  protected readonly saving = computed(
    () => this.pending() === 'request' || this.pending() === 'withdraw',
  );
  protected readonly error = signal('');
  protected readonly missingSession = signal(false);
  protected readonly canRequest = computed(
    () =>
      this.acceptsRequests() &&
      !this.missingSession() &&
      (!this.result() || this.result()?.consent === 'none'),
  );
  protected readonly valid = computed(() => {
    const value = this.variant().trim();
    return (
      !!value &&
      value.length <= 64 &&
      !Array.from(value).some((c) => c.charCodeAt(0) < 32 || c.charCodeAt(0) === 127)
    );
  });

  constructor() {
    afterNextRender(() => this.heading().nativeElement.focus());
  }

  ngOnInit(): void {
    if (this.valid()) void this.run('check');
  }

  protected editVariant(value: string) {
    this.revision++;
    this.variant.set(value);
    this.checked.set(null);
    this.missingSession.set(false);
    this.error.set('');
    this.confirmed.set(false);
  }

  /** Old requests keep the proof used when they were made. All new requests use the product link. */
  private async lookup(variant: string): Promise<CheckedRequest> {
    const conversationId = this.legacyConversationId();
    if (conversationId) {
      const owner = { conversationId };
      try {
        const entry = await firstValueFrom(this.api.stockRequest(owner, variant));
        if (entry.consent !== 'none') return { owner, entry };
      } catch (error) {
        if (toApiError(error).status !== 404) throw error;
      }
    }

    const owner = { publicKey: this.publicKey() };
    const entry = await firstValueFrom(this.api.stockRequest(owner, variant));
    return { owner, entry };
  }

  protected async run(action: 'check' | 'request' | 'withdraw'): Promise<void> {
    if (
      !this.valid() ||
      this.busy() ||
      (action === 'request' && (!this.confirmed() || !this.canRequest())) ||
      (action === 'withdraw' && this.result()?.consent !== 'granted')
    )
      return;
    const revision = this.revision;
    this.pending.set(action);
    this.error.set('');
    const variant = this.variant().trim();
    try {
      // The first successful public read establishes the private waitlist cookie before
      // any write. A lost write response can then be checked with the same identity.
      const current = action === 'check' ? null : this.checked();
      const resolved = current ?? (await this.lookup(variant));
      if (this.life.destroyed || revision !== this.revision) return;
      let entry = resolved.entry;
      if (
        (action === 'request' && entry.consent === 'none') ||
        (action === 'withdraw' && entry.consent === 'granted')
      ) {
        entry = await firstValueFrom(this.api.updateStockRequest(resolved.owner, variant, action));
      }
      if (this.life.destroyed || revision !== this.revision) return;
      this.missingSession.set(false);
      this.checked.set({ owner: resolved.owner, entry });
      this.confirmed.set(false);
    } catch (error) {
      if (this.life.destroyed || revision !== this.revision) return;
      const { status } = toApiError(error);
      this.missingSession.set(status === 404);
      this.checked.set(null);
      this.confirmed.set(false);
      this.error.set(
        status === 404
          ? $localize`:@@waitlist.visitor.session:This session cannot access the waitlist. To start a separate request when the store is accepting requests, open this product link in a private browser window. Your current support chat stays here.`
          : status === 429
            ? $localize`:@@waitlist.visitor.later:Too many requests. Please wait a moment before trying again.`
            : $localize`:@@waitlist.visitor.error:Your request status could not be confirmed. Check its status before trying again.`,
      );
    } finally {
      this.pending.set(null);
    }
  }
}
