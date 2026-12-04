import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  OnInit,
  afterNextRender,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { toApiError } from '@app/core/api/api-error';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { ConversationsApi, ConversationSummary, WorkspaceMember } from '../conversations-api';
import { customerLabelPlain } from '../customer-label';
import { memberName } from '../inbox-rows';

export interface AssignmentPage {
  readonly tenant: string;
  readonly rows: readonly ConversationSummary[];
}

interface AssignmentResult {
  readonly id: string;
  readonly name: string;
  readonly state: 'assigned' | 'stale' | 'refused' | 'unconfirmed';
  readonly detail?: string;
}

@Component({
  selector: 'app-bulk-assignment',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink],
  templateUrl: './bulk-assignment.html',
  styleUrl: './bulk-assignment.scss',
})
export class BulkAssignment implements OnInit {
  readonly page = input.required<AssignmentPage>();
  readonly done = output<void>();
  readonly processed = output<void>();
  private readonly api = inject(ConversationsApi);
  private readonly workspace = inject(WorkspaceContextService);
  private readonly lifecycle = inject(DestroyRef);
  private readonly heading = viewChild.required<ElementRef<HTMLElement>>('heading');

  protected readonly available = computed(() =>
    this.page().rows.filter((row) => row.etag && row.status === 'Open'),
  );
  protected readonly selected = signal<ReadonlySet<string>>(new Set());
  protected readonly members = signal<WorkspaceMember[]>([]);
  protected readonly target = signal('');
  protected readonly targetName = computed(() => {
    const member = this.members().find((m) => m.userId === this.target());
    return member ? memberName(member).text : '';
  });
  protected readonly memberState = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly running = signal(false);
  protected readonly finished = signal(false);
  protected readonly results = signal<readonly AssignmentResult[]>([]);
  protected readonly customerName = customerLabelPlain;
  protected readonly memberName = memberName;

  constructor() {
    afterNextRender(() => this.heading().nativeElement.focus());
  }
  ngOnInit(): void {
    void this.loadMembers();
  }

  protected async loadMembers(): Promise<void> {
    this.memberState.set('loading');
    try {
      const members = await firstValueFrom(this.api.assignees(this.page().tenant));
      this.members.set([...members]);
      this.memberState.set('ready');
    } catch {
      this.memberState.set('error');
    }
  }

  protected toggle(id: string): void {
    const next = new Set(this.selected());
    if (next.has(id)) next.delete(id);
    else next.add(id);
    this.selected.set(next);
  }
  protected selectPage(): void {
    this.selected.set(
      this.selected().size === this.available().length
        ? new Set()
        : new Set(this.available().map((row) => row.id)),
    );
  }

  protected async submit(): Promise<void> {
    if (this.running() || this.finished() || !this.targetName() || !this.selected().size) return;
    const tenant = this.page().tenant;
    const member = this.target();
    const rows = this.available().filter((row) => this.selected().has(row.id));
    this.running.set(true);
    try {
      for (const row of rows) {
        if (this.lifecycle.destroyed || tenant !== this.workspace.tenantId()) return;
        // The row and its strong ETag were captured together when the operator opened this page.
        // Never fetch a replacement version or replay a write after losing its confirmation.
        const result = await this.assignOne(tenant, member, row);
        this.results.update((previous) => [...previous, result]);
      }
      this.finished.set(true);
      this.processed.emit();
    } finally {
      this.running.set(false);
    }
  }

  private async assignOne(
    tenant: string,
    member: string,
    row: ConversationSummary,
  ): Promise<AssignmentResult> {
    const item = { id: row.id, name: customerLabelPlain(row.customer) };
    try {
      await firstValueFrom(this.api.assign(tenant, row.id, member, row.etag!));
      return { ...item, state: 'assigned' };
    } catch (error) {
      const failure = toApiError(error);
      if (failure.kind === 'stale') return { ...item, state: 'stale' };
      if (!failure.status || failure.status >= 500 || failure.kind === 'invalidResponse')
        return { ...item, state: 'unconfirmed' };
      return { ...item, state: 'refused', detail: failure.message };
    }
  }
}
