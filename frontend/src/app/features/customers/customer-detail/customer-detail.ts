import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  Injector,
  OnInit,
  afterNextRender,
  computed,
  inject,
  input,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { ApiError, toApiError } from '@app/core/api/api-error';
import { PermissionService } from '@app/core/authorization/permission-service';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { EmptyState } from '@app/shared/empty-state/empty-state';
import { PageHeader } from '@app/shared/page-header/page-header';
import { LocaleFormat } from '@app/core/i18n/locale-format';
import { HasUnsavedChanges, protectUnsavedChanges } from '@app/core/navigation/unsaved-changes';
import { ChannelBadge, channelWord } from '@app/shared/channel/channel-badge';
import { VoiceChip } from '@app/shared/voice/voice-chip';
import { Pagination } from '@app/shared/pagination/pagination';
import { Customer, CustomerRow, CustomersApi } from '../customers-api';
import { ConversationCustomer } from '@app/features/conversations/conversations-api';
import {
  CustomerLabel,
  customerLabel,
  customerLabelPlain,
} from '@app/features/conversations/customer-label';
import { asLabelled, conversationsPhrase, customerAvatar } from '../customer-words';
import { Radio } from '@app/shared/choice/choice';
import { Avatar } from '@app/shared/avatar/avatar';
import { CustomerStockAlert } from '../stock-alert/customer-stock-alert';

/** What tells one record apart from another in the merge step. */
export interface Distinction {
  readonly where: string;
  readonly firstSeen: string;
  /**
   * The record's short code, when its label does not already show it (a name,
   * or a WhatsApp customer labelled by the masked number); null when the label
   * carries it. One code per record, never two (Phase 38 note 15).
   */
  readonly code: string | null;
  /** All of it as one line, the code isolated left to right: the merge sentence. */
  readonly line: string;
}

/**
 * One customer: who they are, how they reach this workspace, and what they have
 * talked about.
 *
 * A manager confirms the two records before combining them. A recorded merge
 * can be reversed from the source record. A matching saved name across channels
 * is a prompt for the manager to verify the identity.
 *
 * <strong>Every value is escaped.</strong> A label is untrusted text and a
 * masked reference comes from a provider. Both are interpolated; there is no
 * `innerHTML` on this page.
 */
@Component({
  selector: 'app-customer-detail',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    Pagination,
    PageHeader,
    EmptyState,
    RouterLink,
    FormsModule,
    ChannelBadge,
    VoiceChip,
    CustomerLabel,
    Radio,
    Avatar,
    CustomerStockAlert,
  ],
  templateUrl: './customer-detail.html',
  styleUrl: './customer-detail.scss',
})
export class CustomerDetail implements OnInit, HasUnsavedChanges {
  private readonly locale = inject(LocaleFormat);

