import { computed, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import type { ApiError } from '@app/core/api/api-error';
import type { ChatMessage, ChatTurn, VisitorPacing } from './hosted-chat-api';
import { VisitorPace, type VisitorBubble } from './visitor-pace';
import type { VisitorTranscript } from './visitor-transcript';
import { mergeTurn } from './merge-turn';

type Post = (id: string, text: string) => Observable<ChatTurn>;
type Connect = () => Promise<Post>;
type Refresh = (id?: string) => Promise<void>;
type Item = {
  readonly id: string;
  readonly text: string;
  readonly staff: boolean;
  readonly sentAt: string;
  readonly release: () => void;
  submitted: boolean;
  receipt?: string;
  failure?: ApiError;
};

/**
 * One outbox per chat. The server owns the listening window. The only delay
 * here gives an earlier POST a chance to enter the server before a correction.
 * A storage notice releases the next send without waiting for generation.
 */
export class VisitorDelivery {
  readonly pace = new VisitorPace();
  readonly pacing = this.pace.config;
  private readonly items = signal<readonly Item[]>([]);
  readonly sending = computed(() => this.items().some((i) => !i.failure));
  readonly serializing = computed(() => !this.pacing() && this.sending());
  private defaultPacing: VisitorPacing | null = null;
  readonly failures = computed(() => this.items().filter((i) => i.failure));
  private connection: Promise<Post> | undefined;
  private admission = Promise.resolve();
  private session = 0;
  private readonly displayIds = new Map<string, string>();

  constructor(private readonly chat: VisitorTranscript) {}

  configure(settings: VisitorPacing | null): void {
    this.defaultPacing = settings;
    this.pacing.set(settings);
  }

  /** A missing field is a legacy server. Explicit null selects instant replies. */
  applySession(settings: VisitorPacing | null | undefined): void {
    const previous = this.pacing();
    if (settings === undefined || settings === previous) return;
    if (
      settings &&
      previous &&
      settings.listeningMs === previous.listeningMs &&
      settings.maxGroupMs === previous.maxGroupMs &&
      settings.typingIndicator === previous.typingIndicator &&
      settings.splitReplies === previous.splitReplies &&
      settings.bubbleGapMs === previous.bubbleGapMs
    )
      return;
    this.pacing.set(settings);
    this.pace.reset();
    const active = this.items()
      .filter((i) => !i.failure)
      .at(-1);
    if (settings && active)
      this.pace.start(active.id, active.staff || this.chat.handling() === 'Human');
  }

  /** Optimistic messages exist only in this tab, never in the persisted prefix. */
  display(messages: readonly ChatMessage[]): readonly VisitorBubble[] {
    if (!this.pacing() && !this.items().length && !this.displayIds.size) return messages;
    const formatted = messages.map((m) => {
      const displayId = this.displayIds.get(m.id);
      return displayId ? { ...m, displayId } : this.pace.format(m);
    });
    const pending = this.items().filter((i) => !i.receipt && !i.failure);
    if (!pending.length) return formatted;
    return [
      ...formatted,
      ...pending.map((item): VisitorBubble => ({
        pending: true,
        id: 'local-' + item.id,
        text: item.text,
        sentAt: item.sentAt,
        sender: 'Customer',
      })),
    ];
  }

  probe(): string | undefined {
    return this.items().find((i) => i.submitted && !i.failure && !i.receipt)?.id;
  }

  /** A delayed notification can cover several writes. Probe only the missing receipts
   * for this snapshot. No text comparison, including for repeated identical sends. */
  coalesced(probe: string, received: ReadonlySet<string>): readonly string[] {
    if (!received.size) return [];
    return this.items()
      .filter((i) => i.id !== probe && i.submitted && !i.receipt && !i.failure)
      .slice(0, Math.min(received.size, 3))
      .map((i) => i.id);
  }

  /** Only the server's receipt for this exact submission can acknowledge it. */
  observe(id: string, receipt: string): void {
    const item = this.items().find((i) => i.id === id);
    if (!item) return;
    item.receipt = receipt;
    this.displayIds.set(receipt, 'local-' + id);
    if (this.pacing()) item.release();
    this.touch();
  }

  /** A stored question alone does not resolve a failed turn. Leave the safe retry
   * available until a reply reaches the transcript or the team takes over. */
  reconcileFailures(): void {
    const messages = this.chat.messages();
    for (const failed of this.failures()) {
      if (!failed.receipt || failed.failure?.code === 'chat.message.already_failed') continue;
      const question = messages.findIndex(
        (m) => m.id === failed.receipt && m.sender === 'Customer',
      );
      if (
        question >= 0 &&
        (this.chat.handling() === 'Human' ||
          messages.slice(question + 1).some((m) => m.sender !== 'Customer'))
      )
        this.remove(failed);
    }
  }

  reset(newSession = false): void {
    this.session++;
    if (newSession) this.pacing.set(this.defaultPacing);
    this.pace.reset();
    this.displayIds.clear();
    this.connection = undefined;
    this.admission = Promise.resolve();
    this.items().forEach((item) => item.release());
    this.items.set([]);
  }

  dismiss(id: string): void {
    const failed = this.failures().find((i) => i.id === id);
    if (failed) this.remove(failed);
  }

  async send(
    text: string,
    staff: boolean,
    connect: Connect,
    refresh: Refresh,
    describe: (error: unknown) => ApiError,
    retryId?: string,
  ): Promise<void> {
    const retry = this.failures().find((i) => i.id === retryId);
    if (retryId && (!retry || retry.staff !== staff || retry.text !== text)) return;
    if (retry) this.remove(retry);
    else if (!staff && this.chat.draft().trim() === text) this.chat.edit('');
    this.chat.failure.set(null);
    const previous = this.admission;
    let release!: () => void;
    let fallback: ReturnType<typeof setTimeout> | undefined;
    this.admission = new Promise((resolve) => {
      release = () => {
        clearTimeout(fallback);
        resolve();
      };
    });
    const item: Item = {
      id: retryId ?? crypto.randomUUID(),
      text,
      staff,
      release,
      sentAt: new Date().toISOString(),
      submitted: false,
      receipt: retry?.receipt,
    };
    this.items.update((items) => [...items, item]);
    this.pace.start(item.id, staff || this.chat.handling() === 'Human');
    if (staff) this.chat.requestingStaff.set(true);

    const session = this.session;
    try {
      // Only one lazy start and one realtime subscription for this burst.
      const post = await (this.connection ??= connect());
      if (!staff || !this.pacing()) await previous;
      if (session !== this.session) return;
      item.submitted = true;
      if (this.pacing()) fallback = setTimeout(release, 150);
      const turn = await firstValueFrom(post(item.id, text));
      if (session !== this.session) return;
      this.displayIds.set(turn.customerMessage.id, 'local-' + item.id);
      const current = this.chat.messages();
      const merged = mergeTurn(current, turn);
      if (merged !== current) {
        this.pace.update(
          current,
          merged,
          turn.handling === 'Human' ? 'Human' : this.chat.handling(),
          !retry,
        );
        this.chat.messages.set(merged);
        if (turn.handling === 'Human') this.chat.handling.set('Human');
      }
      this.remove(item);
    } catch (error) {
      if (session !== this.session) return;
      item.failure = describe(error);
      this.touch();
      this.reconcileFailures();
    } finally {
      release();
      if (session === this.session) {
        this.pace.stop(item.id);
        if (staff) this.chat.requestingStaff.set(false);
        const done = !this.sending();
        if (done) this.connection = undefined;
        // Correct HTTP completion order even when realtime is unavailable.
        if (item.failure && item.submitted) await refresh(item.id);
        else if (done && !item.failure) await refresh();
      }
    }
  }

  private remove(item: Item): void {
    this.items.update((items) => items.filter((i) => i !== item));
  }

  private touch(): void {
    this.items.update((items) => [...items]);
  }
}
