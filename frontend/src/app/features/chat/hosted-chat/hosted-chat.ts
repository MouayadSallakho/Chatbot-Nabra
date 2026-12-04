import {
  ChangeDetectionStrategy,
  Component,
  DOCUMENT,
  ElementRef,
  Injector,
  OnInit,
  afterNextRender,
  computed,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ApiError, toApiError } from '@app/core/api/api-error';
import { APP_LANGUAGE } from '@app/core/i18n/language';
import { registerProblemWords } from '@app/core/problems/problem-words';
import { PublicChatRealtime } from '@app/core/realtime/public-chat-realtime';
import { BootState } from '@app/core/boot/boot-state';
import { THEME_ATTRIBUTE } from '@app/core/theme/theme';
import { ChatBrand, chatBrand } from '@app/features/embed/accent-color';
import { ChatPanel } from '@app/shared/chat/chat-panel';
import { CHAT_PROBLEM_WORDS } from '@app/shared/chat/chat-problems';
import { visitorFailure } from '@app/shared/chat/visitor-copy';
import { ChatHandling, ChatMessage, HostedChatApi, HostedChatConfig } from '../hosted-chat-api';
import { HostedChatSessionStore } from '../hosted-chat-session';
import { mergeTurn } from '../merge-turn';
import { VisitorWaitlist } from '../visitor-waitlist/visitor-waitlist';

/** The longest message the hosted chat accepts, matching the server's bound. */
const MAX_MESSAGE_LENGTH = 4_000;

/** What the page is doing. */
type ChatState = 'opening' | 'unavailable' | 'ready' | 'failed';

/**
 * The chat page a visitor opens.
 *
 * <strong>Outside the admin shell, and behind no guard.</strong> A customer has
 * no OmniAI account and never will. The page is reached by a public key in its
 * address and nothing else.
 *
 * <strong>Opening this page creates nothing.</strong> Rendering the chat reads
 * the endpoint's public face and, if this browser was already talking, that one
 * transcript. A conversation row is created by the first message a visitor
 * actually sends — not by arriving, not by reloading, not by switching theme,
 * not by a crawler following the link. The earlier design started a conversation
 * as part of rendering, which meant every page view, every refresh and every bot
 * left an empty conversation in somebody's workspace.
 *
 * <strong>It holds no credential.</strong> The conversation is authorised by an
 * `HttpOnly` cookie the browser attaches by itself and this script cannot read.
 * The one thing kept in browser storage is the conversation id — which is not a
 * secret, appears in an administrator's list, and grants nothing on its own. See
 * {@link HostedChatSessionStore}.
 *
 * <strong>Every message is rendered as text.</strong> Interpolation escapes, and
 * nothing here uses `innerHTML`. A customer typing markup sees their markup.
 *
 * <strong>Nothing retries by itself.</strong> A failed turn costs the workspace
 * money and may already have been half-answered somewhere; the visitor is told
 * what happened and decides whether to try again, which sends a new message with
 * a new idempotency key. That holds for a rate limit too: being told to wait is
 * not licence to poll.
 *
 * <strong>The same chat as the widget</strong> (Phase 36.9): one shared panel,
 * full height.
 *
 * <strong>The workspace's own look</strong> (Phase 38.3, Calm Glass in 39.5b):
 * its name heads the chat, with its greeting in the page's language, its theme,
 * and its colour on the workspace tile and Send in each theme where that colour
 * holds every contrast pair (`accent-color.ts`); elsewhere, emerald.
 *
 * <strong>No flash of the other theme.</strong> The script in `index.html` paints
 * the visitor's system theme before anything is known. Only the loading lockup
 * is on screen until the read answers, and the configured theme is set in the
 * same task that adopts the answer, so the chat is never drawn in the wrong one.
 * The theme is not a stored choice: it is never read from or written to storage.
 */
@Component({
  selector: 'app-hosted-chat',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [BootState, ChatPanel, VisitorWaitlist],
  templateUrl: './hosted-chat.html',
  styleUrl: './hosted-chat.scss',
})
export class HostedChat implements OnInit {
  private readonly api = inject(HostedChatApi);
  private readonly store = inject(HostedChatSessionStore);
  private readonly realtime = inject(PublicChatRealtime);
  private readonly injector = inject(Injector);
  private readonly language = inject(APP_LANGUAGE);
  private readonly document = inject(DOCUMENT);
  private readonly panel = viewChild(ChatPanel);
  private readonly waitlistTrigger = viewChild<ElementRef<HTMLButtonElement>>('waitlistTrigger');
  private readonly storefrontParams = new URLSearchParams(this.document.location.search);
  protected readonly storefront = this.storefrontParams.get('waitlist') === '1';
  protected readonly initialVariant = this.storefront
    ? (this.storefrontParams.get('variant') ?? '')
    : '';
  protected readonly showingWaitlist = signal(this.storefront);

