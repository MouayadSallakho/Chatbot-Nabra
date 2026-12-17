import {
  ChangeDetectionStrategy,
  Component,
  DOCUMENT,
  inject,
  input,
  output,
  viewChild,
} from '@angular/core';
import { Icon } from '@app/shared/icon/icon';
import { Tooltip } from '@app/shared/tooltip/tooltip';
import { isApplePlatform, shortcutAria, shortcutLabel } from '@app/layout/command-palette/shortcut';
import { NotificationBell } from '@app/layout/notification-bell/notification-bell';
import { BrandMark } from '@app/shared/brand-mark/brand-mark';

@Component({
  selector: 'app-sidebar-head',
  imports: [BrandMark, Icon, Tooltip, NotificationBell],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './sidebar-head.html',
  styleUrl: './sidebar-head.scss',
})
export class SidebarHead {
  readonly collapsed = input.required<boolean>();
  readonly paletteOpen = input.required<boolean>();
  readonly toggleRequested = output<void>();
  readonly paletteRequested = output<void>();
  readonly bell = viewChild.required(NotificationBell);
  private readonly apple = isApplePlatform(inject(DOCUMENT).defaultView?.navigator);

  protected readonly expandLabel = $localize`:@@nav.expandSidebar:Expand sidebar`;
  protected readonly collapseLabel = $localize`:@@nav.collapseSidebar:Collapse sidebar`;
  protected readonly shortcut = shortcutLabel(this.apple);
  protected readonly shortcutAria = shortcutAria(this.apple);

  protected readonly paletteName = $localize`:@@shell.paletteTrigger:Search or jump to…`;
}
