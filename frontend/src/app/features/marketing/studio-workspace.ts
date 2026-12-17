import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  inject,
  input,
  OnInit,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { PermissionService } from '@app/core/authorization/permission-service';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { toApiError } from '@app/core/api/api-error';
import { Icon } from '@app/shared/icon/icon';
import { IconName } from '@app/shared/icon/icon-paths';
import { PageHeader } from '@app/shared/page-header/page-header';
import { Campaign, Journey, StudioApi, StudioSettings } from './studio-api';
import { CampaignEditor } from './campaign-editor';
import { CampaignReview } from './campaign-review';
import { StudioEvents } from './studio-events';
import { words } from './studio-words';
import { channelLabel } from './journey-words';
import { studioLabel } from './journey-labels';

@Component({
  selector: 'app-studio-workspace',
  imports: [
    Icon,
    FormsModule,
    PageHeader,
    RouterLink,
    CampaignEditor,
    CampaignReview,
    StudioEvents,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './studio-workspace.html',
  styleUrls: ['./studio.scss', './journey-gallery.scss'],
})
export class StudioWorkspace implements OnInit {
  readonly tenant = input.required<string>();
  protected readonly permissions = inject(PermissionService);
  protected readonly locale = inject(LocaleFormat);
  private readonly api = inject(StudioApi);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly life = inject(DestroyRef);
  protected readonly w = words;
  protected readonly channel = channelLabel;
  protected readonly label = studioLabel;
  protected readonly view = signal<'list' | 'editor' | 'review' | 'events' | 'control'>('list');
  protected readonly list = signal<Campaign[]>([]);
  protected readonly journeys = signal<Journey[]>([]);
  protected readonly selected = signal<Campaign | null>(null);
  protected readonly busy = signal(false);
  protected readonly stopped = signal(false);
  protected readonly confirmStop = signal(false);
  protected readonly error = signal('');
  protected readonly ready = signal(false);
  protected eventMember: string | null = null;
  protected policy: StudioSettings = {
    stopped: false,
    frequencyCap: 10,
    channelCap: 5,
    dailyBudgetMinor: null,
    currency: 'USD',
  };
  protected readonly policySaved = signal(false);
  ngOnInit() {
    void this.load(true);
  }
  protected async load(restore = false) {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const [journeys, campaigns, settings] = await Promise.all([
        this.api.catalog(this.tenant()),
        this.api.campaigns(this.tenant()),
        this.api.settings(this.tenant()),
      ]);
      this.policy = { ...settings };
      this.journeys.set(journeys);
      this.list.set(campaigns);
      this.stopped.set(settings.stopped);
      this.ready.set(true);
      const query = this.route.snapshot.queryParamMap;
      if (restore && query.get('workspace') === this.tenant() && query.get('campaign')) {
        const id = query.get('campaign')!;
        const result =
          campaigns.find((c) => c.id === id) ?? (await this.api.campaign(this.tenant(), id));
        this.selected.set(result);
        this.view.set('review');
      }
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  protected name(key: string) {
    const j = this.journeys().find((x) => x.key === key);
    return j ? (this.locale.language === 'ar' ? j.titleAr : j.titleEn) : key;
  }
  protected attributionDays(key: string) {
    return this.journeys().find((j) => j.key === key)?.attributionDays ?? 7;
  }
  protected section(view: 'list' | 'events' | 'control') {
    if (view === 'events') this.selected.set(null);
    this.view.set(view);
    this.policySaved.set(false);
    this.confirmStop.set(false);
    this.error.set('');
    this.eventMember = null;
    this.bookmark(null);
  }
  protected open(c: Campaign) {
    this.selected.set(c);
    this.view.set('review');
    this.bookmark(c.id);
  }
  protected startingJourney?: string;
  protected readonly glyphs: Readonly<Partial<Record<string, IconName>>> = {
    'back-in-stock': 'bell',
    'abandoned-cart': 'billing',
    'welcome-offer': 'ai',
    'seasonal-launch': 'campaigns',
    replenishment: 'refresh',
    'win-back': 'customers',
    'booking-waitlist': 'calendar',
    'travel-quote': 'website',
    'booking-reminder': 'clock',
    'instagram-comment': 'instagram',
    'messenger-ad': 'messenger',
    'support-feedback': 'conversations',
  };
  protected edit(c: Campaign | null, journey?: string) {
    this.startingJourney = journey;
    this.selected.set(c);
    this.view.set('editor');
    this.bookmark(c?.id ?? null);
  }
  protected saved(c: Campaign) {
    this.update(c);
    this.open(c);
  }
  protected update(c: Campaign) {
    this.list.update((rows) => [c, ...rows.filter((row) => row.id !== c.id)]);
    this.selected.set(c);
  }
  protected eventsFor(customerId: string | null) {
    this.view.set('events');
    this.eventMember = customerId;
  }
  protected async toggleStop() {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const response = await this.api.stop(this.tenant(), !this.stopped());
      this.stopped.set(response.stopped);
      this.policy.stopped = response.stopped;
      this.confirmStop.set(false);
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  protected async savePolicy() {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    this.policySaved.set(false);
    try {
      const saved = await this.api.policy(this.tenant(), {
        ...this.policy,
        stopped: this.stopped(),
      });
      this.stopped.set(saved.stopped);
      this.policy = { ...saved };
      this.policySaved.set(true);
    } catch (error) {
      this.error.set(toApiError(error).message);
    } finally {
      this.busy.set(false);
    }
  }
  private bookmark(id: string | null) {
    if (this.life.destroyed) return;
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { workspace: id ? this.tenant() : null, campaign: id },
      queryParamsHandling: 'merge',
      replaceUrl: true,
    });
  }
}
