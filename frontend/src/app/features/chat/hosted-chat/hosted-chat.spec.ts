import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { APP_LANGUAGE } from '@app/core/i18n/language';
import { PublicChatRealtime } from '@app/core/realtime/public-chat-realtime';
import { FakePublicChatRealtime } from '@app/testing/test-doubles';
import { HostedChatApi } from '../hosted-chat-api';
import { HostedChatSessionStore } from '../hosted-chat-session';
import { HostedChat } from './hosted-chat';

describe('HostedChat', () => {
  const publicKey = 'aaaaaaaaaaaaaaaaaaaaaa';
  const conversationId = '11111111-1111-7111-8111-111111111111';
  const otherConversationId = '22222222-2222-7222-8222-222222222222';
  const pacing = {
    listeningMs: 1200,
    maxGroupMs: 3000,
    typingIndicator: true,
    splitReplies: true,
    bubbleGapMs: 600,
  };

  // The page sends its language with the public read (Phase 39.1).
  const configUrl = `/api/public/webchat/${publicKey}?lang=en`;
  const startUrl = `/api/public/webchat/${publicKey}/conversations`;
  const messagesUrl = `/api/public/webchat/conversations/${conversationId}/messages`;

  const waitlistUrl = `/api/public/webchat/${publicKey}/stock-waitlist`;
  const legacyWaitlistUrl = `/api/public/webchat/conversations/${conversationId}/stock-waitlist`;
  const waitlistControl = <T extends HTMLElement>(name: string) =>
    host().querySelector<T>(`[data-testid="waitlist-${name}"]`)!;

  /** Where the page is allowed to remember a conversation, and nowhere else. */
  const resumeKey = `omniai.webchat.conversation.${publicKey}`;

  let fixture: ComponentFixture<HostedChat>;
  let http: HttpTestingController;

  /** Puts the page at a hosted chat address, as a visitor's browser would. */
  function openAt(key: string): void {
    window.history.replaceState(null, '', `/chat/${key}`);
  }

  /**
   * Mounts the page fresh.
   *
   * Resets the testing module first so a test can mount twice — which is how a
   * browser reload is modelled: the component is destroyed and rebuilt while
   * `sessionStorage` survives, exactly as it does across a refresh.
   */
  async function mount(extra: unknown[] = []): Promise<void> {
    TestBed.resetTestingModule();

    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        HostedChatApi,
        HostedChatSessionStore,
        { provide: PublicChatRealtime, useClass: FakePublicChatRealtime },
        ...(extra as []),
      ],
    });

    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(HostedChat);
    fixture.detectChanges();
    await settle();
  }

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve, 0));
    fixture.detectChanges();
  }

  /**
   * Opens the page as a first-time visitor.
   *
   * Only the endpoint's public face is fetched. Nothing is started — that is the
   * property most of this suite exists to hold.
   */
  async function open(agentName = 'Concierge'): Promise<void> {
    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead({ agentName }));
    await settle();
  }

  /** The public read, with the appearance fields a workspace has by default. */
  function publicRead(overrides: Record<string, unknown> = {}) {
    return {
      agentName: 'Concierge',
      available: true,
      workspaceName: 'Northwind Traders',
      greeting: null,
      accentColor: '#1d3557',
      theme: 'System',
      ...overrides,
    };
  }

  /** Types a message and submits it, answering the lazy start on the way. */
  async function sendFirst(text: string, agentName = 'Concierge'): Promise<void> {
    type(text);
    sendButton().click();
    await settle();

    http.expectOne(startUrl).flush({ conversationId, agentName });
    await settle();
  }

  const host = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const text = (): string => host().textContent ?? '';

  const composer = (): HTMLTextAreaElement =>
    host().querySelector('textarea') as HTMLTextAreaElement;

  const sendButton = (): HTMLButtonElement =>
    host().querySelector('[data-testid="chat-send"]') as HTMLButtonElement;

  const restartButton = (): HTMLButtonElement | null =>
    host().querySelector('[data-testid="chat-new"]');

  const alertText = (): string => host().querySelector('[role="alert"]')?.textContent ?? '';

  function type(value: string): void {
    const input = composer();

    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }

  /** A turn the server accepted, for flushing a send. */
  function turn(customerText: string, reply = 'We close at six.') {
    return {
      customerMessage: {
        id: `c-${customerText}`,
        sender: 'Customer',
        text: customerText,
        sentAt: '2026-09-07T12:00:00Z',
      },
      reply: {
        id: `a-${customerText}`,
        sender: 'AiAgent',
        text: reply,
        sentAt: '2026-09-07T12:00:01Z',
      },
      handling: 'Ai',
    };
  }

  /**
   * A turn accepted while a person is handling the conversation.
   *
   * No reply, and that is a success rather than a failure: the message was
   * stored and a colleague will answer it.
   */
  function humanTurn(customerText: string) {
    return {
      customerMessage: {
        id: `c-${customerText}`,
        sender: 'Customer',
        text: customerText,
        sentAt: '2026-09-07T12:00:00Z',
      },
      reply: null,
      handling: 'Human',
    };
  }

  afterEach(() => {
    http.verify();
    window.history.replaceState(null, '', '/');
    window.localStorage.clear();
    window.sessionStorage.clear();
  });

  it('lets a returning visitor withdraw from a paused storefront without starting a session', async () => {
    openAt(publicKey + '?waitlist=1&variant=BOOT-39');
    sessionStorage.setItem(resumeKey, conversationId);
    await mount();
    http.expectOne(configUrl).flush(publicRead({ available: false }));
    await settle();
    const url = `/api/public/webchat/conversations/${conversationId}/stock-waitlist`;
    http.expectOne(url + '?variant=BOOT-39').flush({ variant: 'BOOT-39', consent: 'granted' });
    await settle();
    expect(text()).toContain('New requests are paused');
    expect(host().querySelector('[data-testid="waitlist-request"]')).toBeNull();
    host().querySelector<HTMLButtonElement>('[data-testid="waitlist-withdraw"]')!.click();
    http.expectOne(url + '/withdraw').flush({ variant: 'BOOT-39', consent: 'withdrawn' });
    await settle();
    expect(text()).toContain('Your request was withdrawn');
    http.expectNone(startUrl);
  });

  it('uses the dedicated product link if a remembered support session has no legacy waitlist identity', async () => {
    openAt(publicKey + '?waitlist=1&variant=BOOT-39');
    sessionStorage.setItem(resumeKey, conversationId);
    await mount();
    http.expectOne(configUrl).flush(publicRead());
    await settle();
    http
      .expectOne(legacyWaitlistUrl + '?variant=BOOT-39')
      .flush(null, { status: 404, statusText: 'Not found' });
    await settle();
    http.expectOne(waitlistUrl + '?variant=BOOT-39').flush({ variant: 'BOOT-39', consent: 'none' });
    await settle();
    expect(waitlistControl('request')).toBeTruthy();
    expect(alertText()).toBe('');
    http.expectNone(messagesUrl);
    expect(sessionStorage.getItem(resumeKey)).toBe(conversationId);
    http.expectNone(startUrl);
  });

  it('uses the instant assignment from a fresh start and restores the public default for the next chat', async () => {
    openAt(publicKey);
    await mount();
    http.expectOne(configUrl).flush(publicRead({ pacing }));
    await settle();
    type('Hello');
    sendButton().click();
    await settle();
    http.expectOne(startUrl).flush({ conversationId, agentName: 'Nabra', pacing: null });
    await settle();
    const request = http.expectOne(messagesUrl);
    expect(host().querySelector('[data-testid="chat-listening"]')).toBeNull();
    expect(sendButton().disabled).toBe(true);
    type('Next');
    sendButton().click();
    await settle();
    http.expectNone(messagesUrl);
    const sent = turn('Hello');
    request.flush(sent);
    await settle();
    http
      .expectOne(messagesUrl)
      .flush({ items: [sent.customerMessage, sent.reply], handling: 'Ai', nextCursor: null });
    await settle();
    expect(composer().value).toBe('Next');
    sendButton().click();
    await settle();
    expect(sendButton().disabled).toBe(true);
    expect(host().querySelector('[data-testid="chat-listening"]')).toBeNull();
    http.expectOne(messagesUrl).flush(turn('Next'));
    await settle();
    restartButton()!.click();
    await settle();
    await sendFirst('A fresh start');
    expect(sendButton().disabled).toBe(false);
    expect(host().querySelector('[data-testid="chat-listening"]')).not.toBeNull();
    const next = turn('A fresh start');
    http.expectOne(messagesUrl).flush(next);
    await settle();
    http
      .expectOne(messagesUrl)
      .flush({ items: [next.customerMessage, next.reply], handling: 'Ai', nextCursor: null });
    await settle();
  });

  it('accepts a correction before the first start returns, preserving order and a single canonical reply', async () => {
    openAt(publicKey);
    await mount();
    http.expectOne(configUrl).flush(publicRead({ pacing }));
    await settle();
    type('Hello');
    sendButton().click();
    await settle();
    const start = http.expectOne(startUrl);
    expect(composer().value).toBe('');
    expect(host().querySelector('[data-testid="chat-listening"]')).not.toBeNull();
    expect(sendButton().textContent?.trim()).toBe('Send');
    expect(host().querySelector('.delivery-pending app-icon')).not.toBeNull();
    expect(host().querySelector('.delivery-pending .visually-hidden')?.textContent?.trim()).toBe(
      'Sending…',
    );
    type('Opening hours?');
    sendButton().click();
    await settle();
    expect(host().querySelectorAll('[data-sender="Customer"]')).toHaveLength(2);
    http.expectNone(startUrl);
    start.flush({ conversationId, agentName: 'Nabra' });
    await settle();
    const earlier = http.expectOne(messagesUrl);
    const first = turn('Hello').customerMessage;
    const last = turn('Opening hours?');
    expect(earlier.request.body.text).toBe('Hello');
    const rt = TestBed.inject(PublicChatRealtime) as unknown as FakePublicChatRealtime;
    rt.listens[0].onChanged();
    await settle();
    const notice = http.expectOne((r) => r.method === 'GET' && r.url === messagesUrl);
    expect(notice.request.headers.get('X-Client-Message-Id')).toBe(
      earlier.request.body.clientMessageId,
    );
    notice.flush({
      items: [first],
      submittedMessageId: first.id,
      nextCursor: null,
      handling: 'Ai',
    });
    await settle();
    const correction = http.expectOne(messagesUrl);
    expect(correction.request.body.clientMessageId).not.toBe(earlier.request.body.clientMessageId);
    expect(correction.request.body.text).toBe('Opening hours?');
    type('Still writing');
    correction.flush(last);
    await settle();
    earlier.flush({ customerMessage: first, reply: null, handling: 'Ai' });
    await settle();
    http.expectOne(messagesUrl).flush({
      items: [first, last.customerMessage, last.reply],
      nextCursor: null,
      handling: 'Ai',
    });
    await settle();
    expect(host().querySelectorAll('[data-sender="AiAgent"]')).toHaveLength(1);
    expect(host().querySelectorAll('[data-sender="Customer"]')).toHaveLength(2);
    expect(host().querySelector('.delivery-pending')).toBeNull();
    expect(host().querySelector('[data-testid="chat-typing"]')).toBeNull();
    expect(composer().value).toBe('Still writing');
    expect(text()).not.toContain('This chat is with');
  });

  it('shows a single reply with two readable bubbles and only one rating when reopening the chat', async () => {
    openAt(publicKey);
    sessionStorage.setItem(resumeKey, conversationId);
    await mount();
    http.expectOne(configUrl).flush(publicRead());
    await settle();
    const sent = turn('Opening hours?');
    const answer = {
      ...sent.reply,
      text: 'The lab closes at 6 pm.\n\nWould you like to schedule collection?',
    };
    http
      .expectOne(messagesUrl)
      .flush({ items: [sent.customerMessage, answer], nextCursor: null, handling: 'Ai', pacing });
    await settle();
    expect(host().querySelectorAll('[data-sender="AiAgent"]')).toHaveLength(1);
    expect(host().querySelectorAll('.bubble-ai')).toHaveLength(2);
    expect(host().querySelectorAll('[data-testid="chat-helpful"]')).toHaveLength(1);
    expect(host().querySelector('[data-testid="chat-typing"]')).toBeNull();
  });

  it('keeps a stored but unanswered turn actionable and clears the error only when a late reply is confirmed', async () => {
    openAt(publicKey);
    await mount();
    http.expectOne(configUrl).flush(publicRead({ pacing }));
    await settle();
    await sendFirst('Need help');
    const request = http.expectOne(messagesUrl);
    const sent = turn('Need help');
    request.flush(
      { title: 'AI generation timed out', detail: 'No answer.' },
      { status: 504, statusText: 'Gateway Timeout' },
    );
    await settle();
    http.expectOne(messagesUrl).flush({
      items: [sent.customerMessage],
      submittedMessageId: sent.customerMessage.id,
      handling: 'Ai',
      nextCursor: null,
    });
    await settle();
    expect(alertText()).toContain('no answer came back');
    expect(host().querySelector('[data-testid="chat-retry-message"]')).not.toBeNull();
    expect(host().querySelectorAll('[data-sender="Customer"]')).toHaveLength(1);
    const rt = TestBed.inject(PublicChatRealtime) as unknown as FakePublicChatRealtime;
    rt.listens[0].onChanged();
    await settle();
    http
      .expectOne(messagesUrl)
      .flush({ items: [sent.customerMessage, sent.reply], handling: 'Ai', nextCursor: null });
    await settle();
    expect(alertText()).toBe('');
    expect(host().querySelector('[data-testid="chat-retry-message"]')).toBeNull();
    expect(host().querySelectorAll('[data-sender="AiAgent"]')).toHaveLength(1);
  });

  it('keeps a failed message retry separate from the next draft and reuses the exact request id', async () => {
    openAt(publicKey);
    await mount();
    http.expectOne(configUrl).flush(publicRead({ pacing }));
    await settle();
    await sendFirst('Need help');
    const send = http.expectOne(messagesUrl);
    type('newer draft');
    send.error(new ProgressEvent('error'));
    await settle();
    const check = http.expectOne(messagesUrl);
    expect(check.request.headers.get('X-Client-Message-Id')).toBe(
      send.request.body.clientMessageId,
    );
    check.flush({ items: [], handling: 'Ai', nextCursor: null });
    await settle();
    host().querySelector<HTMLButtonElement>('[data-testid="chat-retry-message"]')!.click();
    await settle();
    const retry = http.expectOne(messagesUrl);
    expect(retry.request.body).toEqual(send.request.body);
    const sent = turn('Need help');
    retry.flush(sent);
    await settle();
    http
      .expectOne(messagesUrl)
      .flush({ items: [sent.customerMessage, sent.reply], handling: 'Ai', nextCursor: null });
    await settle();
    expect(composer().value).toBe('newer draft');
    expect(host().querySelector('[data-testid="chat-retry-message"]')).toBeNull();
  });

  it('keeps the ordinary hosted chat focused on support', async () => {
    await open();
    expect(host().querySelector('[data-testid="waitlist-open"]')).toBeNull();
    expect(host().querySelector('app-visitor-waitlist')).toBeNull();
    expect(sendButton()).toBeTruthy();
  });

  it('registers a size using only the dedicated waitlist cookie, with no support conversation or stored ID', async () => {
    openAt(publicKey + '?waitlist=1&variant=SHOE-38');
    await mount();
    http.expectOne(configUrl).flush(publicRead());
    await settle();
    const control = waitlistControl;
    expect(control<HTMLInputElement>('variant').value).toBe('SHOE-38');
    expect(control<HTMLButtonElement>('request').disabled).toBe(true);
    http.expectOne(waitlistUrl + '?variant=SHOE-38').flush({ variant: 'SHOE-38', consent: 'none' });
    await settle();
    expect(control('status').textContent).toContain('no request');
    http.expectNone(startUrl);
    control<HTMLInputElement>('consent').click();
    await settle();
    control('request').click();
    const grant = http.expectOne(waitlistUrl + '/request');
    expect(grant.request.body).toEqual({ variant: 'SHOE-38', affirmativeConsent: true });
    grant.flush({ variant: 'SHOE-38', consent: 'granted' });
    await settle();
    http
      .expectOne(waitlistUrl + '/campaign-consent?variant=SHOE-38')
      .flush({ stockAlert: false, welcomeOffers: false });
    await settle();
    expect(
      host().querySelector<HTMLButtonElement>('[data-testid="visitor-campaign-save"]')?.disabled,
    ).toBe(true);
    expect(control('status').textContent).toContain('on the waitlist');
    control('withdraw').click();
    http.expectOne(waitlistUrl + '/withdraw').flush({ variant: 'SHOE-38', consent: 'withdrawn' });
    await settle();
    expect(control('status').textContent).toContain('withdrawn');
    expect(sessionStorage.getItem(resumeKey)).toBeNull();
    http.expectNone(startUrl);
    http.expectNone(messagesUrl);
  });

  it('lets a standalone visitor check and withdraw after the store pauses new requests', async () => {
    openAt(publicKey + '?waitlist=1&variant=BOOT-39');
    await mount();
    http.expectOne(configUrl).flush(publicRead({ available: false }));
    await settle();
    http
      .expectOne(waitlistUrl + '?variant=BOOT-39')
      .flush({ variant: 'BOOT-39', consent: 'granted' });
    await settle();
    expect(waitlistControl('request')).toBeNull();
    waitlistControl('withdraw').click();
    http.expectOne(waitlistUrl + '/withdraw').flush({ variant: 'BOOT-39', consent: 'withdrawn' });
    await settle();
    expect(text()).toContain('Your request was withdrawn');
    http.expectNone(startUrl);
  });

  it('returns an older authenticated visitor to their original request and support history', async () => {
    openAt(publicKey + '?waitlist=1&variant=BOOT-39');
    sessionStorage.setItem(resumeKey, conversationId);
    await mount();
    http.expectOne(configUrl).flush(publicRead());
    await settle();
    http
      .expectOne(legacyWaitlistUrl + '?variant=BOOT-39')
      .flush({ variant: 'BOOT-39', consent: 'granted' });
    await settle();
    waitlistControl('withdraw').click();
    http
      .expectOne(legacyWaitlistUrl + '/withdraw')
      .flush({ variant: 'BOOT-39', consent: 'withdrawn' });
    await settle();
    host().querySelector<HTMLButtonElement>('.waitlist-visitor .back')!.click();
    http
      .expectOne(messagesUrl)
      .flush({ items: [turn('Existing support message').customerMessage], handling: 'Ai' });
    await settle();
    expect(text()).toContain('Existing support message');
    expect(sessionStorage.getItem(resumeKey)).toBe(conversationId);
    http.expectNone(startUrl);
    http.expectNone((req) => req.url.startsWith(waitlistUrl));
  });

  it('discards the previous variant result and establishes its cookie before a manually entered size is requested', async () => {
    openAt(publicKey + '?waitlist=1&variant=SHOE-38');
    await mount();
    http.expectOne(configUrl).flush(publicRead());
    await settle();
    const previous = http.expectOne(waitlistUrl + '?variant=SHOE-38');
    const size = waitlistControl<HTMLInputElement>('variant');
    size.value = 'BOOT-39';
    size.dispatchEvent(new Event('input'));
    previous.flush({ variant: 'SHOE-38', consent: 'granted' });
    await settle();
    expect(waitlistControl('status').textContent).not.toContain('SHOE-38');
    expect(waitlistControl('withdraw')).toBeNull();
    waitlistControl<HTMLInputElement>('consent').click();
    await settle();
    waitlistControl('request').click();
    http.expectNone(waitlistUrl + '/request');
    http.expectOne(waitlistUrl + '?variant=BOOT-39').flush({ variant: 'BOOT-39', consent: 'none' });
    await settle();
    const grant = http.expectOne(waitlistUrl + '/request');
    expect(grant.request.body.variant).toBe('BOOT-39');
    grant.flush(null, { status: 503, statusText: 'Response unavailable' });
    await settle();
    expect(alertText()).toContain('could not be confirmed');
    waitlistControl('check').click();
    http
      .expectOne(waitlistUrl + '?variant=BOOT-39')
      .flush({ variant: 'BOOT-39', consent: 'granted' });
    await settle();
    expect(waitlistControl('status').textContent).toContain('on the waitlist');
    http
      .expectOne(waitlistUrl + '/campaign-consent?variant=BOOT-39')
      .flush({ stockAlert: false, welcomeOffers: false });
    await settle();
    http.expectNone(startUrl);
  });

  describe("the workspace's look", () => {
    const panel = (): HTMLElement => host().querySelector('app-chat-panel') as HTMLElement;
    const root = document.documentElement;

    async function openWith(overrides: Record<string, unknown>): Promise<void> {
      openAt(publicKey);
      await mount();
      http.expectOne(configUrl).flush(publicRead(overrides));
      await settle();
    }

    beforeEach(() => root.setAttribute('data-theme', 'light'));
    afterEach(() => root.removeAttribute('data-theme'));

    it("heads the chat with the workspace's name, as text", async () => {
      await openWith({ workspaceName: '<img src=x onerror=alert(1)>' });

      const title = host().querySelector('[data-testid="chat-title"]');

      expect(title?.textContent).toContain('<img src=x onerror=alert(1)>');
      expect(title?.querySelector('img')).toBeNull();
    });

    it("shows the workspace's greeting, as its own words", async () => {
      await openWith({ greeting: 'Hello from Northwind.' });

      expect(host().querySelector('[data-testid="chat-greeting"]')?.textContent).toContain(
        'Hello from Northwind.',
      );
    });

    // Calm Glass (Phase 39.5b): the workspace's colour stands in for emerald on
    // the tile and Send only in a theme where every contrast pair holds.
    const brand = (name: string): string => panel().style.getPropertyValue(name);

    it('wears a navy accent in the light look only: it sinks into the dark ground', async () => {
      await openWith({ accentColor: '#1d3557' });

      expect(brand('--chat-brand-light')).toBe('#1d3557');
      expect(brand('--chat-on-brand-light')).toBe('#ffffff');
      expect(brand('--chat-brand-dark')).toBe('');
      expect(brand('--chat-on-brand-dark')).toBe('');
    });

    it('wears a pale accent in the dark look only, with the ink that reads on it', async () => {
      await openWith({ accentColor: '#FFE066' });

      expect(brand('--chat-brand-light')).toBe('');
      expect(brand('--chat-brand-dark')).toBe('#ffe066');
      expect(brand('--chat-on-brand-dark')).toBe('#111827');
    });

    it.each(['red;background:url(x)', '#fff', ' #1d3557', 'var(--x)', '#2e8b57'])(
      'keeps emerald for the accent %s, silently',
      async (accentColor) => {
        await openWith({ accentColor });

        expect(brand('--chat-brand-light')).toBe('');
        expect(brand('--chat-brand-dark')).toBe('');
        expect(panel().getAttribute('style') ?? '').not.toContain('url');
        expect(host().querySelector('[role="alert"]')).toBeNull();
      },
    );

    it("draws the workspace's first letter on its tile, and says who answers", async () => {
      await openWith({ workspaceName: 'northwind', agentName: 'Concierge' });

      expect(host().querySelector('.chat-tile')?.textContent?.trim()).toBe('N');
      expect(host().querySelector('[data-testid="chat-status"]')?.textContent).toContain(
        'Concierge',
      );
      expect(host().querySelector('app-brand-mark')).toBeNull();
    });

    it('says "Powered by Nabra" quietly, without a link', async () => {
      await openWith({});

      const powered = host().querySelector('.chat-powered');

      expect(powered?.textContent?.trim()).toBe('Powered by Nabra');
      expect(powered?.closest('a')).toBeNull();
    });

    it('asks for the greeting in the page language', async () => {
      openAt(publicKey);
      await mount([{ provide: APP_LANGUAGE, useValue: 'ar' }]);

      http
        .expectOne(`/api/public/webchat/${publicKey}?lang=ar`)
        .flush(publicRead({ greeting: 'أهلًا بك في نورثويند.' }));
      await settle();

      expect(host().querySelector('[data-testid="chat-greeting"]')?.textContent).toContain(
        'أهلًا بك في نورثويند.',
      );
    });

    it('applies a configured theme over the system one', async () => {
      await openWith({ theme: 'Dark' });
      expect(root.getAttribute('data-theme')).toBe('dark');

      root.setAttribute('data-theme', 'dark');
      await openWith({ theme: 'Light' });
      expect(root.getAttribute('data-theme')).toBe('light');
    });

    it('leaves the system theme alone for System, and for a value it does not know', async () => {
      root.setAttribute('data-theme', 'dark');

      await openWith({ theme: 'System' });
      expect(root.getAttribute('data-theme')).toBe('dark');

      await openWith({ theme: 'Sepia' });
      expect(root.getAttribute('data-theme')).toBe('dark');
    });

    it('never touches a stored admin theme', async () => {
      const setItem = vi.spyOn(Storage.prototype, 'setItem');

      await openWith({ theme: 'Dark' });

      expect(setItem.mock.calls.map(([key]) => key)).not.toContain('omniai.theme');
      setItem.mockRestore();
    });

    it('draws only the lockup until the read answers, so the chat cannot flash', async () => {
      openAt(publicKey);
      await mount();

      expect(host().querySelector('[data-testid="chat-loading"]')).not.toBeNull();
      expect(host().querySelector('app-chat-panel')).toBeNull();

      http.expectOne(configUrl).flush(publicRead({ theme: 'Dark' }));
      await settle();

      expect(host().querySelector('[data-testid="chat-loading"]')).toBeNull();
      expect(root.getAttribute('data-theme')).toBe('dark');
      expect(host().querySelectorAll('h1').length).toBe(1);
    });

    it('shows its failure in the panel when the read fails', async () => {
      openAt(publicKey);
      await mount();

      http
        .expectOne(configUrl)
        .flush({ title: 'Not found' }, { status: 404, statusText: 'Not Found' });
      await settle();

      expect(host().querySelector('[data-testid="chat-loading"]')).toBeNull();
      expect(host().querySelector('[data-testid="chat-failed"]')).not.toBeNull();
    });

    it('words a refused message by its code', async () => {
      await openWith({});

      await sendFirst('Hello');

      http.expectOne(messagesUrl).flush(
        {
          title: 'Too long',
          detail: 'The English sentence from the server.',
          code: 'chat.message.too_long',
        },
        { status: 400, statusText: 'Bad Request' },
      );
      await settle();
      http.expectOne(messagesUrl).flush({ items: [], nextCursor: null, handling: 'Ai' });
      await settle();

      expect(alertText()).toContain('This message is too long');
      expect(alertText()).not.toContain('The English sentence');
    });
  });

  // ---- Opening the page creates nothing --------------------------------

  it('reads the endpoint and starts no conversation on arrival', async () => {
    // The Phase 15 defect this fixes: rendering the chat used to create a
    // conversation, so every page view, refresh and crawler left an empty one in
    // somebody's workspace. `http.verify()` in afterEach is what enforces it --
    // any request beyond the config read fails this test.
    await open('Night desk');

    expect(text()).toContain('Northwind Traders');
    expect(text()).toContain('Ask anything to start the conversation.');
  });

  it('remembers nothing before the first message is sent', async () => {
    await open();

    expect(window.sessionStorage.length).toBe(0);
    expect(window.localStorage.length).toBe(0);
  });

  it('offers no new-chat action before there is a conversation to leave', async () => {
    await open();

    expect(restartButton()).toBeNull();
  });

  it('creates nothing when reopened with nothing remembered', async () => {
    // A reload before the first message. The page has no id to resume, so it
    // reads the config and stops -- exactly as a first arrival does.
    await open();
    await open();

    expect(window.sessionStorage.length).toBe(0);
  });

  // ---- The first send starts the conversation --------------------------

  it('starts a conversation on the first send and then sends the message', async () => {
    await open();

    type('When do you close?');
    sendButton().click();
    await settle();

    // The start comes first, and only because the visitor acted.
    http.expectOne(startUrl).flush({ conversationId, agentName: 'Concierge' });
    await settle();

    const request = http.expectOne(messagesUrl);

    expect(request.request.body.text).toBe('When do you close?');
    expect(request.request.body.clientMessageId).toBeTruthy();
    expect(Object.keys(request.request.body).sort()).toEqual(['clientMessageId', 'text']);

    request.flush(turn('When do you close?'));
    await settle();

    expect(text()).toContain('When do you close?');
    expect(text()).toContain('We close at six.');
    expect(composer().value).toBe('');
  });

  it('stores the conversation id only after the server confirms it', async () => {
    await open();

    type('Hello');
    sendButton().click();
    await settle();

    // Mid-flight: the start has been requested and not yet answered, so nothing
    // is remembered. A failed start must not leave a resume id pointing at a
    // conversation that was never created.
    expect(window.sessionStorage.getItem(resumeKey)).toBeNull();

    http.expectOne(startUrl).flush({ conversationId, agentName: 'Concierge' });
    await settle();

    expect(window.sessionStorage.getItem(resumeKey)).toBe(conversationId);

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();
  });

  it('stores the conversation id and nothing else', async () => {
    // The one thing this page is allowed to keep. A conversation id is not a
    // credential: it appears in an administrator's list and grants nothing. The
    // secret that opens the conversation stays in an HttpOnly cookie.
    await open();
    await sendFirst('Hello');

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();

    expect(Object.keys(window.sessionStorage)).toEqual([resumeKey]);
    expect(window.sessionStorage.getItem(resumeKey)).toBe(conversationId);
    expect(window.localStorage.length).toBe(0);
  });

  it('starts only one conversation however many messages follow', async () => {
    await open();
    await sendFirst('First');

    http.expectOne(messagesUrl).flush(turn('First'));
    await settle();

    type('Second');
    sendButton().click();
    await settle();

    // No second start request: verify() would fail on one.
    http.expectOne(messagesUrl).flush(turn('Second'));
    await settle();

    expect(text()).toContain('First');
    expect(text()).toContain('Second');
  });

  it('scopes what it remembers to the endpoint it was opened at', async () => {
    // Two chats hosted on one origin -- a staging endpoint and a live one, or two
    // different businesses -- must never resume into each other's conversation.
    await open();
    await sendFirst('Hello');

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();

    expect(window.sessionStorage.getItem(resumeKey)).toBe(conversationId);
    expect(window.sessionStorage.getItem('omniai.webchat.conversation.zzzz')).toBeNull();
  });

  // ---- Resuming after a reload -----------------------------------------

  it('resumes the remembered conversation on reload', async () => {
    window.sessionStorage.setItem(resumeKey, conversationId);

    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead());
    await settle();

    // The transcript is read for the remembered id. The browser attaches the
    // matching HttpOnly credential by itself; nothing here holds one.
    http.expectOne(messagesUrl).flush({
      items: [
        { id: 'c1', sender: 'Customer', text: 'Earlier question', sentAt: '2026-09-07T12:00:00Z' },
        { id: 'a1', sender: 'AiAgent', text: 'Earlier answer', sentAt: '2026-09-07T12:00:01Z' },
      ],
      nextCursor: null,
    });
    await settle();

    expect(text()).toContain('Earlier question');
    expect(text()).toContain('Earlier answer');

    // And no conversation was started: verify() would fail on a start request.
    expect(window.sessionStorage.getItem(resumeKey)).toBe(conversationId);
  });

  it('continues the resumed conversation without starting another', async () => {
    window.sessionStorage.setItem(resumeKey, conversationId);

    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead());
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    type('Still there?');
    sendButton().click();
    await settle();

    http.expectOne(messagesUrl).flush(turn('Still there?'));
    await settle();

    expect(text()).toContain('Still there?');
  });

  it('clears a stale conversation id and renders a fresh chat', async () => {
    // The remembered conversation has gone -- expired, or its credential is no
    // longer held. The visitor gets an empty chat and no explanation about server
    // retention, and nothing is created until they send something.
    window.sessionStorage.setItem(resumeKey, otherConversationId);

    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead());
    await settle();

    http
      .expectOne(`/api/public/webchat/conversations/${otherConversationId}/messages`)
      .flush(
        { title: 'Not found', detail: 'No such conversation.' },
        { status: 404, statusText: 'Not Found' },
      );
    await settle();

    expect(window.sessionStorage.getItem(resumeKey)).toBeNull();
    expect(text()).toContain('Ask anything to start the conversation.');
    expect(alertText()).toBe('');
  });

  it('an expired session leaves the visitor able to start again', async () => {
    // Expiry must not be a dead end. After the stale id is cleared, the next send
    // starts a new conversation exactly as a first arrival does.
    window.sessionStorage.setItem(resumeKey, otherConversationId);

    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead());
    await settle();

    http
      .expectOne(`/api/public/webchat/conversations/${otherConversationId}/messages`)
      .flush({}, { status: 404, statusText: 'Not Found' });
    await settle();

    await sendFirst('Starting over');

    http.expectOne(messagesUrl).flush(turn('Starting over'));
    await settle();

    expect(window.sessionStorage.getItem(resumeKey)).toBe(conversationId);
    expect(text()).toContain('Starting over');
  });

  it('keeps the visitor talking when a resumed transcript cannot be re-read', async () => {
    // A transcript that failed to load must not stop somebody from asking their
    // question. They start with an empty view of a conversation the server still
    // has in full.
    window.sessionStorage.setItem(resumeKey, conversationId);

    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead());
    await settle();

    http.expectOne(messagesUrl).flush({}, { status: 500, statusText: 'Server Error' });
    await settle();

    // The id is kept -- a 500 is not evidence the conversation has gone.
    expect(window.sessionStorage.getItem(resumeKey)).toBe(conversationId);
    expect(composer()).not.toBeNull();
  });

  // ---- Starting a new conversation deliberately ------------------------

  it('offers a new-chat action once a conversation exists', async () => {
    await open();
    await sendFirst('Hello');

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();

    expect(restartButton()).not.toBeNull();
  });

  it('starting a new chat creates nothing until the next message', async () => {
    await open();
    await sendFirst('Hello');

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();

    restartButton()!.click();
    await settle();

    // The remembered id is gone, the transcript is cleared, and no request was
    // made: verify() would fail on one.
    expect(window.sessionStorage.getItem(resumeKey)).toBeNull();
    expect(text()).toContain('Ask anything to start the conversation.');
    expect(text()).not.toContain('Hello');
    expect(restartButton()).toBeNull();
  });

  it('the next message after a new chat starts the next conversation', async () => {
    await open();
    await sendFirst('First conversation');

    http.expectOne(messagesUrl).flush(turn('First conversation'));
    await settle();

    restartButton()!.click();
    await settle();

    type('Second conversation');
    sendButton().click();
    await settle();

    // A fresh start, and then the message into the new conversation.
    http.expectOne(startUrl).flush({ conversationId: otherConversationId, agentName: 'Concierge' });
    await settle();

    http
      .expectOne(`/api/public/webchat/conversations/${otherConversationId}/messages`)
      .flush(turn('Second conversation'));
    await settle();

    expect(window.sessionStorage.getItem(resumeKey)).toBe(otherConversationId);
    expect(text()).toContain('Second conversation');
  });

  // ---- Rate limiting ---------------------------------------------------

  it('explains a rate limit in words a customer can act on', async () => {
    await open();
    await sendFirst('Are you there?');

    http.expectOne(messagesUrl).flush(
      { title: 'Too many requests', detail: 'Too many requests were made.' },
      {
        status: 429,
        statusText: 'Too Many Requests',
        headers: { 'Retry-After': '45' },
      },
    );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    const shown = alertText();

    expect(shown).toContain('too quickly');
    expect(shown).toContain('45 seconds');

    // Nothing about quotas, budgets, workspaces or the counter store.
    for (const leak of ['quota', 'budget', 'redis', 'workspace', 'limit', 'counter']) {
      expect(shown.toLowerCase()).not.toContain(leak);
    }
  });

  it('rounds a long wait into minutes rather than counting seconds', async () => {
    await open();
    await sendFirst('Are you there?');

    http
      .expectOne(messagesUrl)
      .flush(
        {},
        { status: 429, statusText: 'Too Many Requests', headers: { 'Retry-After': '300' } },
      );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(alertText()).toContain('5 minutes');
  });

  it('says the honest vague thing when no wait was given', async () => {
    await open();
    await sendFirst('Are you there?');

    http.expectOne(messagesUrl).flush({}, { status: 429, statusText: 'Too Many Requests' });
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(alertText()).toContain('wait a moment');
    expect(alertText()).not.toContain('NaN');
    expect(alertText()).not.toContain('undefined');
  });

  it('ignores a malformed retry hint rather than rendering it', async () => {
    await open();
    await sendFirst('Are you there?');

    http.expectOne(messagesUrl).flush(
      {},
      {
        status: 429,
        statusText: 'Too Many Requests',
        headers: { 'Retry-After': 'Wed, 21 Oct 2026 07:28:00 GMT' },
      },
    );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(alertText()).toContain('wait a moment');
    expect(alertText()).not.toContain('NaN');
  });

  it('keeps the unsent message and never retries a rate limit by itself', async () => {
    await open();
    await sendFirst('Important question');

    http.expectOne(messagesUrl).flush({}, { status: 429, statusText: 'Too Many Requests' });
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    // Their words are still in the box, and nothing was sent again: verify()
    // would fail on any further request.
    expect(composer().value).toBe('Important question');
    expect(sendButton().disabled).toBe(false);
  });

  it('marks a rate limit as a warning rather than a failure', async () => {
    // Nothing is broken and nothing was lost, so it must not read like an error.
    await open();
    await sendFirst('Are you there?');

    http.expectOne(messagesUrl).flush({}, { status: 429, statusText: 'Too Many Requests' });
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    const alert = host().querySelector('[role="alert"]');

    expect(alert?.classList.contains('alert-warning')).toBe(true);
    expect(alert?.classList.contains('alert-danger')).toBe(false);
  });

  it('handles a refused start without losing the message', async () => {
    // The first send is two requests, and the start is the one that can be rate
    // limited. The visitor's words must survive that too.
    await open();

    type('My first question');
    sendButton().click();
    await settle();

    http
      .expectOne(startUrl)
      .flush(
        {},
        { status: 429, statusText: 'Too Many Requests', headers: { 'Retry-After': '30' } },
      );
    await settle();

    expect(alertText()).toContain('too quickly');
    expect(composer().value).toBe('My first question');

    // Nothing was remembered, because nothing was created.
    expect(window.sessionStorage.getItem(resumeKey)).toBeNull();
  });

  // ---- Provider and protection-store failures --------------------------

  it.each([
    [503, 'Chat unavailable'],
    [504, 'AI generation timed out'],
    [502, 'AI generation failed'],
  ])('shows a failure for %i without inventing a reply or retrying', async (status, title) => {
    await open();
    await sendFirst('Are you there?');

    http
      .expectOne(messagesUrl)
      .flush({ title, detail: 'The reply could not be produced.' }, { status, statusText: title });
    await settle();

    // The page re-reads what the server actually stored.
    http.expectOne(messagesUrl).flush({
      items: [
        { id: 'c1', sender: 'Customer', text: 'Are you there?', sentAt: '2026-09-07T12:00:00Z' },
      ],
      nextCursor: null,
    });
    await settle();

    expect(text()).toContain('Are you there?');
    expect(text()).not.toContain('undefined');
  });

  it('reports a provider failure in words a customer can act on', async () => {
    // The shared copy is written for administrators -- "AI preview is currently
    // unavailable because no provider is configured" tells somebody who came to
    // ask about a delivery about this platform's deployment.
    await open();
    await sendFirst('Are you there?');

    http
      .expectOne(messagesUrl)
      .flush(
        { title: 'Chat unavailable', detail: 'No AI runtime is configured on this deployment.' },
        { status: 503, statusText: 'Service Unavailable' },
      );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    const shown = alertText();

    expect(shown).toContain('no answer came back just now');
    expect(shown).toContain('try sending it again');

    for (const leak of ['provider', 'preview', 'configured', 'runtime', 'deployment', 'redis']) {
      expect(shown.toLowerCase()).not.toContain(leak);
    }
  });

  it('says the same generic thing when the protection store is unavailable', async () => {
    // A visitor must not be able to tell an unreachable counter store from an
    // unconfigured provider. Both are "no answer right now".
    await open();
    await sendFirst('Are you there?');

    http
      .expectOne(messagesUrl)
      .flush(
        { title: 'Chat unavailable', detail: 'This chat is temporarily unavailable.' },
        { status: 503, statusText: 'Service Unavailable' },
      );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(alertText()).toContain('no answer came back just now');
  });

  it('never claims a message was received when the chat could not take it', async () => {
    // Phase 34 Redis drill: with the protection store down the server stored
    // nothing, yet the visitor was told "Your message was received".
    await open();
    await sendFirst('Are you there?');

    http
      .expectOne(messagesUrl)
      .flush(
        { title: 'Chat unavailable', detail: 'This chat is temporarily unavailable.' },
        { status: 503, statusText: 'Service Unavailable' },
      );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(alertText()).not.toContain('received');
    expect(alertText()).toContain('try sending it again');
  });

  it('still says the message was received when the answer timed out after it was stored', async () => {
    await open();
    await sendFirst('Are you there?');

    http
      .expectOne(messagesUrl)
      .flush(
        { title: 'AI generation timed out', detail: 'No answer.' },
        { status: 504, statusText: 'Gateway Timeout' },
      );
    await settle();

    http.expectOne(messagesUrl).flush({
      items: [
        { id: 'c1', sender: 'Customer', text: 'Are you there?', sentAt: '2026-09-07T12:00:00Z' },
      ],
      nextCursor: null,
    });
    await settle();

    expect(alertText()).toContain('Your message was received');
  });

  it('keeps the visitor’s words in the box when a send fails', async () => {
    await open();
    await sendFirst('Important question');

    http
      .expectOne(messagesUrl)
      .flush(
        { title: 'Chat unavailable', detail: 'No AI runtime is configured.' },
        { status: 503, statusText: 'Service Unavailable' },
      );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(composer().value).toBe('Important question');
  });

  // ---- Rendering and safety --------------------------------------------

  it('renders script-like content as text and never as markup', async () => {
    await open();

    const payload = '<script>alert(1)</script>';

    await sendFirst(payload);

    http.expectOne(messagesUrl).flush({
      customerMessage: {
        id: 'c1',
        sender: 'Customer',
        text: payload,
        sentAt: '2026-09-07T12:00:00Z',
      },
      reply: {
        id: 'a1',
        sender: 'AiAgent',
        text: '<img src=x onerror=alert(2)>',
        sentAt: '2026-09-07T12:00:01Z',
      },
    });
    await settle();

    expect(text()).toContain(payload);
    expect(host().querySelector('script')).toBeNull();
    expect(host().querySelector('img')).toBeNull();
  });

  it('does not send twice while a send is in flight', async () => {
    await open();
    await sendFirst('Hello');

    expect(sendButton().disabled).toBe(true);

    sendButton().click();
    await settle();

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();
  });

  it('does not put the conversation id in the address bar', async () => {
    await open();
    await sendFirst('Hello');

    http.expectOne(messagesUrl).flush(turn('Hello'));
    await settle();

    expect(window.location.pathname).toBe(`/chat/${publicKey}`);
    expect(window.location.search).toBe('');
    expect(window.location.hash).toBe('');
  });

  it('explains a bad link without mentioning a workspace', async () => {
    openAt(publicKey);
    await mount();

    http
      .expectOne(configUrl)
      .flush(
        { title: 'Not found', detail: 'No such chat.' },
        { status: 404, statusText: 'Not Found' },
      );
    await settle();

    expect(text()).toContain('not valid');
    expect(text().toLowerCase()).not.toContain('workspace');
  });

  it('says the chat is unavailable without saying why', async () => {
    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead({ available: false }));
    await settle();

    expect(text()).toContain('not available right now');
    expect(host().querySelector('textarea')).toBeNull();
  });

  it('explains an unknown link rather than showing an empty chat', async () => {
    openAt(publicKey);
    await mount();

    http
      .expectOne(configUrl)
      .flush(
        { title: 'Not found', detail: 'No such chat.' },
        { status: 404, statusText: 'Not Found' },
      );
    await settle();

    expect(text()).toContain('could not be opened');
    expect(host().querySelector('textarea')).toBeNull();
  });

  it('labels the composer and sends from an ordinary button, as the widget does', async () => {
    // One composer for the hosted page and the widget (Phase 36.9): the widget's
    // sandbox withholds allow-forms, so neither submits a form.
    await open();

    const label = host().querySelector(`label[for="${composer().id}"]`);

    expect(label?.textContent?.trim()).toBe('Your message');
    expect(sendButton().type).toBe('button');

    // The keys are said, not only known: Enter sends, Shift+Enter adds a line.
    const keys = host().querySelector(`#${composer().getAttribute('aria-describedby')}`);

    expect(keys?.textContent).toContain('Enter sends');
  });

  it('sends on Enter and keeps Shift+Enter for a new line', async () => {
    await open();

    type('First line');
    composer().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', shiftKey: true }));
    await settle();

    http.expectNone(startUrl);

    composer().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    await settle();

    http.expectOne(startUrl).flush({ conversationId, agentName: 'Concierge' });
    await settle();

    expect(http.expectOne(messagesUrl).request.body.text).toBe('First line');
  });

  it('announces the transcript and its status messages', async () => {
    // A rate limit or a failure that only appeared visually would leave somebody
    // typing into a box that is quietly refusing them.
    await open();

    expect(host().querySelector('[aria-live="polite"]')).not.toBeNull();

    await sendFirst('Are you there?');

    http.expectOne(messagesUrl).flush({}, { status: 429, statusText: 'Too Many Requests' });
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(host().querySelector('[role="alert"]')).not.toBeNull();
  });

  // ---- A person takes over ---------------------------------------------

  it('says a person will reply, and shows no fake typing indicator', async () => {
    // A turn with no reply is not an error. Showing one would tell a visitor
    // their message did not arrive, when it did — and a typing indicator when
    // nobody may be at their desk is a promise the platform cannot keep.
    await open();
    await sendFirst('Where is my order?');

    http.expectOne(messagesUrl).flush(humanTurn('Where is my order?'));
    await settle();

    expect(text()).toContain('A support team member will reply here.');
    expect(text()).not.toContain('is typing');
    expect(alertText()).toBe('');

    // The visitor's own message is on screen, and no reply was invented.
    expect(text()).toContain('Where is my order?');
  });

  it('labels a reply from a person Support, never an employee', async () => {
    // The disclosure boundary as the visitor sees it. The server sends a role
    // and no identity, and this asserts the client renders the role.
    window.sessionStorage.setItem(resumeKey, conversationId);

    openAt(publicKey);
    await mount();

    http.expectOne(configUrl).flush(publicRead());
    await settle();

    http.expectOne(messagesUrl).flush({
      items: [
        { id: 'c1', sender: 'Customer', text: 'Where is it?', sentAt: '2026-09-07T12:00:00Z' },
        {
          id: 'h1',
          sender: 'HumanAgent',
          text: 'We refunded it this morning.',
          sentAt: '2026-09-07T12:01:00Z',
        },
      ],
      nextCursor: null,

      // The server sends the mode with every transcript read, which is how a
      // visitor learns a person has taken over without waiting for them to
      // reply. A fixture without it would be testing a response shape the API
      // does not produce.
      handling: 'Human',
    });
    await settle();

    expect(text()).toContain('Support');
    expect(text()).toContain('We refunded it this morning.');

    // Nothing resembling a colleague's address reached the page.
    expect(text()).not.toContain('@');

    // A resumed conversation that already has a human reply is known to be in
    // human mode, so the visitor is told rather than left waiting on an AI.
    expect(text()).toContain('A support team member will reply here.');
  });

  // ---- One message, once (Phase 38.8) ------------------------------------
  //
  // Since 38.7a the server announces the customer's message as soon as it is
  // stored, and this page re-reads on every announcement. The send's own answer
  // and the re-reads can arrive in either order; every state in between must
  // show each message exactly once, in the transcript's order.

  describe('one message, once', () => {
    const asked = turn('When do you close?');

    const ids = (): string[] =>
      [...host().querySelectorAll('[data-testid="chat-message"]')].map(
        (row) =>
          `${row.getAttribute('data-sender')}:${row.textContent?.replace(/\s+/g, ' ').trim()}`,
      );

    const announce = (): void => {
      const realtime = TestBed.inject(PublicChatRealtime) as unknown as FakePublicChatRealtime;

      realtime.listens.at(-1)!.onChanged();
    };

    const reRead = (items: unknown[]) =>
      http
        .expectOne({ method: 'GET', url: messagesUrl })
        .flush({ items, nextCursor: null, handling: 'Ai' });

    const answer = () => http.expectOne({ method: 'POST', url: messagesUrl }).flush(asked);

    it.each(['unchanged', 'edited', 'retyped'])(
      'recovers the answered draft when %s',
      async (mode) => {
        const question = asked.customerMessage.text;
        await open();
        await sendFirst(question);
        const send = http.expectOne({ method: 'POST', url: messagesUrl });
        const submission = send.request.body.clientMessageId;
        send.flush({}, { status: 503, statusText: 'Unavailable' });
        await settle();
        const receipt = http.expectOne({ method: 'GET', url: messagesUrl });
        expect(receipt.request.headers.get('X-Client-Message-Id')).toBe(submission);
        receipt.flush({
          items: [asked.customerMessage],
          submittedMessageId: asked.customerMessage.id,
          handling: 'Ai',
        });
        await settle();
        expect(composer().value).toBe(question);

        if (mode !== 'unchanged') type('A new question');
        if (mode === 'retyped') type(question);
        announce();
        await settle();
        http.expectOne(messagesUrl).flush({
          items: [asked.customerMessage],
          nextCursor: 10,
          submittedMessageId: asked.customerMessage.id,
        });
        await settle();
        http
          .expectOne(messagesUrl + '?after=10')
          .flush({ items: [{ ...asked.reply, sender: 'HumanAgent' }], handling: 'Human' });
        await settle();
        expect(composer().value).toBe(
          mode === 'unchanged' ? '' : mode === 'edited' ? 'A new question' : question,
        );
        expect(alertText()).toBe('');
        announce();
        await settle();
        const tail = http.expectOne(messagesUrl + '?after=10');
        expect(tail.request.headers.has('X-Client-Message-Id')).toBe(false);
        tail.flush({ items: [{ ...asked.reply, sender: 'HumanAgent' }], handling: 'Human' });
        await settle();
        expect(ids()).toHaveLength(2);
      },
    );

    it('keeps an unconfirmed draft when an older exchange contains the same question', async () => {
      await open();
      await sendFirst(asked.customerMessage.text);
      http
        .expectOne({ method: 'POST', url: messagesUrl })
        .flush({}, { status: 503, statusText: 'Unavailable' });
      await settle();
      reRead([asked.customerMessage, asked.reply]);
      await settle();
      announce();
      await settle();
      reRead([asked.customerMessage, asked.reply]);
      await settle();
      expect(composer().value).toBe(asked.customerMessage.text);
      expect(alertText()).not.toBe('');
    });

    it.each(['retry', 'edited'])(
      'keeps the submission key only for an uncertain unchanged draft (%s)',
      async (mode) => {
        await open();
        await sendFirst(asked.customerMessage.text);
        const pending = http.expectOne(messagesUrl);
        const submission = pending.request.body.clientMessageId;
        pending.error(new ProgressEvent('error'));
        await settle();
        const read = http.expectOne(messagesUrl);
        expect(read.request.headers.get('X-Client-Message-Id')).toBe(submission);
        read.error(new ProgressEvent('error'));
        await settle();
        if (mode === 'edited') type('What about pickup?');
        sendButton().click();
        await settle();
        const retry = http.expectOne(messagesUrl);
        if (mode === 'retry') expect(retry.request.body.clientMessageId).toBe(submission);
        else expect(retry.request.body.clientMessageId).not.toBe(submission);
        retry.flush(turn(retry.request.body.text));
        await settle();
        expect(composer().value).toBe('');
        expect(host().querySelectorAll('[data-testid="chat-message"]')).toHaveLength(2);
      },
    );

    it.each(['resume', 'live'])('includes response 51 after the first page on %s', async (mode) => {
      const first = Array.from({ length: 50 }, (_, i) => ({
        id: 'm' + i,
        sender: i % 2 ? 'HumanAgent' : 'Customer',
        text: 'Earlier line ' + i,
        sentAt: '2026-09-07T12:00:00Z',
      }));
      window.sessionStorage.setItem(resumeKey, conversationId);
      openAt(publicKey);
      await mount();
      http.expectOne(configUrl).flush(publicRead());
      await settle();
      if (mode === 'live') {
        http
          .expectOne(messagesUrl)
          .flush({ items: first.slice(0, 49), nextCursor: null, handling: 'Human' });
        await settle();
        announce();
        await settle();
      }
      http.expectOne(messagesUrl).flush({ items: first, nextCursor: 50, handling: 'Human' });
      await settle();
      const tail = http.expectOne(messagesUrl + '?after=50');

      tail.flush({
        items: [
          {
            id: 'm51',
            sender: 'HumanAgent',
            text: 'Please use our pickup service.',
            sentAt: '2026-09-07T12:01:00Z',
          },
        ],
        nextCursor: null,
        handling: 'Human',
      });
      await settle();

      expect(text()).toContain('Earlier line 49');
      expect(text()).toContain('Please use our pickup service.');
    });

    const action = (name: string): HTMLButtonElement =>
      host().querySelector<HTMLButtonElement>('[data-testid="chat-' + name + '"]')!;
    const feedbackUrl = messagesUrl.replace('/messages', '/feedback');

    it('sends feedback for the latest AI message on a click and resets it for the next answer', async () => {
      await open();
      await sendFirst(asked.customerMessage.text);
      answer();
      await settle();
      http.expectNone(feedbackUrl);
      action('helpful').click();
      await settle();
      const rating = http.expectOne({ method: 'POST', url: feedbackUrl });
      expect(rating.request.body).toEqual({ messageId: asked.reply.id, helpful: true });
      expect(rating.request.headers.has('X-OmniAI-Embed-Session')).toBe(false);
      rating.flush(null, { status: 204, statusText: 'No Content' });
      await settle();
      expect(text()).toContain('Thanks for your feedback.');
      expect(ids()).toHaveLength(2);
      announce();
      await settle();
      reRead([
        asked.customerMessage,
        asked.reply,
        { ...asked.reply, sender: 'HumanAgent', id: 'h1', text: 'Hi there.' },
      ]);
      await settle();
      expect(action('helpful')).toBeTruthy();
      expect(text()).not.toContain('Thanks for your feedback.');
      http.expectNone(feedbackUrl);
    });

    it('only prefills a service suggestion, then asks a person without discarding it', async () => {
      await open();
      action('services').click();
      await settle();
      expect(composer().value).toBe('What services do you offer?');
      http.expectNone(startUrl);
      action('request-staff').click();
      await settle();
      http.expectOne(startUrl).flush({ conversationId, agentName: 'Concierge' });
      await settle();
      const send = http.expectOne(messagesUrl);
      expect(send.request.body.text).toBe('I need a human');
      send.flush(humanTurn('I need a human'));
      await settle();
      expect(composer().value).toBe('What services do you offer?');
      expect(action('request-staff')).toBeNull();
      expect(host().querySelector('[data-testid="chat-handover"]')).not.toBeNull();
    });

    it('shows the answer once when it comes before the re-read', async () => {
      await open();
      await sendFirst('When do you close?');

      answer();
      await settle();

      expect(ids()).toEqual([
        'Customer:You: When do you close?',
        'AiAgent:Concierge We close at six.',
      ]);

      announce();
      await settle();
      reRead([asked.customerMessage, asked.reply]);
      await settle();

      expect(ids()).toEqual([
        'Customer:You: When do you close?',
        'AiAgent:Concierge We close at six.',
      ]);
    });

    it('shows the stored message once when the re-read comes before the answer', async () => {
      await open();
      await sendFirst('When do you close?');

      // "Stored": the message is read while the AI is still answering.
      announce();
      await settle();
      reRead([asked.customerMessage]);
      await settle();

      expect(ids()).toEqual(['Customer:You: When do you close?']);

      answer();
      await settle();

      expect(ids()).toEqual([
        'Customer:You: When do you close?',
        'AiAgent:Concierge We close at six.',
      ]);
      expect(composer().value).toBe('');
    });

    it('adds nothing when the answer replays what the settled re-read showed', async () => {
      await open();
      await sendFirst('When do you close?');

      announce();
      await settle();
      reRead([asked.customerMessage, asked.reply]);
      await settle();

      answer();
      await settle();

      expect(ids()).toEqual([
        'Customer:You: When do you close?',
        'AiAgent:Concierge We close at six.',
      ]);
    });

    it('announces each message once, through one polite list', async () => {
      await open();
      await sendFirst('When do you close?');

      announce();
      await settle();
      reRead([asked.customerMessage]);
      await settle();
      answer();
      await settle();

      const log = host().querySelectorAll('[aria-live="polite"]');

      expect(log).toHaveLength(1);
      expect(log[0].querySelectorAll('[data-testid="chat-message"]')).toHaveLength(2);
    });
  });
});
