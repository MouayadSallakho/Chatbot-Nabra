import { computed, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import type { ApiError } from '@app/core/api/api-error';
import type { ChatHandling, ChatMessage, ChatMessagePage, ChatTurn } from './hosted-chat-api';
import { mergeTurn } from './merge-turn';
import { VisitorDelivery } from './visitor-delivery';

type Submission = { clientMessageId: string; revision: number | null };
type Rating = { messageId: string; status: 'saving' | 'saved' | 'failed' };
type ReadPage = (clientMessageId?: string, after?: number) => Observable<ChatMessagePage>;

/** One instance per visitor component. No transcript or pending draft is shared between chats. */
export class VisitorTranscript {
  readonly messages = signal<readonly ChatMessage[]>([]);
  readonly delivery = new VisitorDelivery(this);
  readonly visibleMessages = computed(() => this.delivery.display(this.messages()));
  readonly handling = signal<ChatHandling>('Ai');
  readonly draft = signal('');
  readonly failure = signal<ApiError | null>(null);

  readonly offline = signal(!navigator.onLine);
  readonly blockedFile = signal(false);
  readonly requestingStaff = signal(false);
  readonly lastReply = computed(() => {
    const messages = this.messages();
    for (let i = messages.length - 1; i >= 0; i--) {
      const row = messages[i];
      if (row.sender === 'AiAgent' || row.sender === 'HumanAgent') return row.id;
    }
    return null;
  });
  private readonly rating = signal<Rating | null>(null);
  readonly ratingStatus = computed(() => {
    const rating = this.rating();
    return rating?.messageId === this.lastReply() ? rating?.status : null;
  });

  private revision = 0;
  private draftRetry: Submission | null = null;
  private staffRetry: Submission | null = null;
  private unconfirmed: Submission | null = null;
  private sequence = 0;
  private applied = 0;
  // Only fully read pages are stable. New events re-read the mutable tail.
  private prefix: { after: number; items: readonly ChatMessage[] } | null = null;

  preventFiles(event: DragEvent | ClipboardEvent): void {
    const data = 'clipboardData' in event ? event.clipboardData : event.dataTransfer;
    if (!data || (!data.files?.length && !data.types?.includes('Files'))) return;
    event.preventDefault();
    if (event.type !== 'dragover') this.blockedFile.set(true);
  }

  async rate(send: (messageId: string) => Observable<void>): Promise<void> {
    const messageId = this.lastReply();
    const status = this.ratingStatus();
    if (!messageId || this.offline() || status === 'saving' || status === 'saved') return;
    const pending: Rating = { messageId, status: 'saving' };
    this.rating.set(pending);
    try {
      await firstValueFrom(send(messageId));
      if (this.rating() === pending) this.rating.set({ messageId, status: 'saved' });
    } catch {
      if (this.rating() === pending) this.rating.set({ messageId, status: 'failed' });
    }
  }

  edit(value: string): void {
    this.blockedFile.set(false);
    this.draftRetry = null;
    this.revision++;
    this.draft.set(value);
  }

  outgoingText(requestStaff: boolean): string {
    return requestStaff
      ? $localize`:@@visitor.action.requestText:I need a human`
      : this.draft().trim();
  }

  begin(requestStaff = false): Submission {
    const revision = requestStaff ? null : this.revision;
    const previous = requestStaff ? this.staffRetry : this.draftRetry;
    this.requestingStaff.set(requestStaff);
    this.blockedFile.set(false);
    this.unconfirmed = null;
    this.failure.set(null);
    // A disconnected request may have completed. A deliberate edit (including
    // retyping identical words) is a new intent. Never retry a send automatically.
    if (previous?.revision === revision) return previous;
    return { clientMessageId: crypto.randomUUID(), revision };
  }

  fail(submission: Submission | null, error: ApiError): void {
    // A terminal rejection is different from an interrupted or still-pending turn.
    this.unconfirmed = error.code === 'chat.message.already_failed' ? null : submission;
    if (submission) {
      if (submission.revision === null) this.staffRetry = this.unconfirmed;
      else this.draftRetry = this.unconfirmed;
    }
    this.failure.set(error);
  }

  accept(submission: Submission, turn: ChatTurn): void {
    const current = this.messages();
    const merged = mergeTurn(current, turn);
    // A later transcript may already include both the turn and a staff takeover.
    if (merged !== current) this.handling.set(turn.handling);
    this.messages.set(merged);
    this.confirm(submission);
  }

  private confirm(submission: Submission): void {
    this.failure.set(null);
    this.unconfirmed = null;
    if (submission.revision === null) this.staffRetry = null;
    else this.draftRetry = null;
    if (this.revision === submission.revision) this.draft.set('');
  }

  invalidateReads(): void {
    this.applied = ++this.sequence;
  }

  reset(): void {
    this.delivery.reset(true);
    this.invalidateReads();
    this.prefix = null;
    this.staffRetry = null;
    this.requestingStaff.set(false);
    this.rating.set(null);
    this.unconfirmed = null;
    this.failure.set(null);
    this.edit('');
    this.messages.set([]);
    this.handling.set('Ai');
  }

  /** Publish only complete, current reads. A reset also stops any further page requests. */
  async read(load: ReadPage, receiptFor?: string): Promise<void> {
    const sequence = ++this.sequence;
    const before = this.messages();
    const pending = this.unconfirmed;
    let prefix = this.prefix;
    const probe = receiptFor ?? pending?.clientMessageId ?? this.delivery.probe();
    let page = await firstValueFrom(load(probe, prefix?.after));
    const submittedId = page.submittedMessageId;
    const sessionPacing = page.pacing;
    if (sequence < this.applied) return;

    if (page.nextCursor != null) {
      const earlier = [...(prefix?.items ?? [])];
      while (page.nextCursor != null) {
        const after = page.nextCursor;
        if (!Number.isSafeInteger(after) || after <= (prefix?.after ?? 0)) {
          throw new Error('Invalid transcript cursor');
        }
        earlier.push(...page.items);
        prefix = { after, items: earlier };
        page = await firstValueFrom(load(undefined, after));
        if (sequence < this.applied) return;
      }
    }

    const items = prefix ? [...prefix.items, ...page.items] : page.items;
    const receiptsToApply = new Map<string, string>();
    if (probe && submittedId && page.handling === 'Ai' && this.delivery.sending()) {
      const known = new Set(this.messages().map((m) => m.id));
      const extra = new Set(
        items
          .filter((m) => m.sender === 'Customer' && m.id !== submittedId && !known.has(m.id))
          .map((m) => m.id),
      );
      const ids = this.delivery.coalesced(probe, extra);
      if (ids.length) {
        const receipts = await Promise.all(
          ids.map((id) =>
            firstValueFrom(load(id, prefix?.after))
              .then((r) => r.submittedMessageId)
              .catch(() => null),
          ),
        );
        if (sequence < this.applied) return;
        receipts.forEach((id, index) => {
          if (id && extra.has(id)) receiptsToApply.set(ids[index], id);
        });
      }
    }
    // A POST can finish while this GET is in flight. A snapshot missing its
    // confirmation is stale, but one including a later human reply is useful.
    const current = this.messages();
    if (current !== before && !items.some((item) => item.id === current.at(-1)?.id)) return;
    if (this.delivery.pacing() || sessionPacing) {
      const received = new Set(items.map((item) => item.id));
      if (current.some((item) => !received.has(item.id))) return;
    }
    this.delivery.applySession(sessionPacing);
    if (this.delivery.pacing()) {
      this.delivery.pace.update(current, items, page.handling, this.delivery.sending());
    }
    this.applied = sequence;
    this.prefix = prefix;
    this.messages.set(items);
    this.handling.set(page.handling);
    receiptsToApply.forEach((id, clientId) => this.delivery.observe(clientId, id));
    if (
      probe &&
      submittedId &&
      items.some((m) => m.sender === 'Customer' && m.id === submittedId)
    ) {
      this.delivery.observe(probe, submittedId);
    }
    this.delivery.reconcileFailures();

    // A matching question in human mode already reached the team. In AI mode
    // wait for an actual reply, never infer acknowledgement from similar text.
    if (!pending || this.unconfirmed !== pending || !submittedId) return;
    const question = items.findIndex(
      (message) => message.id === submittedId && message.sender === 'Customer',
    );
    if (question < 0) return;
    if (
      page.handling === 'Human' ||
      items.slice(question + 1).some((m) => m.sender !== 'Customer')
    ) {
      this.confirm(pending);
    }
  }
}
