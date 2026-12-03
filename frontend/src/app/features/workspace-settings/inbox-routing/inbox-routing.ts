import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { BusinessHours, type Hours } from './business-hours';

import { TagRoutingRules, type TagRule } from './tag-routing-rules';

interface Settings {
  intentRules?: { intent: string; roleId: string }[];
  tagRules?: TagRule[];
  hours: Hours;
  firstReplyTargetMinutes: number;
  escalationDelayMinutes: number | null;
  rules: { channel: string; language: string; roleId: string }[];
  teams: { id: string; name: string }[];
}

@Component({
  selector: 'app-inbox-routing',
  imports: [BusinessHours, TagRoutingRules],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './inbox-routing.html',
  styleUrl: './inbox-routing.scss',
})
export class InboxRouting {
  readonly tenant = input.required<string>();
  readonly zone = input.required<string>();
  protected tagsSaved(tagRules: TagRule[]) {
    this.settings.update((s) => s && { ...s, tagRules });
  }
  protected hoursSaved(hours: Hours) {
    this.settings.update((s) => s && { ...s, hours });
  }
  private readonly http = inject(HttpClient);
  protected readonly settings = signal<Settings | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal('');
  protected readonly notice = signal('');
  protected readonly channels = [
    { id: 'WebChat', name: $localize`:@@channel.webChat:Website chat` },
    { id: 'WhatsApp', name: $localize`:@@channel.whatsApp:WhatsApp` },
    { id: 'Instagram', name: $localize`:@@channel.instagram:Instagram` },
    { id: 'Messenger', name: $localize`:@@channel.messenger:Messenger` },
  ];
  protected readonly intents = [
    {
      id: 'delivery',
      name: $localize`:@@intent.delivery:Delivery and tracking`,
      example: $localize`:@@intent.deliveryExample:Where is my order?`,
    },
    {
      id: 'billing',
      name: $localize`:@@intent.billing:Billing and payments`,
      example: $localize`:@@intent.billingExample:I have a problem with my invoice.`,
    },
  ];
  protected readonly languages = [
    { id: 'ar', name: $localize`:@@routing.ar:Arabic` },
    { id: 'en', name: $localize`:@@routing.en:English` },
  ];

  constructor() {
    effect(() => {
      void this.load(this.tenant());
    });
  }

  private url(tenant: string) {
    return `/api/tenants/${tenant}/conversations/routing`;
  }

  protected async load(tenant: string): Promise<void> {
    this.settings.set(null);
    this.error.set('');
    this.notice.set('');
    this.busy.set(true);
    try {
      const result = await firstValueFrom(this.http.get<Settings>(this.url(tenant)));
      if (this.tenant() === tenant) this.settings.set(result);
    } catch (error) {
      if (this.tenant() === tenant) this.error.set(toApiError(error).message);
    } finally {
      if (this.tenant() === tenant) this.busy.set(false);
    }
  }

  protected async saveTarget(control: HTMLInputElement): Promise<void> {
    const minutes = control.valueAsNumber;
    const tenant = this.tenant();
    if (
      this.busy() ||
      !control.reportValidity() ||
      minutes === this.settings()?.firstReplyTargetMinutes
    )
      return;
    this.busy.set(true);
    this.error.set('');
    this.notice.set('');
    try {
      await firstValueFrom(
        this.http.put<void>(this.url(tenant) + '/first-reply-target', { minutes }),
      );
      if (this.tenant() === tenant) {
        this.settings.update((s) => s && { ...s, firstReplyTargetMinutes: minutes });
        this.notice.set($localize`:@@inbox.target.saved:First reply target saved.`);
      }
    } catch (error) {
      if (this.tenant() === tenant) this.error.set(toApiError(error).message);
    } finally {
      if (this.tenant() === tenant) this.busy.set(false);
    }
  }

  protected async saveEscalation(control: HTMLInputElement): Promise<void> {
    const delay = control.value === '' ? null : control.valueAsNumber;
    const tenant = this.tenant();
    if (
      this.busy() ||
      !control.reportValidity() ||
      delay === this.settings()?.escalationDelayMinutes
    )
      return;
    this.busy.set(true);
    this.error.set('');
    this.notice.set('');
    const url = this.url(tenant) + '/escalation';
    try {
      await firstValueFrom(
        delay === null ? this.http.delete<void>(url) : this.http.put<void>(url, { minutes: delay }),
      );
      if (this.tenant() === tenant) {
        this.settings.update((s) => s && { ...s, escalationDelayMinutes: delay });
        this.notice.set($localize`:@@inbox.escalation.saved:Escalation rule saved.`);
      }
    } catch (error) {
      if (this.tenant() === tenant) this.error.set(toApiError(error).message);
    } finally {
      if (this.tenant() === tenant) this.busy.set(false);
    }
  }

  protected target(channel: string, language: string): string {
    return (
      this.settings()?.rules.find((r) => r.channel === channel && r.language === language)
        ?.roleId ?? ''
    );
  }

  protected intentTarget(intent: string): string {
    return this.settings()?.intentRules?.find((rule) => rule.intent === intent)?.roleId ?? '';
  }

  protected saveIntent(intent: string, control: HTMLSelectElement) {
    return this.saveDestination(
      '/intents/' + intent,
      this.intentTarget(intent),
      control,
      (s, roleId) => ({
        ...s,
        intentRules: [
          ...(s.intentRules ?? []).filter((rule) => rule.intent !== intent),
          ...(roleId ? [{ intent, roleId }] : []),
        ],
      }),
    );
  }

  protected save(channel: string, language: string, control: HTMLSelectElement) {
    return this.saveDestination(
      '/' + channel + '/' + language,
      this.target(channel, language),
      control,
      (s, roleId) => ({
        ...s,
        rules: [
          ...s.rules.filter((r) => r.channel !== channel || r.language !== language),
          ...(roleId ? [{ channel, language, roleId }] : []),
        ],
      }),
    );
  }

  private async saveDestination(
    path: string,
    previous: string,
    control: HTMLSelectElement,
    apply: (settings: Settings, roleId: string) => Settings,
  ): Promise<void> {
    const tenant = this.tenant(),
      roleId = control.value;
    if (this.busy() || previous === roleId) return;
    this.busy.set(true);
    this.error.set('');
    this.notice.set('');
    const url = this.url(tenant) + path;
    try {
      await firstValueFrom(
        roleId ? this.http.put<void>(url, { roleId }) : this.http.delete<void>(url),
      );
      if (this.tenant() !== tenant) return;
      this.settings.update((s) => s && apply(s, roleId));
      this.notice.set($localize`:@@routing.saved:Routing rule saved.`);
    } catch (error) {
      if (this.tenant() === tenant) {
        control.value = previous;
        this.error.set(toApiError(error).message);
      }
    } finally {
      if (this.tenant() === tenant) this.busy.set(false);
    }
  }
}