  private readonly api = inject(CustomersApi);
  private readonly workspace = inject(WorkspaceContextService);
  private readonly permissions = inject(PermissionService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  /** The summary panel's four fact tiles, while the customer is read. */
  protected readonly skeletonFacts = [0, 1, 2, 3];

  /** How many candidates the merge picker offers at a time. */
  protected readonly candidatePageSize = 20;
  protected readonly candidatePage = signal(1);
  protected readonly candidateTotal = signal(0);
  protected readonly candidateBusy = signal(false);
  private candidateRead = 0;

  /** From the route, through `withComponentInputBinding`. */
  readonly customerId = input.required<string>();

  protected readonly canView = computed(() => this.permissions.has('customers.view'));

  /** Whether this is the reader's to change. Viewing does not imply naming. */
  protected readonly canManage = computed(() => this.permissions.has('customers.manage'));
  protected readonly canViewMarketing = computed(() => this.permissions.has('marketing.view'));

  protected readonly loading = signal(true);
  protected readonly failure = signal<ApiError | null>(null);
  protected readonly customer = signal<Customer | null>(null);
  protected readonly version = signal('');

  /** The label being edited, which survives a failed save. */
  protected readonly draft = signal('');
  protected readonly saving = signal(false);
  protected readonly saved = signal(false);
  protected readonly saveFailure = signal<string | null>(null);

  /** Whether the merge step is open, and what it is aimed at. */
  protected readonly merging = signal(false);
  protected readonly candidates = signal<readonly CustomerRow[]>([]);
  protected readonly target = signal<CustomerRow | null>(null);
  protected readonly mergeFailure = signal<string | null>(null);
  protected readonly mergeRunning = signal(false);

  protected readonly tenantId = computed(() => this.workspace.tenantId() ?? '');

  /** True when this record has been combined into another. */
  protected readonly merged = computed(() => this.customer()?.mergedIntoCustomerId ?? null);

  /** Whether the label in the box differs from the one on the server. */
  protected readonly dirty = computed(
    () => this.draft().trim() !== (this.customer()?.displayName ?? ''),
  );

  /** The customer in the inbox's label shape: the server's code (BA-1), or null before the read. */
  protected readonly labelled = computed(() => {
    const person = this.customer();

    return person ? asLabelled(person) : null;
  });

  /** The large avatar's letters and badge, as the inbox's customer panel draws them. */
  protected readonly avatar = computed(() => {
    const labelled = this.labelled();
    const person = this.customer();

    return labelled && person ? customerAvatar(labelled, person.channels) : null;
  });

  /**
   * The customer's name or label as one string, in the reader's language, where
   * no markup can go: the page heading and the merge sentence.
   */
  protected readonly name = computed(() => {
    const labelled = this.labelled();

    return labelled ? customerLabelPlain(labelled) : $localize`:@@customers.one:Customer`;
  });

  protected readonly description = $localize`:@@customer.description:Who this is to your workspace, how they reach you, and what they have talked about.`;

  constructor() {
    // Closing or reloading the tab is the other way a typed name is lost.
    protectUnsavedChanges(() => this.hasUnsavedChanges());
  }

  /** A name typed and not saved, on a record that can still be named. */
  hasUnsavedChanges(): boolean {
    return this.canManage() && this.merged() === null && this.customer() !== null && this.dirty();
  }

  /**
   * Loads on init rather than in the constructor.
   *
   * The route binds `customerId` after construction, so a constructor that read
   * it would be reading an input nobody had set yet.
   */
  ngOnInit(): void {
    void this.load();
  }

  protected async reload(): Promise<void> {
    await this.load();
  }

  /** Saves the label, carrying the version the reader's copy was read at. */
  protected async save(): Promise<void> {
    const tenantId = this.tenantId();
    const customer = this.customer();

    if (tenantId === '' || customer === null || this.saving()) {
      return;
    }

    this.saving.set(true);
    this.saveFailure.set(null);
    this.saved.set(false);

    try {
      const next = await firstValueFrom(
        this.api.rename(
          tenantId,
          customer.id,
          this.draft().trim() === '' ? null : this.draft().trim(),
          this.version(),
        ),
      );

      this.apply(next.customer, next.version);
      this.saved.set(true);
    } catch (error: unknown) {
      // The draft is deliberately left alone. Somebody who lost a race has not
      // stopped wanting what they typed, and clearing the box would make them
      // type it again.
      this.saveFailure.set(this.describe(toApiError(error)));
    } finally {
      this.saving.set(false);
    }
  }

  /** Opens the merge step and loads a bounded list of candidates. */
  protected readonly undoPrompt = signal(false);

  protected async undoMerge(): Promise<void> {
    const id = this.customerId();
    if (!this.undoPrompt() || this.mergeRunning() || !this.customer()?.canUndoMerge) return;
    this.mergeRunning.set(true);
    this.mergeFailure.set(null);
    try {
      await firstValueFrom(this.api.undoMerge(this.tenantId(), id, this.version()));
      if (this.customerId() === id) {
        this.undoPrompt.set(false);
        await this.load();
      }
    } catch (error) {
      if (this.customerId() === id) this.mergeFailure.set(this.describe(toApiError(error)));
    } finally {
      this.mergeRunning.set(false);
    }
  }

  protected matchesAcrossChannels(row: CustomerRow): boolean {
    const current = this.customer();
    if (!current?.displayName || !row.displayName || current.channels.length === 0) return false;
    return (
      current.displayName.trim().normalize().toLowerCase() ===
        row.displayName.trim().normalize().toLowerCase() &&
      row.channels.some((channel) => !current.channels.includes(channel))
    );
  }

  protected async openMerge(): Promise<void> {
    this.merging.set(true);
    this.candidateTotal.set(0);
    this.candidatePage.set(1);
    await this.loadCandidates(1);
  }

  protected async loadCandidates(pageNumber: number): Promise<void> {
    const read = ++this.candidateRead;
    const source = this.customerId();
    this.candidates.set([]);
    this.mergeFailure.set(null);
    this.target.set(null);

    const tenantId = this.tenantId();

    if (tenantId === '') {
      return;
    }

    this.candidateBusy.set(true);
    try {
      const page = await firstValueFrom(
        this.api.list(tenantId, pageNumber, this.candidatePageSize),
      );
      if (
        read !== this.candidateRead ||
        source !== this.customerId() ||
        tenantId !== this.tenantId()
      )
        return;
      this.candidatePage.set(page.page);
      this.candidateTotal.set(page.totalCount);

      // Never this customer, and never a record that is already a tombstone: the
      // directory excludes merged records, so the only one to remove is this one.
      this.candidates.set(page.items.filter((row) => row.id !== this.customerId()));
      // The button that opened the picker has been replaced by it.
      this.focusAfterRender('.candidate input');
    } catch (error: unknown) {
      if (read === this.candidateRead) this.mergeFailure.set(this.describe(toApiError(error)));
    } finally {
      if (read === this.candidateRead) this.candidateBusy.set(false);
    }
  }

  protected closeMerge(): void {
    this.candidateRead++;
    this.candidateBusy.set(false);
    this.merging.set(false);
    this.target.set(null);
    this.mergeFailure.set(null);
    this.focusAfterRender('[data-testid="open-merge"]');
  }

  protected choose(candidate: CustomerRow): void {
    this.target.set(candidate);
  }

  /** Performs the merge, after the reader has confirmed it in words. */
  protected async confirmMerge(): Promise<void> {
    const tenantId = this.tenantId();
    const target = this.target();

    if (tenantId === '' || target === null || this.mergeRunning()) {
      return;
    }

    this.mergeRunning.set(true);
    this.mergeFailure.set(null);

    try {
      await firstValueFrom(this.api.merge(tenantId, this.customerId(), target.id, this.version()));

      this.closeMerge();

      await this.load();
      // This page is now the tombstone; the notice saying where the history went
      // is what the reader needs next.
      this.focusAfterRender('[data-testid="merged-notice"]');
    } catch (error: unknown) {
      this.mergeFailure.set(this.describe(toApiError(error)));
      // The confirm button was disabled while it ran, which dropped focus.
      this.focusAfterRender('[data-testid="merge-failure"]');
    } finally {
      this.mergeRunning.set(false);
    }
  }

  private focusAfterRender(selector: string): void {
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus(), {
      injector: this.injector,
    });
  }

