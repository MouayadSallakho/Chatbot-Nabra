import {
  ChangeDetectionStrategy,
  Component,
  computed,
  inject,
  input,
  linkedSignal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { ApiError, toApiError } from '@app/core/api/api-error';
import { Versioned } from '@app/core/api/versioned';
import { PermissionService } from '@app/core/authorization/permission-service';
import { ToastService } from '@app/core/feedback/toast-service';
import { LocalNumberPipe } from '@app/core/i18n/locale-pipes';
import { RELOAD_REPLACES_CHANGES_QUESTION } from '@app/core/navigation/unsaved-changes';
import { Icon } from '@app/shared/icon/icon';
import { AiAgentApi } from '../ai-agent-api';
import { ExperienceResults } from './experience-results';
import { TimingPreview } from './timing-preview';
import {
  AgentExperienceRead,
  ExperienceSettings,
  modeNames,
  PacingMode,
  styleFields,
  TimeKey,
  timeBounds,
  timeValid,
  timingFields,
  validSettings,
  withMode,
} from './experience-settings';

@Component({
  selector: 'app-agent-experience',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, Icon, LocalNumberPipe, TimingPreview, ExperienceResults],
  templateUrl: './agent-experience.html',
  styleUrl: './agent-experience.scss',
})
export class AgentExperience {
  private readonly api = inject(AiAgentApi);
  private readonly toasts = inject(ToastService);
  private readonly permissions = inject(PermissionService);
  readonly tenantId = input.required<string>();
  readonly aiAgentId = input.required<string>();
  protected readonly allowed = computed(() => this.permissions.has('ai-agents.edit'));
  protected readonly canReadMetrics = computed(() => this.permissions.has('analytics.view'));
  private readonly scope = computed(() => ({
    tenant: this.tenantId(),
    agent: this.aiAgentId(),
    allowed: this.allowed(),
  }));

  // A new tenant, agent or permission scope must never inherit an in-flight response or draft.
  protected readonly open = linkedSignal({ source: this.scope, computation: () => false });
  protected readonly busy = linkedSignal({
    source: this.scope,
    computation: (): 'loading' | 'saving' | null => null,
  });
  protected readonly error = linkedSignal({
    source: this.scope,
    computation: (): ApiError | null => null,
  });
  protected readonly saved = linkedSignal({
    source: this.scope,
    computation: (): Versioned<AgentExperienceRead> | null => null,
  });
  protected readonly draft = linkedSignal(() => this.saved()?.value.settings ?? null);
  // An untouched agent has instant defaults without observations. Opting in is
  // an explicit save even when the editor wants to keep those exact defaults.
  protected readonly firstInstantSave = computed(
    () => this.saved()?.value.configured === false && this.draft()?.mode === 'instant',
  );
  protected readonly measureInstant = linkedSignal({
    source: this.firstInstantSave,
    computation: () => false,
  });
  readonly dirty = computed(() => {
    const draft = this.draft();
    const original = this.saved()?.value.settings;
    return (
      !!draft &&
      !!original &&
      ((this.firstInstantSave() && this.measureInstant()) ||
        (Object.keys(original) as (keyof ExperienceSettings)[]).some(
          (k) => draft[k] !== original[k],
        ))
    );
  });
  // A failed attempt to reload must never make the rejected tag usable again.
  protected readonly stale = linkedSignal({ source: this.scope, computation: () => false });
  protected readonly enablingComparison = computed(
    () => this.draft()?.mode === 'compare' && this.saved()?.value.settings.mode !== 'compare',
  );
  protected readonly confirmed = linkedSignal({
    source: this.enablingComparison,
    computation: () => false,
  });
  protected readonly canSave = computed(() => {
    const current = this.draft();
    return (
      this.allowed() &&
      this.dirty() &&
      !this.busy() &&
      !this.stale() &&
      (!this.firstInstantSave() || this.measureInstant()) &&
      (!this.enablingComparison() || this.confirmed()) &&
      !!current &&
      validSettings(current)
    );
  });
  protected readonly timingFields = timingFields;
  protected readonly bounds = timeBounds;
  protected readonly validTime = timeValid;
  protected readonly validSettings = validSettings;
  protected readonly styleFields = styleFields;
  protected readonly modes = [
    {
      value: 'instant',
      title: modeNames.instant,
      description: $localize`:@@experience.instantHint:Respond to each message without a listening pause.`,
    },
    {
      value: 'natural',
      title: modeNames.natural,
      description: $localize`:@@experience.naturalHint:Wait briefly for more detail, then answer the messages together.`,
    },
    {
      value: 'detailed',
      title: modeNames.detailed,
      description: $localize`:@@experience.detailedHint:Give visitors a longer pause to explain a complex request.`,
    },
    {
      value: 'custom',
      title: modeNames.custom,
      description: $localize`:@@experience.customHint:Choose how long the agent listens and how much extra time it can add.`,
    },
    {
      value: 'compare',
      title: modeNames.compare,
      description: $localize`:@@experience.compareHint:Each website conversation keeps one version during the comparison. Visitors get instant replies, timing alone or timing with your reply style.`,
    },
  ] as const;
  protected readonly description = computed(
    () => this.modes.find((x) => x.value === this.draft()?.mode)?.description,
  );

