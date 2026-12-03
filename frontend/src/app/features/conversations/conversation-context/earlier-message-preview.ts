import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { ConversationsApi } from '../conversations-api';

@Component({
  selector: 'app-earlier-message-preview',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div role="status" class="context-hint" data-testid="earlier-preview">
      @if (loading()) {
        <span i18n="@@earlierPreview.loading">Loading the first message…</span>
      } @else if (failed()) {
        <span i18n="@@earlierPreview.failed">Could not load the first message.</span>
        <button
          type="button"
          class="btn btn-quiet btn-sm"
          (click)="retry()"
          i18n="@@inbox.tryAgain"
        >
          Try again
        </button>
      } @else if (excerpt()) {
        <bdi>{{ excerpt() }}</bdi>
      } @else {
        <span i18n="@@earlierPreview.empty">No text in the first message.</span>
      }
    </div>
  `,
  styles: [':host { display: block; overflow-wrap: anywhere; }'],
})
export class EarlierMessagePreview {
  readonly conversationId = input.required<string>();
  private readonly workspace = inject(WorkspaceContextService);
  private readonly api = inject(ConversationsApi);
  private readonly attempt = signal(0);
  protected readonly loading = signal(true);
  protected readonly failed = signal(false);
  protected readonly excerpt = signal('');

  constructor() {
    effect((cleanup) => {
      const tenant = this.workspace.tenantId();
      const id = this.conversationId();
      this.attempt();
      this.loading.set(!!tenant);
      this.failed.set(false);
      this.excerpt.set('');
      if (!tenant) return;
      const request = this.api.messages(tenant, id, null, 1).subscribe({
        next: (page) => {
          const line = (page.items[0]?.text ?? '').trim().split(/\r?\n/, 1)[0].trim();
          const chars = Array.from(line);
          this.excerpt.set(chars.length > 120 ? chars.slice(0, 120).join('') + '…' : line);
          this.loading.set(false);
        },
        error: () => {
          this.loading.set(false);
          this.failed.set(true);
        },
      });
      cleanup(() => request.unsubscribe());
    });
  }

  protected retry(): void {
    this.attempt.update((value) => value + 1);
  }
}
