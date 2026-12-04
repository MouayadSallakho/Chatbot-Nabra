import {
  ChangeDetectionStrategy,
  Component,
  computed,
  inject,
  input,
  linkedSignal,
  output,
} from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import type { UnassignedRoutingAttempt } from '../conversations-api';

interface Preview {
  version: number;
  destination: { roleId: string; userId: string; team: string; member: string } | null;
}

type ReviewState =
  | { kind: 'ready'; preview: Preview }
  | { kind: 'idle' | 'busy' | 'changed' | 'failed' | 'assigned' };

@Component({
  selector: 'app-unassigned-routing',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './unassigned-routing.html',
  styleUrl: './unassigned-routing.scss',
})
export class UnassignedRouting {
  readonly attempt = input.required<UnassignedRoutingAttempt>();
  readonly conversationId = input.required<string>();
  readonly canAssign = input.required<boolean>();
  readonly assigned = output<void>();
  private readonly workspace = inject(WorkspaceContextService);
  private readonly http = inject(HttpClient);
  private readonly endpoint = computed(() => {
    const tenant = this.workspace.tenantId();
    return tenant && this.canAssign()
      ? '/api/tenants/' + tenant + '/conversations/' + this.conversationId()
      : null;
  });
  protected readonly state = linkedSignal<ReviewState>(() => {
    this.endpoint();
    this.attempt().occurredAt;
    return { kind: 'idle' };
  });

  protected async review(confirm?: Preview): Promise<void> {
    const url = this.endpoint();
    if (!url || this.state().kind === 'busy') return;
    const pending = { kind: 'busy' } as const;
    this.state.set(pending);
    try {
      if (confirm?.destination) {
        const { roleId, userId } = confirm.destination;
        await firstValueFrom(
          this.http.post(url + '/routing-confirmation', {
            version: confirm.version,
            roleId,
            userId,
          }),
        );
        if (this.state() === pending) {
          this.state.set({ kind: 'assigned' });
          this.assigned.emit();
        }
      } else {
        const preview = await firstValueFrom(this.http.get<Preview>(url + '/routing-preview'));
        if (this.state() === pending) this.state.set({ kind: 'ready', preview });
      }
    } catch (error) {
      if (this.state() === pending) {
        const changed = error instanceof HttpErrorResponse && [404, 409].includes(error.status);
        this.state.set({ kind: changed ? 'changed' : 'failed' });
      }
    }
  }

  protected readonly format = inject(LocaleFormat);
}