  protected toggle(): void {
    this.open.update((v) => !v);
    if (this.open() && !this.saved() && !this.busy()) void this.load();
  }

  protected async load(): Promise<void> {
    const scope = this.scope();
    if (!scope.allowed || this.busy()) return;
    if (this.dirty() && !globalThis.confirm(RELOAD_REPLACES_CHANGES_QUESTION)) return;
    this.busy.set('loading');
    try {
      const result = await firstValueFrom(this.api.experience(scope.tenant, scope.agent));
      if (this.scope() === scope) {
        this.saved.set(result);
        this.error.set(null);
        this.stale.set(false);
      }
    } catch (e) {
      if (this.scope() === scope) this.error.set(toApiError(e));
    } finally {
      if (this.scope() === scope) this.busy.set(null);
    }
  }

  protected selectMode(mode: PacingMode): void {
    const settings = this.draft();
    if (!settings) return;
    const updated = withMode(settings, mode);
    this.draft.set(mode === 'instant' ? this.restoreGapIfInvalid(updated) : updated);
  }

  protected toggleSplit(splitReplies: boolean): void {
    const settings = this.draft();
    if (!settings) return;
    this.draft.set({ ...this.restoreGapIfInvalid(settings), splitReplies });
  }

  private restoreGapIfInvalid(settings: ExperienceSettings): ExperienceSettings {
    if (timeValid(settings, 'bubbleGapMs')) return settings;
    return { ...settings, bubbleGapMs: this.saved()!.value.settings.bubbleGapMs };
  }

  protected editTime(key: TimeKey, seconds: number | null): void {
    // Retain blank and out-of-range values as invalid, never silently save a clamped delay.
    const millis = seconds === null ? NaN : Number((seconds * 1000).toFixed(8));
    this.edit({ [key]: millis });
  }

  protected edit(change: Partial<ExperienceSettings>): void {
    this.draft.update((s) => (s ? { ...s, ...change } : s));
  }

  protected editStyle(key: (typeof styleFields)[number]['key'], value: string): void {
    this.edit({ [key]: value });
  }

  protected discard(): void {
    this.draft.set(this.saved()?.value.settings ?? null);
    this.measureInstant.set(false);
    this.confirmed.set(false);
    if (!this.stale()) this.error.set(null);
  }

  protected async save(): Promise<void> {
    const original = this.saved();
    const draft = this.draft();
    const scope = this.scope();
    if (!original || !draft || !this.canSave()) return;
    this.busy.set('saving');
    try {
      const result = await firstValueFrom(
        this.api.updateExperience(scope.tenant, scope.agent, draft, original.etag),
      );
      if (this.scope() === scope) {
        this.saved.set(result);
        this.error.set(null);
        this.toasts.success($localize`:@@experience.saved:Website conversation settings saved.`);
      }
    } catch (e) {
      if (this.scope() === scope) {
        const error = toApiError(e);
        this.error.set(error);
        if (error.kind === 'stale' || error.kind === 'preconditionRequired') this.stale.set(true);
      }
    } finally {
      if (this.scope() === scope) this.busy.set(null);
    }
  }
}
