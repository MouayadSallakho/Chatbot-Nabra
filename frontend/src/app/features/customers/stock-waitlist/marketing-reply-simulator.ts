import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  inject,
  input,
  OnChanges,
  signal,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { PermissionService } from '@app/core/authorization/permission-service';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';

@Component({
  selector: 'app-marketing-reply-simulator',
  imports: [RouterLink],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (canManage()) {
      @if (linkToken(); as token) {
        <a
          [routerLink]="['/preferences']"
          [fragment]="token"
          target="_blank"
          rel="noopener noreferrer"
          i18n="@@marketing.pref.open"
          >Open customer preferences</a
        >
      } @else {
        <button
          type="button"
          class="btn btn-quiet"
          [disabled]="linkBusy()"
          (click)="prepareLink()"
          i18n="@@marketing.pref.preview"
        >
          Preview preference link
        </button>
      }
      @if (linkError()) {
        <small role="alert">{{ linkError() }}</small>
      }
    }
    @if (canReply()) {
      @if (!open()) {
        <button
          type="button"
          class="btn btn-quiet"
          (click)="open.set(true)"
          i18n="@@marketing.inbox.demo"
        >
          Simulate a customer reply
        </button>
      } @else {
        <form (submit)="$event.preventDefault(); submit()">
          <label
            ><span i18n="@@marketing.inbox.text">Customer reply</span>
            <textarea
              #message
              rows="2"
              maxlength="2000"
              [disabled]="busy()"
              [value]="draft()"
              (input)="edit(message.value)"
            ></textarea>
          </label>
          <button
            type="submit"
            class="btn btn-secondary"
            [disabled]="busy() || !draft().trim()"
            i18n="@@marketing.inbox.submit"
          >
            Add reply to team inbox
          </button>
        </form>
        @if (error()) {
          <small role="alert">{{ error() }}</small>
        }
        @if (receipt(); as saved) {
          @if (saved.tenant === workspace.tenantId()) {
            <div role="status">
              <a
                [routerLink]="['/conversations', saved.conversationId]"
                i18n="@@marketing.inbox.open"
                >Open the conversation</a
              >
            </div>
          }
        }
      }
    }
  `,
  styles: [
    `
      :host,
      form,
      label {
        display: grid;
        gap: 0.45rem;
      }
      button,
      a {
        justify-self: start;
      }
      textarea {
        box-sizing: border-box;
        width: 100%;
        padding: 0.5rem;
        border: 1px solid var(--color-line);
        border-radius: 0.45rem;
        color: inherit;
        background: transparent;
        font: inherit;
      }
    `,
  ],
})
export class MarketingReplySimulator implements OnChanges {
  readonly source = input.required<'campaign' | 'stock-batch'>();
  readonly reference = input.required<string>();
  readonly customerId = input.required<string>();
  protected readonly workspace = inject(WorkspaceContextService);
  private readonly permissions = inject(PermissionService);
  private readonly http = inject(HttpClient);
  private readonly life = inject(DestroyRef);
  protected readonly canManage = computed(
    () =>
      this.permissions.has('customers.view') &&
      this.permissions.has('marketing.view') &&
      this.permissions.has('marketing.manage'),
  );
  protected readonly canReply = computed(
    () =>
      this.canManage() &&
      this.permissions.has('conversations.view') &&
      this.permissions.has('conversations.reply'),
  );
  protected readonly linkToken = signal('');
  protected readonly linkBusy = signal(false);
  protected readonly linkError = signal('');
  protected readonly open = signal(false);
  protected readonly draft = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal('');
  protected readonly receipt = signal<{ tenant: string; conversationId: string } | null>(null);
  private eventId = '';
  private generation = 0;

  ngOnChanges(): void {
    this.generation++;
    this.linkToken.set('');
    this.linkBusy.set(false);
    this.linkError.set('');
    this.open.set(false);
    this.busy.set(false);
    this.edit('');
  }

  protected edit(value: string): void {
    this.draft.set(value);
    this.eventId = '';
    this.receipt.set(null);
    this.error.set('');
  }

  protected async prepareLink(): Promise<void> {
    const tenant = this.workspace.tenantId();
    if (!tenant || this.linkBusy() || !this.canManage()) return;
    const generation = this.generation;
    this.linkBusy.set(true);
    this.linkError.set('');
    try {
      const result = await firstValueFrom(
        this.http.post<{ token: string }>(`/api/tenants/${tenant}/marketing/preferences/link`, {
          source: this.source(),
          reference: this.reference(),
          customerId: this.customerId(),
        }),
      );
      if (
        generation === this.generation &&
        tenant === this.workspace.tenantId() &&
        !this.life.destroyed
      )
        this.linkToken.set(result.token);
    } catch (failure) {
      if (
        generation === this.generation &&
        tenant === this.workspace.tenantId() &&
        !this.life.destroyed
      )
        this.linkError.set(toApiError(failure).message);
    } finally {
      if (generation === this.generation) this.linkBusy.set(false);
    }
  }

  protected async submit(): Promise<void> {
    const tenant = this.workspace.tenantId();
    const text = this.draft().trim();
    if (!tenant || !text || this.busy() || !this.canReply()) return;
    this.eventId ||= crypto.randomUUID();
    const generation = this.generation;
    this.busy.set(true);
    this.error.set('');
    try {
      const saved = await firstValueFrom(
        this.http.post<{ conversationId: string }>(
          `/api/tenants/${tenant}/marketing/inbox/replies`,
          {
            source: this.source(),
            reference: this.reference(),
            customerId: this.customerId(),
            eventId: this.eventId,
            text,
          },
        ),
      );
      if (
        this.life.destroyed ||
        generation !== this.generation ||
        tenant !== this.workspace.tenantId()
      )
        return;
      this.edit('');
      this.receipt.set({ tenant, conversationId: saved.conversationId });
    } catch (failure) {
      if (
        !this.life.destroyed &&
        generation === this.generation &&
        tenant === this.workspace.tenantId()
      )
        this.error.set(toApiError(failure).message);
    } finally {
      if (!this.life.destroyed && generation === this.generation) this.busy.set(false);
    }
  }
}