  protected readonly legacyWaitlistConversation = signal<string | null>(null);

  protected openWaitlist(): void {
    this.legacyWaitlistConversation.set(this.conversation());
    this.showingWaitlist.set(true);
  }

  protected async closeWaitlist(): Promise<void> {
    const key = this.publicKey();
    if (key && this.state() === 'ready' && !this.conversation() && this.store.read(key)) {
      this.state.set('opening');
      await this.resume(key);
      this.state.set('ready');
    }
    this.showingWaitlist.set(false);
    afterNextRender(() => this.waitlistTrigger()?.nativeElement.focus(), {
      injector: this.injector,
    });
  }

  protected readonly state = signal<ChatState>('opening');
  protected readonly agentName = signal('');
  protected readonly workspaceName = signal('');
  protected readonly greeting = signal<string | null>(null);

  /**
   * The workspace's colour in each theme, where it holds every contrast pair;
   * null in a theme keeps emerald there. Checked before it can reach a style.
   */
  protected readonly brand = signal<ChatBrand>({ light: null, dark: null });

  /** Whether the public read has answered, so the chat can be drawn in its theme. */
  protected readonly appearanceKnown = signal(false);
  protected readonly messages = signal<readonly ChatMessage[]>([]);
  protected readonly sending = signal(false);
  protected readonly sendFailure = signal<ApiError | null>(null);
  protected readonly draft = signal('');
  private draftRevision = 0;
  private failedSend: { clientMessageId: string; revision: number } | null = null;
  private readSequence = 0;
  private appliedRead = 0;
  // Only fully read pages are cached. Live updates reread the mutable tail.
  private prefix: { conversationId: string; after: number; items: readonly ChatMessage[] } | null =
    null;

  protected editDraft(value: string): void {
    this.draftRevision++;
    this.draft.set(value);
  }

  /**
   * Who is answering, as the server last told this page.
   *
   * Starts at the ordinary case. It changes when a turn comes back saying a
   * person has taken over, and it is what the view uses to say so plainly
   * instead of leaving the visitor waiting for a reply that is not coming from
   * a machine.
   */
  protected readonly handling = signal<ChatHandling>('Ai');
  protected readonly openFailure = signal<ApiError | null>(null);

  /** The conversation this page is talking in, once there is one. */
  protected readonly conversation = signal<string | null>(null);

  /** The endpoint this page was opened at. Read once from the address. */
  protected readonly publicKey = signal<string | null>(null);

  /**
   * Whether there is a conversation to leave.
   *
   * Drives the "start new conversation" action, which is meaningless before the
   * visitor has said anything.
   */
  protected readonly hasConversation = computed(() => this.conversation() !== null);

  protected readonly maxLength = MAX_MESSAGE_LENGTH;

  protected readonly canSend = computed(() => this.state() === 'ready' && !this.sending());

  constructor() {
    // Here rather than on the route: the route is in the startup JavaScript.
    registerProblemWords(CHAT_PROBLEM_WORDS);
  }

  ngOnInit(): void {
    void this.open();
  }

  /**
   * Reads the endpoint's public face, and resumes a conversation if this browser
   * already has one.
   *
   * <strong>Creates nothing.</strong> Both requests it can make are reads.
   */
  protected async open(): Promise<void> {
    this.state.set('opening');
    this.openFailure.set(null);

    const publicKey = this.readPublicKey();

    this.publicKey.set(publicKey);

    if (!publicKey) {
      this.state.set('failed');

      return;
    }

    try {
      const config = await firstValueFrom(this.api.config(publicKey, this.language));

      this.adoptAppearance(config);

      if (this.showingWaitlist()) {
        // An older request may be bound to the existing support proof. The storefront
        // does not need to fetch support messages or join its realtime channel.
        this.legacyWaitlistConversation.set(this.store.read(publicKey));
      }

      if (!config.available) {
        this.state.set('unavailable');
        return;
      }

      if (!this.showingWaitlist()) await this.resume(publicKey);

      this.state.set('ready');
    } catch (error) {
      const failure = toApiError(error);

      this.openFailure.set(visitorFailure(failure, 'hosted', this.language));

      // A chat that is switched off is not an error page: the visitor followed a
      // real link and is told the chat is closed, without being told why.
      this.state.set(
        failure.kind === 'providerUnavailable' || failure.status === 503 ? 'unavailable' : 'failed',
      );
    }
  }

