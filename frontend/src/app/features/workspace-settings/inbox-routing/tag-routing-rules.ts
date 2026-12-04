import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';

export interface TagRule {
  tag: string;
  channel: string;
  roleId: string;
  priority: number;
}
type Choice = { id: string; name: string };
const empty = (): TagRule => ({ tag: '', channel: '*', roleId: '', priority: 10 });

@Component({
  selector: 'app-tag-routing-rules',
  imports: [FormsModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './tag-routing-rules.html',
  styleUrl: './tag-routing-rules.scss',
})
export class TagRoutingRules {
  readonly tenant = input.required<string>();
  readonly teams = input.required<Choice[]>();
  readonly channels = input.required<Choice[]>();
  readonly rules = input.required<TagRule[]>();
  readonly updated = output<TagRule[]>();
  protected draft = empty();
  protected editing = false;
  protected readonly busy = signal(false);
  protected readonly notice = signal('');
  protected readonly error = signal('');
  protected readonly all = $localize`:@@tagRoute.all:All channels`;
  protected readonly editTitle = $localize`:@@tagRoute.edit:Edit rule`;
  protected readonly addTitle = $localize`:@@tagRoute.add:Add a routing rule`;
  private readonly http = inject(HttpClient);

  protected name(options: Choice[], id: string) {
    return options.find((option) => option.id === id)?.name ?? id;
  }
  protected validPriority() {
    return (
      Number.isInteger(this.draft.priority) &&
      this.draft.priority >= 1 &&
      this.draft.priority <= 100
    );
  }

  protected edit(rule: TagRule) {
    this.draft = { ...rule };
    this.editing = true;
    this.notice.set('');
    this.error.set('');
  }
  protected clear() {
    this.draft = empty();
    this.editing = false;
  }
  protected async change(remove?: TagRule) {
    if (this.busy()) return;
    this.busy.set(true);
    this.notice.set('');
    this.error.set('');
    const tenant = this.tenant();
    const base = `/api/tenants/${tenant}/conversations/routing`;
    const url = base + '/tag-rules';
    try {
      await firstValueFrom(
        remove
          ? this.http.delete<void>(url, { params: { tag: remove.tag, channel: remove.channel } })
          : this.http.put<void>(url, { ...this.draft, tag: this.draft.tag.trim() }),
      );
      const data = await firstValueFrom(this.http.get<{ tagRules: TagRule[] }>(base));
      if (this.tenant() !== tenant) return;
      this.updated.emit(data.tagRules);
      this.clear();
      this.notice.set(
        remove
          ? $localize`:@@tagRoute.removed:Rule removed.`
          : $localize`:@@routing.saved:Routing rule saved.`,
      );
    } catch (error) {
      if (this.tenant() === tenant) this.error.set(toApiError(error).message);
    } finally {
      if (this.tenant() === tenant) this.busy.set(false);
    }
  }
}
