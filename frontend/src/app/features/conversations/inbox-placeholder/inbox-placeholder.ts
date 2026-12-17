import { ChangeDetectionStrategy, Component, Signal, inject } from '@angular/core';
import { ROUTER_OUTLET_DATA, RouterLink } from '@angular/router';
import { Icon } from '@app/shared/icon/icon';
import type { ConversationList } from '../conversation-list/conversation-list';
import { InboxState } from '../inbox-state';

/** Summary of the visible queue. Opening a conversation always requires a user action. */
@Component({
  selector: 'app-inbox-placeholder',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, RouterLink],
  template: `
    <div class="inbox-placeholder">
      <span class="state-icon" aria-hidden="true">
        <app-icon name="conversations" [strokeWidth]="1.6" />
      </span>
      <p class="state-title" i18n="@@inbox.placeholder.title">Choose a conversation</p>
      @if (queue(); as result) {
        <dl class="queue">
          <div>
            <dt i18n="@@queue.results">Matching conversations</dt>
            <dd>{{ result.total }}</dd>
          </div>
          <div>
            <dt i18n="@@queue.unread">Unread on this page</dt>
            <dd>{{ result.unread }}</dd>
          </div>
        </dl>
        <a
          class="btn btn-primary"
          [routerLink]="['/conversations', result.firstId]"
          queryParamsHandling="preserve"
          (click)="inbox.focusOnOpen.set(true)"
          data-testid="open-first-result"
        >
          @if (result.overdue) {
            <span i18n="@@queue.longest">Open longest wait on this page</span>
          } @else {
            <span i18n="@@queue.first">Open first conversation</span>
          }
          <app-icon name="chevron-end" />
        </a>
      } @else {
        <p class="state-description" i18n="@@inbox.placeholder.body">
          Its messages, who is answering and the controls to step in open here, beside the list.
        </p>
      }
    </div>
  `,
  styles: `
    :host {
      display: grid;
      block-size: 100%;
      place-items: center;
      background-color: var(--color-panel);
    }

    /* Beside the list, a solid panel of its own (the thread draws its own). */
    :host-context(.inbox.is-panes) {
      border: 1px solid var(--color-line);
      border-radius: var(--radius-panel);
    }

    .queue {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      inline-size: 100%;
      max-inline-size: 26rem;
      padding-block: var(--space-4);
      margin: var(--space-2) 0;
      border-block: 1px solid var(--color-line);
    }
    .queue div + div {
      border-inline-start: 1px solid var(--color-line);
    }
    dt {
      font: var(--text-small);
      color: var(--color-text-quiet);
      padding-inline: var(--space-3);
    }
    dd {
      font: var(--text-figure);
      margin: var(--space-1) 0 0;
      font-variant-numeric: tabular-nums;
    }
    .state-icon {
      color: var(--color-primary);
      background: var(--color-selected);
    }
    .inbox-placeholder {
      display: grid;
      justify-items: center;
      gap: var(--space-3);
      padding: var(--space-8);
      text-align: center;

      p {
        margin: 0;
      }
    }
  `,
})
export class InboxPlaceholder {
  protected readonly inbox = inject(InboxState);
  protected readonly queue = inject(ROUTER_OUTLET_DATA) as Signal<
    ReturnType<ConversationList['queue']>
  >;
}