  protected date(value: string): string {
    return this.locale.date(value, 'dateTime');
  }

  protected conversations(count: number): string {
    return conversationsPhrase(this.locale.language, count);
  }

  /** "This customer has 2 conversations.", for a reader who may not see them. */
  protected historyCount(count: number): string {
    const phrase = this.conversations(count);

    return $localize`:@@customer.history.count:This customer has ${phrase}:count:.`;
  }

  /** A merge candidate in the inbox's label shape (BA-1). */
  protected labelOf(row: CustomerRow): ConversationCustomer {
    return asLabelled(row);
  }

  /** A merge candidate's name or label as one string, for the merge sentence. */
  protected customerName(row: CustomerRow): string {
    return customerLabelPlain(asLabelled(row));
  }

  /** Open or closed, as a word, for the history list. */
  protected statusWord(status: string): string {
    switch (status) {
      case 'Open':
        return $localize`:@@conversation.status.open:Open`;
      case 'Closed':
        return $localize`:@@conversation.status.closed:Closed`;
      default:
        return status;
    }
  }

  /**
   * What tells one candidate apart from another.
   *
   * <strong>Found in the browser.</strong> Two unnamed website visitors both
   * render as "Anonymous visitor", so the merge picker offered a choice between
   * two identical rows for an operation that cannot be undone. The channels
   * somebody used and when the workspace first heard from them are the only
   * distinguishing facts the platform actually holds, so they are the ones shown
   * — never a guess, and never anything taken from what was said.
   *
   * Found again in Phase 33.5: visitors who arrived on the same day still read
   * identically, so "first seen" is to the minute. Since Phase 39.6a (note 15)
   * each record shows one code, its short code, the one every customer screen
   * uses: in the label for an unnamed visitor, after the facts otherwise. The
   * second code (the end of the record's id, "ref.") is gone.
   */
  protected distinguish(row: CustomerRow | Customer): Distinction {
    const where =
      row.channels.length === 0
        ? $localize`:@@customer.noChannel:No channel`
        : row.channels.map((channel) => channelWord(channel)).join($localize`:@@list.separator:, `);
    const date = this.date(row.createdAt);
    const firstSeen = $localize`:@@customer.firstSeenOn:first seen ${date}:date:`;
    const label = customerLabel(asLabelled(row));
    const code = label.kind === 'label' && label.code === row.shortCode ? null : row.shortCode;
    // The code is isolated left to right inside a sentence of either direction
    // (U+2066 ... U+2069), as <bdi dir="ltr"> does in the candidate list.
    const line =
      code === null ? `${where} · ${firstSeen}` : `${where} · ${firstSeen} · \u2066${code}\u2069`;

    return { where, firstSeen, code, line };
  }

