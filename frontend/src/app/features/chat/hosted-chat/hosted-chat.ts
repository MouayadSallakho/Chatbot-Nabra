import {
  ChangeDetectionStrategy,
  Component,
  DOCUMENT,
  DestroyRef,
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
import { HostedChatApi, HostedChatConfig } from '../hosted-chat-api';
import { HostedChatSessionStore } from '../hosted-chat-session';
import { VisitorActions } from '../visitor-actions/visitor-actions';

import { VisitorTranscript } from '../visitor-transcript';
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
 * An explicit retry while confirmation is uncertain uses the same submission
 * key until the visitor edits their draft. Nothing retries by itself.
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
  imports: [BootState, ChatPanel, VisitorWaitlist, VisitorActions],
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
  protected readonly transcript = new VisitorTranscript();
  private readonly legacySending = signal(false);
  protected readonly sending = computed(
    () => this.legacySending() || this.transcript.delivery.sending(),
  );
  private generation = 0;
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

  protected readonly canSend = computed(
    () =>
      this.state() === 'ready' &&
      !this.legacySending() &&
      !this.transcript.delivery.serializing() &&
      !this.transcript.requestingStaff() &&
      !this.transcript.offline(),
  );

  constructor() {
    // Here rather than on the route: the route is in the startup JavaScript.
    registerProblemWords(CHAT_PROBLEM_WORDS);
    inject(DestroyRef).onDestroy(() => {
      this.generation++;
      this.transcript.reset();
    });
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
    this.transcript.delivery.configure(config.pacing ?? null);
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

    const generation = this.generation;
    try {
      await this.transcript.read((clientMessageId, after) =>
        this.api.messages(remembered, clientMessageId, after),
      );
      if (generation !== this.generation) return;
      this.conversation.set(remembered);

      await this.watch(remembered);
    } catch (error) {
      if (generation === this.generation && toApiError(error).kind === 'notFound') {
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

  protected suggest(text: string): void {
    if (!this.canSend() || this.transcript.draft()) return;
    this.transcript.edit(text);
    this.panel()?.focusComposer();
  }

  protected rate(helpful: boolean): void {
    const conversation = this.conversation();
    if (!conversation || !this.canSend()) return;
    void this.transcript.rate((messageId) => this.api.feedback(conversation, messageId, helpful));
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
  protected async send(requestStaff = false, retryId?: string): Promise<void> {
    if (!this.canSend() || (requestStaff && this.transcript.handling() === 'Human')) return;
    const publicKey = this.publicKey();
    const text = retryId
      ? this.transcript.delivery.failures().find((i) => i.id === retryId)?.text
      : this.transcript.outgoingText(requestStaff);

    if (!publicKey || !text || text.length > MAX_MESSAGE_LENGTH) {
      return;
    }

    const generation = this.generation;
    const paced = () =>
      this.transcript.delivery.send(
        text,
        requestStaff,
        async () => {
          const id = await this.ensureConversation(publicKey);
          if (generation !== this.generation) throw new Error('Chat session changed');
          if (!this.realtime.live()) void this.watch(id);
          return (key, message) => this.api.send(id, key, message);
        },
        (id) => this.refreshTranscript(id),
        (error) => visitorFailure(toApiError(error), 'hosted', this.language),
        retryId,
      );
    if (this.transcript.delivery.pacing() || retryId) return paced();
    this.legacySending.set(true);
    const submission = this.transcript.begin(requestStaff);
    let submitted = false;

    try {
      const conversationId = await this.ensureConversation(publicKey);
      if (generation !== this.generation) return;
      if (this.transcript.delivery.pacing()) {
        this.legacySending.set(false);
        return paced();
      }

      // Listening starts as soon as there is something to listen to, and before
      // the turn is attempted. Subscribing only after a successful send would
      // leave a visitor whose first turn failed with no live updates at all --
      // which is precisely when a colleague is most likely to step in.
      await this.watch(conversationId);
      if (generation !== this.generation) return;
      submitted = true;
      const turn = await firstValueFrom(
        this.api.send(conversationId, submission.clientMessageId, text),
      );
      if (generation !== this.generation || this.conversation() !== conversationId) return;

      this.transcript.accept(submission, turn);
    } catch (error) {
      if (generation !== this.generation) return;
      this.transcript.fail(
        submitted ? submission : null,
        visitorFailure(toApiError(error), 'hosted', this.language),
      );
      await this.refreshTranscript();
    } finally {
      if (generation === this.generation && !this.transcript.delivery.sending()) {
        this.transcript.requestingStaff.set(false);
        this.legacySending.set(false);
      }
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
    this.generation++;
    const publicKey = this.publicKey();

    if (publicKey) {
      this.store.clear(publicKey);
    }

    this.conversation.set(null);
    this.legacySending.set(false);
    this.transcript.reset();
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

    const generation = this.generation;
    const started = await firstValueFrom(this.api.start(publicKey));
    if (generation !== this.generation) throw new Error('Chat session changed');

    // The response carries no secret -- the credential arrived as a cookie the
    // browser now holds, scoped to this conversation, and this code cannot read
    // it.
    this.conversation.set(started.conversationId);
    this.transcript.delivery.applySession(started.pacing);
    this.agentName.set(started.agentName);
    this.store.write(publicKey, started.conversationId);

    return started.conversationId;
  }

  private async refreshTranscript(receiptFor?: string): Promise<void> {
    const conversationId = this.conversation();
    if (!conversationId) return;
    try {
      await this.transcript.read(
        (clientMessageId, after) => this.api.messages(conversationId, clientMessageId, after),
        receiptFor,
      );
    } catch {
      // Keep the last complete transcript and the visitor's draft.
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
