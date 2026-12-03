import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  effect,
  inject,
  input,
  signal,
  untracked,
} from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { InboxState } from '../inbox-state';

@Component({
  selector: 'app-conversation-tags',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './conversation-tags.html',
  styles: [
    `
      :host {
        display: block;
        padding: var(--space-2) var(--page-gutter);
        border-block-end: 1px solid var(--color-line);
      }
      .tags,
      form {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--space-2);
        margin-block: var(--space-2);
      }
      .tag {
        display: inline-flex;
        align-items: center;
        gap: var(--space-1);
        border: 1px solid var(--color-line);
        border-radius: var(--radius-input);
        padding-inline: var(--space-2);
      }
      input {
        flex: 1;
        min-inline-size: 8rem;
      }
      bdi {
        overflow-wrap: anywhere;
      }
    `,
  ],
})
export class ConversationTags {
  readonly conversationId = input.required<string>();
  readonly canEdit = input.required<boolean>();
  private readonly workspace = inject(WorkspaceContextService);
  private readonly http = inject(HttpClient);
  private readonly lifecycle = inject(DestroyRef);
  private readonly inbox = inject(InboxState, { optional: true });
  protected readonly open = signal(false);
  protected readonly tags = signal<string[]>([]);
  protected readonly ready = signal(false);
  protected readonly busy = signal(false);
  protected readonly failed = signal(false);
  protected readonly draft = signal('');
  private generation = 0;
  private url = '';

  constructor() {
    effect(() => {
      const id = this.conversationId(),
        tenant = this.workspace.tenantId(),
        open = this.open();
      untracked(() => {
        this.generation++;
        this.url = tenant ? `/api/tenants/${tenant}/conversations/${id}/tags` : '';
        this.tags.set([]);
        this.ready.set(false);
        this.failed.set(false);
        this.busy.set(false);
        this.draft.set('');
        if (open && this.url) void this.refresh();
      });
    });
  }

  protected async refresh(): Promise<void> {
    const generation = this.generation;
    try {
      const tags = await firstValueFrom(this.http.get<string[]>(this.url));
      if (generation !== this.generation || this.lifecycle.destroyed) return;
      this.tags.set(tags);
      this.ready.set(true);
      this.failed.set(false);
    } catch {
      if (generation === this.generation && !this.lifecycle.destroyed) this.failed.set(true);
    }
  }

  protected async change(name: string, remove: boolean): Promise<void> {
    name = name.trim();
    if (!name || this.busy() || !this.canEdit()) return;
    const generation = this.generation;
    this.busy.set(true);
    try {
      await firstValueFrom(
        remove
          ? this.http.delete(this.url, { params: { name } })
          : this.http.put(this.url, { name }),
      );
      this.inbox?.touched();
      if (generation !== this.generation || this.lifecycle.destroyed) return;
      this.draft.set('');
      await this.refresh();
    } catch {
      if (generation === this.generation && !this.lifecycle.destroyed) this.failed.set(true);
    } finally {
      if (generation === this.generation && !this.lifecycle.destroyed) this.busy.set(false);
    }
  }
}