  /**
   * A refusal in the reader's terms.
   *
   * The two that matter are a lost race and a record that has already been
   * combined. Both are ordinary things rather than errors, and both have a next
   * step, so both say what it is.
   */
  private describe(error: ApiError): string {
    if (error.kind === 'stale') {
      return $localize`:@@customer.failure.stale:Somebody else changed this customer while you were editing. Reload the page and apply your change again — nothing you typed has been lost.`;
    }

    if (error.kind === 'conflict') {
      return $localize`:@@customer.failure.merged:This customer has already been combined with another one. Reload the page to see where their history went.`;
    }

    if (error.kind === 'preconditionRequired') {
      return $localize`:@@customer.failure.outOfDate:This page is out of date. Reload it and try again.`;
    }

    return error.message || $localize`:@@customer.failure.unknown:That could not be saved.`;
  }

  private apply(customer: Customer, version: string): void {
    this.customer.set(customer);
    this.version.set(version);
    this.draft.set(customer.displayName ?? '');
  }

  private async load(): Promise<void> {
    if (!this.canView()) {
      this.loading.set(false);

      return;
    }

    const tenantId = this.tenantId();

    if (tenantId === '') {
      this.loading.set(false);

      return;
    }

    try {
      const found = await firstValueFrom(this.api.get(tenantId, this.customerId()));

      this.apply(found.customer, found.version);
      this.undoPrompt.set(false);
      this.failure.set(null);
      this.saveFailure.set(null);
      this.saved.set(false);
    } catch (error: unknown) {
      this.failure.set(toApiError(error));
    } finally {
      this.loading.set(false);
    }
  }
}
