import { ChangeDetectionStrategy, Component, inject, input, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { toApiError } from '@app/core/api/api-error';
import { PermissionService } from '@app/core/authorization/permission-service';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { Campaign, Contact, EventData, Journey, LocalEvent, StudioApi } from './studio-api';
import { studioLabel } from './journey-labels';
import { channelLabel } from './journey-words';
import { words } from './studio-words';

const sharedKinds = new Set([
  'inventory-updated',
  'slot-availability',
  'slot-closed',
  'feed-unavailable',
  'offer-published',
  'offer-ended',
  'live-ended',
  'template-approved',
  'template-rejected',
]);
const optionalScope = new Set(['permission-restored', 'permission-revoked']);
const referenceKinds = new Set([
  'cart-verified',
  'quote-verified',
  'template-approved',
  'offer-published',
  'refund-confirmed',
  'instagram-commented',
  'ad-enquiry-received',
  'purchase-confirmed',
  'coupon-redeemed',
  'booking-confirmed',
  'attendance-confirmed',
  'consultation-accepted',
  'feedback-received',
  'customer-replied',
  'checkout-started',
  'quote-requested',
]);
const quantityKinds = new Set([
  'inventory-updated',
  'slot-availability',
  'cart-verified',
  'quote-verified',
]);
const monetaryKinds = new Set([
  'cart-verified',
  'quote-verified',
  'purchase-confirmed',
  'refund-confirmed',
  'booking-confirmed',
  'checkout-started',
  'quote-requested',
  'coupon-redeemed',
]);
const expiryKinds = new Set([
  ...quantityKinds,
  'offer-published',
  'booking-confirmed',
  'booking-rescheduled',
  'instagram-commented',
]);
@Component({
  selector: 'app-studio-events',
  imports: [FormsModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './studio-events.html',
  styleUrl: './studio.scss',
})
export class StudioEvents implements OnInit {
  readonly tenant = input.required<string>();
  readonly journeys = input.required<Journey[]>();
  readonly campaign = input<Campaign | null>(null);
  readonly initialCustomer = input<string | null>(null);
  private readonly api = inject(StudioApi);
  protected readonly permissions = inject(PermissionService);
  protected readonly locale = inject(LocaleFormat);
  protected readonly w = words;
  protected readonly label = studioLabel;
  protected readonly channelName = channelLabel;
  protected readonly busy = signal(false);
  protected readonly activity = signal<LocalEvent[]>([]);
  protected readonly contacts = signal<Contact[]>([]);
  protected readonly notice = signal('');
  protected readonly error = signal('');
  protected readonly uncertain = signal(false);
  protected journey!: Journey;
  protected kind = '';
  protected person = '';
  protected query = '';
  protected contactName = '';
  protected subject = '';
  protected shared = false;
  protected occurred = '';
  protected eventRef: string = crypto.randomUUID();
  protected expires = '';
  protected confirmed = false;
  protected allOffers = false;
  protected allChannels = false;
  protected data: EventData = {};
  private lastPayload: LocalEvent | null = null;
  protected readonly optionalScope = optionalScope;
  protected readonly referenceKinds = referenceKinds;
  protected readonly quantityKinds = quantityKinds;
  protected readonly monetaryKinds = monetaryKinds;
  protected readonly expiryKinds = expiryKinds;
  async ngOnInit() {
    this.subject = this.campaign()?.spec.subject ?? '';
    this.person = this.initialCustomer() ?? '';
    this.selectJourney(this.campaign()?.spec.journey ?? this.journeys()[0].key);
    await this.load();
  }
  protected selectJourney(key: string) {
    this.journey = this.journeys().find((j) => j.key === key)!;
    this.selectKind(this.journey.trigger);
  }
  protected selectKind(kind: string) {
    this.kind = kind;
    this.shared = sharedKinds.has(kind);
    this.confirmed = false;
    this.allOffers = false;
    this.allChannels = false;
    const saved = this.activity().find(
      (e) =>
        e.customerId === this.person && e.data.channel === this.journey.channel && e.data.identity,
    );
    const template = kind === 'template-approved';
    this.data = {
      channel: this.journey.channel,
      source:
        kind === 'ad-enquiry-received'
          ? 'ad-message'
          : kind === 'instagram-commented'
            ? 'comment'
            : 'local-test',
      purpose: template
        ? this.journey.key === 'booking-reminder'
          ? 'utility'
          : 'marketing'
        : this.journey.purpose,
      language: saved?.data.language ?? this.campaign()?.spec.language ?? this.locale.language,
      timeZone: saved?.data.timeZone ?? Intl.DateTimeFormat().resolvedOptions().timeZone,
      identity: saved?.data.identity,
    };
    if (template)
      this.data.reference = this.campaign()?.spec.templateVersion ?? 'local-template-v1';
    this.expires = '';
    this.notice.set('');
    this.eventRef = crypto.randomUUID();
  }
  protected selectPerson(id: string) {
    this.person = id;
    this.data.identity = undefined;
    void this.load(false);
  }
  protected title(j: Journey) {
    return this.locale.language === 'ar' ? j.titleAr : j.titleEn;
  }
  protected async load(withContacts = true) {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const history = await this.api.events(this.tenant(), this.subject.trim(), this.person);
      this.activity.set(history);
      if (this.person && !this.data.identity)
        this.data.identity = history.find(
          (e) =>
            e.customerId === this.person &&
            e.data.channel === this.journey.channel &&
            e.data.identity,
        )?.data.identity;
      if (withContacts) await this.findContacts();
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  private async findContacts() {
    const contacts = await this.api.contacts(this.tenant(), this.query.trim());
    if (this.person && !contacts.some((c) => c.customerId === this.person)) {
      const retained = this.contacts().find((c) => c.customerId === this.person);
      contacts.unshift(retained ?? { customerId: this.person, displayName: null });
    }
    this.contacts.set(contacts);
  }
  protected async addContact() {
    if (!this.contactName.trim() || this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const contact = await this.api.contact(this.tenant(), this.contactName.trim());
      this.person = contact.customerId;
      this.contacts.update((list) => [contact, ...list]);
      this.contactName = '';
      this.data.identity = undefined;
      this.activity.set([]);
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  protected canRecord() {
    return (
      !this.busy() &&
      !!this.subject.trim() &&
      (this.shared || !!this.person) &&
      (this.kind !== 'consent-granted' || this.confirmed)
    );
  }
  private payload(): LocalEvent {
    const fields: EventData = { ...this.data };
    if (this.kind === 'consent-withdrawn') {
      if (this.allOffers) fields.purpose = '*';
      if (this.allChannels) {
        fields.channel = '*';
        delete fields.identity;
      }
    }
    if (this.expires) fields.expiresAt = new Date(this.expires).toISOString();
    if (fields.amount == null) delete fields.currency;
    const data = Object.fromEntries(
      Object.entries(fields)
        .filter(([, v]) => v !== undefined && v !== null && (typeof v !== 'string' || v.trim()))
        .map(([k, v]) => [k, typeof v === 'string' ? v.trim() : v]),
    );
    return {
      eventId: this.eventRef.trim(),
      customerId: this.shared ? null : this.person,
      subject: this.subject.trim(),
      kind: this.kind,
      occurredAt: this.occurred ? new Date(this.occurred).toISOString() : new Date().toISOString(),
      data,
    };
  }
  protected async record() {
    if (this.busy() || (!this.uncertain() && !this.canRecord())) return;
    this.busy.set(true);
    this.error.set('');
    this.notice.set('');
    try {
      const data = this.lastPayload ?? this.payload();
      this.lastPayload = data;
      await this.api.event(this.tenant(), data);
      this.lastPayload = null;
      this.uncertain.set(false);
      this.eventRef = crypto.randomUUID();
      this.confirmed = false;
      this.notice.set(words.eventSaved);
      this.activity.set(await this.api.events(this.tenant(), this.subject.trim(), this.person));
    } catch (error) {
      const failure = toApiError(error);
      if (this.lastPayload && (failure.status === 0 || failure.status >= 500)) {
        this.uncertain.set(true);
        this.error.set(labelRetry());
      } else {
        this.lastPayload = null;
        this.uncertain.set(false);
        this.error.set(failure.message);
      }
    } finally {
      this.busy.set(false);
    }
  }
}
function labelRetry() {
  return $localize`:@@studio.eventRetry:The event could not be confirmed. Retry to check the same event safely.`;
}
