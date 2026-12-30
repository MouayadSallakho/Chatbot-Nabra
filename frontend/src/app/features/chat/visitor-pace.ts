import { signal } from '@angular/core';
import type { ChatHandling, ChatMessage, VisitorPacing } from './hosted-chat-api';

/** Local presentation only. A multi-part answer still has one server id and one rating. */
export type VisitorBubble = ChatMessage & {
  /** Keeps one DOM row when a pending send receives its server id. */
  readonly displayId?: string;
  readonly pending?: boolean;
  readonly parts?: readonly string[];
};
export type ReplyActivity = 'listening' | 'preparing' | 'off' | null;

/** Prefer paragraphs. Never guess sentence boundaries in prices, links, lists or structured text. */
export function replyParts(text: string): readonly string[] {
  if (text.length < 48 || /(?:\bhttps?:|www\.|@|```|^\s*(?:[-*•]|[\d٠-٩]+[.)])\s)/imu.test(text))
    return [text];
  const paragraphs = text.trim().split(/(?:\r?\n[\t ]*){2,}/u);
  if (paragraphs.length > 1) {
    return paragraphs.length < 4
      ? paragraphs
      : [paragraphs[0], paragraphs[1], paragraphs.slice(2).join('\n\n')];
  }
  if (text.length < 100 || text.includes('\n')) return [text];
  const parts: string[] = [];
  let start = 0;
  for (const match of text.matchAll(/[.؟!?]\s+/gu)) {
    const end = match.index + 1;
    if (end - start < 40 || text.length - end < 24) continue;
    if (
      text[match.index] === '.' &&
      /(?:\b[A-Z]|Mr|Mrs|Ms|Dr|Prof|St|e\.g|i\.e)$/u.test(text.slice(0, match.index))
    )
      continue;
    parts.push(text.slice(start, end));
    start = match.index + match[0].length;
    if (parts.length === 2) break;
  }
  parts.push(text.slice(start));
  return parts;
}

/** Never delays a POST or the first visible part of a committed answer. */
export class VisitorPace {
  readonly config = signal<VisitorPacing | null>(null);
  readonly activity = signal<ReplyActivity>(null);
  readonly revealing = signal<{ id: string; count: number } | null>(null);
  private first = 0;
  private active?: string;
  private phaseTimer?: ReturnType<typeof setTimeout>;
  private bubbleTimer?: ReturnType<typeof setTimeout>;

  start(id: string, staff: boolean): void {
    this.finishBubbles();
    const settings = this.config();
    if (!settings || staff || !settings.typingIndicator) {
      this.stop();
      return;
    }
    const now = Date.now();
    if (!this.active) this.first = now;
    this.active = id;
    clearTimeout(this.phaseTimer);
    const remaining = Math.min(settings.listeningMs, this.first + settings.maxGroupMs - now);
    this.activity.set(remaining > 0 ? 'listening' : 'preparing');
    if (remaining > 0)
      this.phaseTimer = setTimeout(() => this.activity.set('preparing'), remaining);
  }

  stop(id?: string): void {
    if (id && id !== this.active) return;
    clearTimeout(this.phaseTimer);
    this.active = undefined;
    this.activity.set(this.config() ? 'off' : null);
  }

  reset(): void {
    this.stop();
    this.finishBubbles();
  }

  /** Realtime, replay and HTTP all converge here. A later owner never inherits a timer. */
  update(
    before: readonly ChatMessage[],
    after: readonly ChatMessage[],
    handling: ChatHandling,
    live: boolean,
  ): void {
    const last = after.at(-1);
    if (handling === 'Human') {
      this.reset();
      return;
    }
    if (this.revealing()?.id !== last?.id) this.finishBubbles();
    const settings = this.config();
    if (
      !live ||
      !settings ||
      last?.sender !== 'AiAgent' ||
      before.some((row) => row.id === last.id)
    )
      return;
    this.stop();
    if (
      !settings.splitReplies ||
      !settings.bubbleGapMs ||
      window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
    )
      return;
    const total = replyParts(last.text).length;
    if (total < 2) return;
    const step = (count: number) => {
      if (count === total) {
        this.finishBubbles();
        return;
      }
      this.revealing.set({ id: last.id, count });
      this.bubbleTimer = setTimeout(() => step(count + 1), Math.min(1500, settings.bubbleGapMs));
    };
    step(1);
  }

  format(message: ChatMessage): VisitorBubble {
    if (message.sender !== 'AiAgent' || !this.config()?.splitReplies) return message;
    const reveal = this.revealing();
    const parts = replyParts(message.text);
    return { ...message, parts: message.id === reveal?.id ? parts.slice(0, reveal.count) : parts };
  }

  private finishBubbles(): void {
    clearTimeout(this.bubbleTimer);
    this.revealing.set(null);
  }
}
