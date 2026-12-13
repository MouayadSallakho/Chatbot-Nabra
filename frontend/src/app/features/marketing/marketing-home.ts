import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { PermissionService } from '@app/core/authorization/permission-service';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { PageHeader } from '@app/shared/page-header/page-header';
import { StudioApi } from './studio-api';
import { StudioWorkspace } from './studio-workspace';
import { words } from './studio-words';

@Component({
  selector: 'app-marketing-home',
  imports: [StudioWorkspace, PageHeader],
  providers: [StudioApi],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="page">
      @for (scope of scopes(); track scope.id) {
        <app-studio-workspace [tenant]="scope.id" />
      } @empty {
        <app-page-header [heading]="w.heading" [description]="w.denied" />
      }
    </div>
  `,
})
export class MarketingHome {
  private readonly workspace = inject(WorkspaceContextService);
  private readonly permissions = inject(PermissionService);
  protected readonly w = words;
  protected readonly scopes = computed(() => {
    const id = this.workspace.tenantId();
    return id &&
      this.permissions.tenantId() === id &&
      this.permissions.has('customers.view') &&
      this.permissions.has('marketing.view')
      ? [{ id }]
      : [];
  });
}
