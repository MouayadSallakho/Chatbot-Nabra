import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  inject,
  OnInit,
  signal,
} from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';

interface PreferenceSummary {
  subject: string;
  channel: string;
  purpose: string;
  canStopChannel: boolean;
  lastChoice?: Scope | null;
}
type Scope = 'request' | 'channel' | 'all';

@Component({
  selector: 'app-customer-preferences',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <main>
      <h1 i18n="@@marketing.pref.title">Message preferences</h1>
      @if (view(); as details) {
        <p>
          <span i18n="@@marketing.pref.about">Preferences for</span>
          <bdi>{{ details.subject }}</bdi>
        </p>
        @if (details.lastChoice; as last) {
          <p>
            <span i18n="@@marketing.pref.previous">Last choice saved from this message</span> ·
            {{ scopeLabel(last) }}
          </p>
        }
        <form (submit)="$event.preventDefault(); save()">
          <fieldset [disabled]="busy()">
            <legend i18n="@@marketing.pref.choose">Which messages would you like to stop?</legend>
            <label
              ><input
                type="radio"
                name="scope"
                value="request"
                [checked]="scope() === 'request'"
                (change)="choose('request')"
              /><span i18n="@@marketing.pref.request">Messages about this request</span></label
            >
            @if (details.canStopChannel) {
              <label
                ><input
                  type="radio"
                  name="scope"
                  [checked]="scope() === 'channel'"
                  (change)="choose('channel')"
                /><span i18n="@@marketing.pref.channel">All marketing on this channel</span>
                <bdi>{{ channelName(details.channel) }}</bdi></label
              >
            }
            <label
              ><input
                type="radio"
                name="scope"
                [checked]="scope() === 'all'"
                (change)="choose('all')"
              /><span i18n="@@marketing.pref.all">All marketing from this business</span></label
            >
          </fieldset>
          <button
            type="submit"
            class="btn btn-primary"
            [disabled]="busy() || saved()"
            i18n="@@marketing.pref.confirm"
          >
            Confirm preference
          </button>
        </form>
        @if (saved()) {
          <p role="status" i18n="@@marketing.pref.saved">
            Your choice has been saved. You can still contact customer support.
          </p>
        }
      } @else if (busy()) {
        <p role="status" i18n="@@marketing.pref.loading">Opening your preferences…</p>
      }
      @if (error()) {
        <p role="alert">{{ error() }}</p>
      }
    </main>
  `,
  styles: [
    `
      :host {
        display: grid;
        min-height: 100dvh;
        align-items: start;
        background: var(--color-panel-soft);
        color: var(--color-text);
      }
      main {
        background: var(--color-panel);
        width: min(94%, 35rem);
        box-sizing: border-box;
        margin: clamp(2rem, 11vh, 7rem) auto;
        padding: clamp(1.25rem, 5vw, 2.5rem);
        border: 1px solid var(--color-line);
        border-radius: 1rem;
      }
      h1 {
        font-size: clamp(1.6rem, 5vw, 2.1rem);
        line-height: 1.24;
        margin-block: 0 0.75rem;
      }
      fieldset {
        display: grid;
        gap: 0.8rem;
        border: 0;
        padding: 0.8rem 0 1.4rem;
        margin: 0;
      }
      legend {
        font-weight: 650;
      }
      label {
        display: flex;
        align-items: baseline;
        gap: 0.5rem;
      }
      bdi {
        overflow-wrap: anywhere;
      }
    `,
  ],
})
export class CustomerPreferences implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly http = inject(HttpClient);
  private readonly life = inject(DestroyRef);
  private token = '';
  private requestId = '';
  private revision = 0;
  protected readonly scope = signal<Scope>('request');
  protected readonly busy = signal(false);
  protected readonly saved = signal(false);
  protected readonly view = signal<PreferenceSummary | null>(null);
  protected readonly error = signal('');
  private readonly invalid = $localize`:@@marketing.pref.invalid:This preference link is invalid or has expired. Contact the business for a new link.`;

  protected channelName(channel: string): string {
    return (
      (
        { whatsapp: 'WhatsApp', messenger: 'Messenger', instagram: 'Instagram' } as Record<
          string,
          string
        >
      )[channel] ?? channel
    );
  }

  protected scopeLabel(scope: Scope): string {
    if (scope === 'request')
      return $localize`:@@marketing.pref.request:Messages about this request`;
    if (scope === 'channel')
      return $localize`:@@marketing.pref.channel:All marketing on this channel`;
    return $localize`:@@marketing.pref.all:All marketing from this business`;
  }

  ngOnInit(): void {
    this.route.fragment
      .pipe(takeUntilDestroyed(this.life))
      .subscribe((fragment) => void this.load(fragment ?? ''));
  }

  private async load(token: string): Promise<void> {
    const revision = ++this.revision;
    this.token = token;
    this.view.set(null);
    this.busy.set(false);
    this.choose('request');
    if (!token) {
      this.error.set(this.invalid);
      return;
    }
    this.busy.set(true);
    try {
      const details = await firstValueFrom(
        this.http.post<PreferenceSummary>('/api/public/marketing/preferences/read', {
          token: this.token,
        }),
      );
      if (!this.life.destroyed && revision === this.revision) {
        this.view.set(details);
        this.scope.set(details.lastChoice ?? 'request');
      }
    } catch (e) {
      const failure = toApiError(e);
      if (!this.life.destroyed && revision === this.revision)
        this.error.set(failure.status === 404 ? this.invalid : failure.message);
    } finally {
      if (revision === this.revision) this.busy.set(false);
    }
  }

  protected choose(scope: Scope): void {
    this.scope.set(scope);
    this.saved.set(false);
    this.error.set('');
    this.requestId = '';
  }

  protected async save(): Promise<void> {
    if (this.busy() || this.saved() || !this.view()) return;
    const revision = this.revision;
    this.requestId ||= crypto.randomUUID();
    this.busy.set(true);
    this.error.set('');
    try {
      await firstValueFrom(
        this.http.post('/api/public/marketing/preferences/withdraw', {
          token: this.token,
          scope: this.scope(),
          requestId: this.requestId,
        }),
      );
      if (!this.life.destroyed && revision === this.revision) {
        this.view.update((details) => details && { ...details, lastChoice: this.scope() });
        this.saved.set(true);
      }
    } catch (e) {
      const failure = toApiError(e);
      if (!this.life.destroyed && revision === this.revision)
        this.error.set(failure.status === 404 ? this.invalid : failure.message);
    } finally {
      if (revision === this.revision) this.busy.set(false);
    }
  }
}