  /** Takes on the look the workspace chose, in one task, before the chat is drawn. */
  private adoptAppearance(config: HostedChatConfig): void {
    if (config.theme === 'Light' || config.theme === 'Dark') {
      this.document.documentElement.setAttribute(THEME_ATTRIBUTE, config.theme.toLowerCase());
    }

    this.agentName.set(config.agentName);
    this.workspaceName.set(config.workspaceName);
    this.greeting.set(config.greeting);
    this.brand.set(chatBrand(config.accentColor));
    this.appearanceKnown.set(true);
  }

  /**
   * Puts the visitor back into the conversation they were already having.
   *
   * <strong>A stale id is forgotten, not reported.</strong> The remembered
   * conversation may have expired, or the credential cookie may be gone while the
   * id survives. Either way the server answers not-found, and the right outcome
   * is a fresh empty chat — telling somebody their previous conversation "was not
   * found" would be reporting on server-side retention to a person who only
   * wanted to ask a question.
   *
   * Any other failure is also swallowed, deliberately: a transcript that could
   * not be re-read must not stop the visitor from talking. They start with an
   * empty view of a conversation the server still has in full.
   */
  private async resume(publicKey: string): Promise<void> {
    const remembered = this.store.read(publicKey);

    if (!remembered) {
      return;
    }

    try {
      const page = await firstValueFrom(this.api.messages(remembered));

      this.conversation.set(remembered);
      this.messages.set(page.items);
      this.handling.set(page.handling);

      await this.watch(remembered);
    } catch (error) {
      if (toApiError(error).kind === 'notFound') {
        this.store.clear(publicKey);
      }
    }
  }

  /**
   * Starts listening for replies to this conversation.
   *
   * <strong>The cookie is not what authorises the socket.</strong> It is spent
   * on a ticket first, through a route that already checks it — see the API
   * client. That is what keeps a credential this script cannot even read out of
   * a URL that every proxy logs.
   *
   * Failure is silent. A visitor whose live updates did not start still sends
   * and receives perfectly; they simply see a reply when they next send or
   * reload, which is how this page worked before live updates existed.
   */
  private async watch(conversationId: string): Promise<void> {
    await this.realtime.listen(
      () => this.api.realtimeTicket(conversationId),
      () => void this.refreshTranscript(),
    );
  }

  /**
   * Sends what the visitor typed, starting a conversation first if this is the
   * first thing they have said.
   *
   * <strong>Two requests on the very first send, and that is the trade.</strong>
   * Starting the conversation lazily is what keeps page views from creating rows;
   * the cost is that a first send is a start followed by a message. If the start
   * succeeds and the message request is then lost, an empty conversation can
   * still exist — far rarer than one per page view, bounded by the server's start
   * protection, and honestly recorded rather than designed around.
   */
  protected async send(): Promise<void> {
    const publicKey = this.publicKey();
    const text = this.draft().trim();

    if (!publicKey || !text || this.sending() || text.length > MAX_MESSAGE_LENGTH) {
      return;
    }

    this.sending.set(true);
    this.sendFailure.set(null);
    this.failedSend = null;
    const revision = this.draftRevision;
    let sentTo: string | null = null;

    // Generated once per message and reused by nothing. It is what lets the
    // server recognise a retry of this send as the same turn rather than
    // answering it again at the workspace's expense.
    const clientMessageId = crypto.randomUUID();

    try {
      const conversationId = await this.ensureConversation(publicKey);

      // Listening starts as soon as there is something to listen to, and before
      // the turn is attempted. Subscribing only after a successful send would
      // leave a visitor whose first turn failed with no live updates at all --
      // which is precisely when a colleague is most likely to step in.
      await this.watch(conversationId);

      sentTo = conversationId;
      const turn = await firstValueFrom(this.api.send(conversationId, clientMessageId, text));
      if (this.conversation() !== conversationId) return;

      this.handling.set(turn.handling);

      // A turn with no reply is a success: a person is handling this
      // conversation and will answer. Appending a placeholder, or showing an
      // error, would both be telling the visitor something untrue.
      //
      // Merged by id: the "stored" re-read usually brought the message already
      // (Phase 38.7a), and appending would show it twice.
      this.messages.update((current) => mergeTurn(current, turn));

      if (this.draftRevision === revision) this.draft.set('');
    } catch (error) {
      if (sentTo && sentTo !== this.conversation()) return;
      this.failedSend = sentTo ? { clientMessageId, revision } : null;
      this.sendFailure.set(visitorFailure(toApiError(error), 'hosted', this.language));

      // The message stays in the box. The server may have stored what was sent,
      // but this visitor has no reply -- clearing their words as well would leave
      // them with neither.
      await this.refreshTranscript();
    } finally {
      this.sending.set(false);
    }
  }

