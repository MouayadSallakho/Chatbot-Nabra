import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { ConversationView } from '../conversations-api';

export interface ViewFields {
  term: string | null;
  channel: string | null;
  status: string | null;
  tag: string | null;
  unassignedReason?: string | null;
  assignee: string | null;
  from: string | null;
  through: string | null;
}
export interface SavedView extends ViewFields {
  name: string;
  view: ConversationView;
}

@Component({
  selector: 'app-saved-inbox-views',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './saved-inbox-views.html',
  styles: [
    `
      :host {
        display: block;
        margin-block: var(--space-2);
      }
      .saved-row,
      form {
        display: flex;
        align-items: center;
        gap: var(--space-2);
        margin-block: var(--space-2);
      }
      .saved-row {
        justify-content: space-between;
      }
      input {
        min-inline-size: 0;
      }
      bdi {
        overflow-wrap: anywhere;
      }
    `,
  ],
})
export class SavedInboxViews {
  readonly fields = input.required<ViewFields>();
  readonly view = input.required<ConversationView>();
  readonly applied = output<SavedView>();
  private readonly workspace = inject(WorkspaceContextService);
  private readonly http = inject(HttpClient);
  private readonly lifecycle = inject(DestroyRef);
  protected readonly open = signal(false);
  protected readonly items = signal<SavedView[]>([]);
  protected readonly name = signal('');
  protected readonly busy = signal(false);
  protected readonly failed = signal(false);
  protected readonly loaded = signal(false);
  private generation = 0;
  private url = '';

  constructor() {
    effect(() => {
      const tenant = this.workspace.tenantId(),
        open = this.open();
      untracked(() => {
        this.generation++;
        this.url = tenant ? `/api/tenants/${tenant}/conversations/saved-views` : '';
        this.items.set([]);
        this.name.set('');
        this.failed.set(false);
        this.loaded.set(false);
        this.busy.set(false);
        if (open && this.url) void this.refresh();
      });
    });
  }
  protected matches(item: SavedView): boolean {
    const current = this.fields();
    return (
      this.view() === item.view &&
      (
        [
          'term',
          'channel',
          'status',
          'assignee',
          'tag',
          'unassignedReason',
          'from',
          'through',
        ] as const
      ).every((key) => (current[key] || '') === (item[key] || ''))
    );
  }

  protected async refresh(): Promise<void> {
    const generation = this.generation;
    try {
      const items = await firstValueFrom(this.http.get<SavedView[]>(this.url));
      if (generation !== this.generation || this.lifecycle.destroyed) return;
      this.items.set(items);
      this.loaded.set(true);
      this.failed.set(false);
    } catch {
      if (generation === this.generation && !this.lifecycle.destroyed) this.failed.set(true);
    }
  }
  protected async saveOrRemove(remove?: SavedView): Promise<void> {
    const name = remove?.name ?? this.name().trim();
    if (!name || this.busy()) return;
    const generation = this.generation;
    this.busy.set(true);
    try {
      await firstValueFrom(
        remove
          ? this.http.delete(this.url, { params: { name } })
          : this.http.put(this.url, { ...this.fields(), view: this.view(), name }),
      );
      if (generation !== this.generation || this.lifecycle.destroyed) return;
      this.name.set('');
      await this.refresh();
    } catch {
      if (generation === this.generation && !this.lifecycle.destroyed) this.failed.set(true);
    } finally {
      if (generation === this.generation && !this.lifecycle.destroyed) this.busy.set(false);
    }
  }
}
