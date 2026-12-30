import { of, Subject } from 'rxjs';
import { replyParts, VisitorPace } from './visitor-pace';
import { VisitorTranscript } from './visitor-transcript';
import type { ChatMessage, ChatTurn } from './hosted-chat-api';

describe('Visitor pacing', () => {
  const settings = {
    listeningMs: 1200,
    maxGroupMs: 3000,
    typingIndicator: true,
    splitReplies: true,
    bubbleGapMs: 450,
  };
  const paragraphs = [
    'The lab accepts digital impressions.',
    'You can also arrange collection.',
    'Which option works for you?',
  ];
  const reply: ChatMessage = {
    sender: 'AiAgent',
    id: 'a',
    sentAt: '2026-07-14T08:30:00Z',
    text: paragraphs.join('\n\n'),
  };
  let pace: VisitorPace;

  beforeEach(() => {
    vi.useFakeTimers();
    pace = new VisitorPace();
    pace.config.set(settings);
  });

  afterEach(() => {
    pace.reset();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('reconciles simultaneous identical messages by receipt without rendering either twice', async () => {
    const chat = new VisitorTranscript();
    chat.delivery.pacing.set(settings);
    const ids: string[] = [];
    const post = [new Subject<ChatTurn>(), new Subject<ChatTurn>()];
    const connect = vi.fn(async () => (id: string) => {
      ids.push(id);
      return post[ids.length - 1];
    });
    const refresh = vi.fn(async () => {});
    const send = () =>
      chat.delivery.send('Hello', false, connect, refresh, () => {
        throw new Error('Unexpected error');
      });
    const first = send();
    const second = send();
    const local = chat.visibleMessages().map((m) => m.id);
    await vi.advanceTimersByTimeAsync(150);
    expect(connect).toHaveBeenCalledTimes(1);
    expect(new Set(ids).size).toBe(2);
    const items: ChatMessage[] = ids.map((_, i) => ({
      id: 'c' + i,
      sender: 'Customer',
      text: 'Hello',
      sentAt: reply.sentAt,
    }));
    await chat.read((id) =>
      of({
        items,
        submittedMessageId: items[ids.indexOf(id!)].id,
        nextCursor: null,
        handling: 'Ai',
      }),
    );
    expect(chat.visibleMessages().map((m) => m.displayId)).toEqual(local);
    expect(chat.messages()).toEqual(items);
    post[1].next({ customerMessage: items[1], reply, handling: 'Ai' });
    post[0].next({ customerMessage: items[0], reply: null, handling: 'Ai' });
    await Promise.all([first, second]);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(chat.visibleMessages().map((m) => m.id)).toEqual(['c0', 'c1', 'a']);
    chat.reset();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('lets a correction restart the quiet window but never extends it beyond the group limit', () => {
    pace.start('a', false);
    vi.advanceTimersByTime(1000);
    pace.start('b', false);
    pace.stop('a');
    vi.advanceTimersByTime(1000);
    pace.start('c', false);
    vi.advanceTimersByTime(999);
    expect(pace.activity()).toBe('listening');
    vi.advanceTimersByTime(1);
    expect(pace.activity()).toBe('preparing');
    pace.stop('c');
    expect(pace.activity()).toBe('off');
    expect(vi.getTimerCount()).toBe(0);
  });

  it('does not simulate a team member typing or promise an answer when the indicator is off', () => {
    pace.start('question', false);
    pace.start('staff', true);
    expect(pace.activity()).toBe('off');
    pace.config.set({ ...settings, typingIndicator: false });
    pace.start('next', false);
    expect(pace.activity()).toBe('off');
    expect(vi.getTimerCount()).toBe(0);
  });

  it('reveals one persisted reply in parts once, even when realtime and HTTP overlap', () => {
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    pace.start('q', false);
    pace.update([], [reply], 'Ai', true);
    expect(pace.activity()).toBe('off');
    expect(pace.format(reply).parts).toEqual(paragraphs.slice(0, 1));
    vi.advanceTimersByTime(300);
    pace.update([reply], [reply], 'Ai', true);
    vi.advanceTimersByTime(150);
    expect(pace.format(reply).parts).toEqual(paragraphs.slice(0, 2));
    vi.advanceTimersByTime(450);
    expect(pace.revealing()).toBeNull();
    expect(pace.format(reply).parts).toEqual(paragraphs);
    expect(pace.format(reply).id).toBe(reply.id);
    expect(pace.format({ ...reply, sender: 'HumanAgent' }).parts).toBeUndefined();
  });

  it('cancels any remaining delay on takeover and shows all of a committed answer on reload', () => {
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    pace.update([], [reply], 'Ai', true);
    expect(pace.revealing()).not.toBeNull();
    pace.update([reply], [reply], 'Human', true);
    expect(vi.getTimerCount()).toBe(0);
    expect(pace.format(reply).parts).toEqual(paragraphs);
    pace.update([], [reply], 'Ai', false);
    expect(pace.revealing()).toBeNull();
    expect(pace.format(reply).parts).toEqual(paragraphs);
  });

  it('respects reduced motion and a disabled split setting', () => {
    vi.stubGlobal('matchMedia', () => ({ matches: true }));
    pace.update([], [reply], 'Ai', true);
    expect(pace.revealing()).toBeNull();
    expect(pace.format(reply).parts).toEqual(paragraphs);
    pace.config.set({ ...settings, splitReplies: false });
    expect(pace.format(reply)).toBe(reply);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('keeps structured answers, emails, links, short replies and file names intact', () => {
    for (const text of [
      'Yes, of course.',
      reply.text + ' https://example.test/steps.',
      reply.text + ' info@example.test',
      reply.text + '\n- Appendices',
      reply.text + '\n١. رسالة',
      'Use the PDF file named scan.2026.pdf and allow one working day.',
    ]) {
      expect(replyParts(text)).toEqual([text]);
    }
  });

  it('supports Arabic paragraphs and long sentences without dropping any content', () => {
    const ar =
      'المختبر مفتوح لاستلام الطلبات من التاسعة صباحاً حتى الرابعة مساءً. هل يناسبك تسليم الطلب قبل نهاية الدوام؟';
    const split = replyParts(ar);
    expect(split).toHaveLength(2);
    expect(split.join(' ')).toBe(ar);
    const long = reply.text + '\n\nAdditional details are available.';
    expect(replyParts(long)).toHaveLength(3);
    expect(replyParts(long).join('\n\n')).toBe(long);
  });
});