  /**
   * Leaves the current conversation without ending it.
   *
   * <strong>It creates nothing.</strong> The next message starts the next
   * conversation, exactly as the first one did. Nothing is deleted either: the
   * conversation the visitor was having is a real record the workspace keeps, and
   * a customer clicking "start again" is not a retention decision.
   *
   * The credential cookie for the old conversation is `HttpOnly` and cannot be
   * removed from here. It is scoped to that one conversation's own path, so it
   * cannot affect the next one, and it expires with the browser session.
   */
  protected startNewConversation(): void {
    const publicKey = this.publicKey();

    if (publicKey) {
      this.store.clear(publicKey);
    }

    this.conversation.set(null);
    this.failedSend = null;
    this.prefix = null;
    this.messages.set([]);
    this.handling.set('Ai');
    this.sendFailure.set(null);
    this.draft.set('');
    void this.realtime.stop();

    afterNextRender(() => this.panel()?.focusComposer(), { injector: this.injector });
  }

  /**
   * The conversation to send into, starting one if there is not one yet.
   *
   * The id is remembered only once the server has confirmed it, so a failed start
   * never leaves a resume id pointing at a conversation that was never created.
   */
  private async ensureConversation(publicKey: string): Promise<string> {
    const existing = this.conversation();

    if (existing) {
      return existing;
    }

    const started = await firstValueFrom(this.api.start(publicKey));

    // The response carries no secret -- the credential arrived as a cookie the
    // browser now holds, scoped to this conversation, and this code cannot read
    // it.
    this.conversation.set(started.conversationId);
    this.agentName.set(started.agentName);
    this.store.write(publicKey, started.conversationId);

    return started.conversationId;
  }

  /** Reconcile the draft only when the server identifies the submission and a later reply. */
  private async refreshTranscript(): Promise<void> {
    const conversationId = this.conversation();
    if (!conversationId) return;

    const sequence = ++this.readSequence;
    const failed = this.failedSend;
    let prefix = this.prefix?.conversationId === conversationId ? this.prefix : null;
    try {
      let page = await firstValueFrom(
        this.api.messages(conversationId, failed?.clientMessageId, prefix?.after),
      );
      const submittedId = page.submittedMessageId;
      if (page.nextCursor != null) {
        const earlier = [...(prefix?.items ?? [])];
        do {
          const after = page.nextCursor;
          earlier.push(...page.items);
          prefix = { conversationId, after, items: earlier };
          page = await firstValueFrom(this.api.messages(conversationId, undefined, after));
        } while (page.nextCursor != null);
      }
      if (conversationId !== this.conversation() || sequence < this.appliedRead) return;

      this.appliedRead = sequence;
      this.prefix = prefix;
      const items = prefix ? [...prefix.items, ...page.items] : page.items;
      this.messages.set(items);
      this.handling.set(page.handling);

      if (failed && failed === this.failedSend && submittedId) {
        const question = items.findIndex(
          (message) => message.id === submittedId && message.sender === 'Customer',
        );
        if (
          question >= 0 &&
          items.slice(question + 1).some((message) => message.sender !== 'Customer')
        ) {
          this.sendFailure.set(null);
          this.failedSend = null;
          if (this.draftRevision === failed.revision) this.draft.set('');
        }
      }
    } catch {
      // A failed transcript read leaves the current draft and messages in place.
    }
  }

  /**
   * The public key from the address.
   *
   * Read from the path rather than injected as a route input so this component
   * needs no router configuration of its own beyond its route, and so the value
   * is taken from the live URL a visitor actually opened.
   */
  private readPublicKey(): string | null {
    const segments = window.location.pathname.split('/').filter(Boolean);

    return segments.length >= 2 && segments[0] === 'chat' ? segments[1] : null;
  }
}
