import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  computed,
  effect,
  inject,
  input,
  linkedSignal,
  signal,
} from '@angular/core';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';

interface Assignment {
  id: number;
  occurredAt: string;
  source: 'intent' | 'tag' | 'language' | 'firstMessage';
  match: string | null;
  afterHours: boolean;
  team: string;
  member: string;
}
interface HistoryPage {
  items: Assignment[];
  nextBefore: number | null;
}

@Component({
  selector: 'app-assignment-history',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './assignment-history.html',
  styleUrl: './assignment-history.scss',
})
export class AssignmentHistory {
  readonly conversationId = input.required<string>();
  readonly assignedMember = input.required<string | null>();
  protected readonly format = inject(LocaleFormat);
  private readonly workspace = inject(WorkspaceContextService);
  private readonly http = inject(HttpClient);
  private readonly endpoint = computed(() => {
    const tenant = this.workspace.tenantId();
    return tenant
      ? `/api/tenants/${tenant}/conversations/${this.conversationId()}/assignment-history`
      : null;
  });
  protected readonly before = linkedSignal<string | null, number | null>({
    source: this.endpoint,
    computation: () => null,
  });
  protected readonly revision = signal(0);
  protected readonly page = signal<HistoryPage | null>(null);
  protected readonly failed = signal(false);

  constructor() {
    effect((cleanup) => {
      const url = this.endpoint();
      const before = this.before();
      this.revision();
      if (before === null) this.assignedMember();
      this.page.set(null);
      this.failed.set(false);
      if (!url) return;
      const request = this.http
        .get<HistoryPage>(url, { params: before === null ? {} : { before } })
        .subscribe({ next: (page) => this.page.set(page), error: () => this.failed.set(true) });
      cleanup(() => request.unsubscribe());
    });
  }

  protected reason(entry: Assignment) {
    if (entry.source === 'tag')
      return $localize`:@@assignmentHistory.tag:Matched tag “${entry.match}:tag:”.`;
    if (entry.source === 'intent' && entry.match === 'delivery')
      return $localize`:@@assignmentHistory.delivery:The first message asked about delivery or tracking.`;
    if (entry.source === 'intent' && entry.match === 'billing')
      return $localize`:@@assignmentHistory.billing:The first message asked about billing or payments.`;
    if (entry.source === 'language' && entry.match === 'ar')
      return $localize`:@@assignmentHistory.ar:The first message matched this channel’s Arabic rule.`;
    if (entry.source === 'language' && entry.match === 'en')
      return $localize`:@@assignmentHistory.en:The first message matched this channel’s English rule.`;
    return $localize`:@@assignmentHistory.first:The first customer message arrived.`;
  }
  protected refresh() {
    this.revision.update((n) => n + 1);
  }
}
