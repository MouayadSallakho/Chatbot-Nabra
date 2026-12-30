import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { APP_LANGUAGE } from '@app/core/i18n/language';
import { PublicChatRealtime } from '@app/core/realtime/public-chat-realtime';
import { FakePublicChatRealtime } from '@app/testing/test-doubles';
import { EmbedBridge } from '../embed-bridge';
import { EmbedChatApi } from '../embed-chat-api';
import { EmbedSessionStore } from '../embed-session';
import { EmbedChat } from './embed-chat';

describe('EmbedChat', () => {
  const publicKey = 'aaaaaaaaaaaaaaaaaaaaaa';
  const parentOrigin = 'https://shop.example.com';
  const conversationId = '11111111-1111-7111-8111-111111111111';
  const credential = 'ZmFrZS1lbWJlZC1jcmVkZW50aWFs';
  // The frame sends its language with the public read (Phase 39.1).
  const baseUrl = `/api/public/embed/${publicKey}`;
  const configUrl = `${baseUrl}?lang=en`;
  const messagesUrl = `/api/public/embed/conversations/${conversationId}/messages`;

  let fixture: ComponentFixture<EmbedChat>;
  let http: HttpTestingController;
  let parent: { postMessage: ReturnType<typeof vi.fn> };
  let realParent: Window;
  let path: string;

  const config = (overrides: Record<string, unknown> = {}) => ({
    agentName: 'Concierge',
    isAvailable: true,
    greeting: null,
    accentColor: '#2563eb',
    launcherPosition: 'Right',
    theme: 'System',
    workspaceName: 'Northwind',
    ...overrides,
  });

  const message = (id: string, sender: string, text: string) => ({
    id,
    sender,
    text,
    sentAt: '2026-09-13T10:00:00Z',
  });

  function deliverInit(): void {
    const event = new MessageEvent('message', {
      data: { type: 'omniai:v1:init' },
      origin: parentOrigin,
    });

    Object.defineProperty(event, 'source', { value: parent });

    window.dispatchEvent(event);
  }

  async function settle(): Promise<void> {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve, 0));
    fixture.detectChanges();
  }

  /** Mounts the widget and completes the handshake, leaving the config pending. */
  async function mount(extra: unknown[] = []): Promise<void> {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        EmbedChatApi,
        EmbedSessionStore,
        EmbedBridge,
        { provide: PublicChatRealtime, useClass: FakePublicChatRealtime },
        ...(extra as []),
      ],
    });

    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(EmbedChat);
    fixture.detectChanges();

    // The loader's handshake. Without it the widget asks the server nothing,
    // because it does not yet know which website it is on.
    deliverInit();
    await settle();
  }

  /** Mounts, hands over a configuration, and opens the panel. */
  async function open(overrides: Record<string, unknown> = {}): Promise<void> {
    await mount();

    http.expectOne(configUrl).flush(config(overrides));
    await settle();

    launcher()!.click();
    await settle();
  }

  const host = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const text = (): string => host().textContent ?? '';
  const launcher = (): HTMLButtonElement | null =>
    host().querySelector('[data-testid="chat-launcher"]');
  const composer = (): HTMLTextAreaElement | null =>
    host().querySelector('[data-testid="chat-input"]');

  const button = (label: string): HTMLButtonElement | undefined =>
    [...host().querySelectorAll('button')].find((candidate) =>
      candidate.textContent?.includes(label),
    );

  async function type(value: string): Promise<void> {
    const box = composer()!;

    box.value = value;
    box.dispatchEvent(new Event('input'));
    await settle();
  }

  beforeEach(() => {
    path = window.location.pathname;
    window.history.replaceState({}, '', `/embed/${publicKey}`);

    parent = { postMessage: vi.fn() };
    realParent = window.parent;
    Object.defineProperty(window, 'parent', { value: parent, configurable: true });

    window.sessionStorage.clear();
  });

  afterEach(() => {
    http.verify();
    Object.defineProperty(window, 'parent', { value: realParent, configurable: true });
    window.history.replaceState({}, '', path);
    window.sessionStorage.clear();
    document.documentElement.removeAttribute('data-theme');

    for (const element of [document.documentElement, document.body]) {
      element.style.removeProperty('color-scheme');
      element.style.removeProperty('background-color');
    }
  });

  it('asks the server nothing until the browser has told it which website it is on', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        EmbedChatApi,
        EmbedSessionStore,
        EmbedBridge,
      ],
    });

    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(EmbedChat);
    fixture.detectChanges();
    await settle();

    // No handshake has happened, so there is no origin to name and nothing to
    // ask about. verify() in afterEach proves no request was made.
    expect(launcher()).toBeNull();
  });

  it('adopts a paced start assignment even when the widget config was instant', async () => {
    await open({ pacing: null });
    await type('Hello');
    const send = host().querySelector<HTMLButtonElement>('[data-testid="chat-send"]')!;
    send.click();
    await settle();
    await type('new draft');
    http.expectOne(baseUrl + '/conversations').flush({
      conversationId,
      credential,
      agentName: 'Concierge',
      pacing: {
        listeningMs: 1200,
        maxGroupMs: 3000,
        typingIndicator: true,
        splitReplies: false,
        bubbleGapMs: 600,
      },
    });
    await settle();
    const request = http.expectOne(messagesUrl);
    expect(request.request.body.text).toBe('Hello');
    expect(send.disabled).toBe(false);
    expect(host().querySelector('[data-testid="chat-listening"]')).not.toBeNull();
    const initial = message('initial', 'Customer', 'Hello');
    request.flush({ customerMessage: initial, handling: 'Ai', reply: null });
    await settle();
    http.expectOne(messagesUrl).flush({ items: [initial], handling: 'Ai', nextCursor: null });
    await settle();
    expect(composer()?.value).toBe('new draft');
  });

  it('lets a visitor interrupt the paced reply with a staff request and never revives AI on a late response', async () => {
    await open({
      pacing: {
        listeningMs: 1200,
        maxGroupMs: 3000,
        typingIndicator: true,
        splitReplies: false,
        bubbleGapMs: 600,
      },
    });
    await type('Can I ask?');
    host().querySelector<HTMLButtonElement>('[data-testid="chat-send"]')!.click();
    await settle();
    http
      .expectOne(baseUrl + '/conversations')
      .flush({ conversationId, credential, agentName: 'Concierge' });
    await settle();
    const send = http.expectOne(messagesUrl);
    const question = message('initial', 'Customer', 'Can I ask?');
    const staff = message('staff', 'Customer', 'I need a human');
    await type('Keep this');
    host().querySelector<HTMLButtonElement>('[data-testid="chat-request-staff"]')!.click();
    await settle();
    const request = http.expectOne(messagesUrl);
    expect(request.request.body.text).toBe('I need a human');
    expect(request.request.headers.get('X-OmniAI-Embed-Session')).toBe(credential);
    request.flush({ customerMessage: staff, handling: 'Human', reply: null });
    await settle();
    expect(host().querySelector('[data-testid="chat-typing"]')).toBeNull();
    send.flush({ customerMessage: question, handling: 'Ai', reply: null });
    await settle();
    expect(host().querySelector('[data-testid="chat-handover"]')).not.toBeNull();
    http
      .expectOne(messagesUrl)
      .flush({ items: [question, staff], handling: 'Human', nextCursor: null });
    await settle();
    expect(composer()!.value).toBe('Keep this');
    expect(host().querySelectorAll('[data-sender="AiAgent"]')).toHaveLength(0);
  });

  it('clears paced messages, unsubmitted corrections and late replies on website logout', async () => {
    await open({
      pacing: {
        listeningMs: 1200,
        maxGroupMs: 3000,
        typingIndicator: true,
        splitReplies: true,
        bubbleGapMs: 600,
      },
    });
    await type('Private question');
    host().querySelector<HTMLButtonElement>('[data-testid="chat-send"]')!.click();
    await settle();
    http
      .expectOne(baseUrl + '/conversations')
      .flush({ conversationId, credential, agentName: 'Concierge' });
    await settle();
    const pending = http.expectOne(messagesUrl);
    await type('Correction');
    host().querySelector<HTMLButtonElement>('[data-testid="chat-send"]')!.click();
    fixture.debugElement.injector.get(EmbedBridge).onLogout!();
    await settle();
    pending.flush({
      customerMessage: message('q', 'Customer', 'Private question'),
      reply: message('a', 'AiAgent', 'Private answer'),
      handling: 'Ai',
    });
    await settle();
    expect(text()).not.toContain('Private');
    expect(text()).not.toContain('Correction');
    expect(host().querySelector('[data-testid="chat-typing"]')).toBeNull();
    expect(window.sessionStorage.length).toBe(0);
    http.expectNone(messagesUrl);
  });

  it('names the website the browser reported, on every request', async () => {
    await mount();

    const request = http.expectOne(configUrl);

    expect(request.request.headers.get('X-OmniAI-Embed-Origin')).toBe(parentOrigin);

    request.flush(config());
    await settle();

    expect(launcher()).not.toBeNull();
  });

  it('tells the page which corner it wants, and nothing else', async () => {
    await mount();

    http.expectOne(configUrl).flush(config({ launcherPosition: 'Left' }));
    await settle();

    expect(parent.postMessage).toHaveBeenCalledWith(
      { type: 'omniai:v1:ready', position: 'Left' },
      parentOrigin,
    );
  });

  // Phase 37.5a: Start and End follow the host page's direction, which only the
  // loader can read, so the frame passes them on unresolved.
  for (const position of ['Start', 'End'] as const) {
    it(`passes ${position} to the page for the loader to resolve`, async () => {
      await mount();

      http.expectOne(configUrl).flush(config({ launcherPosition: position }));
      await settle();

      expect(parent.postMessage).toHaveBeenCalledWith(
        { type: 'omniai:v1:ready', position },
        parentOrigin,
      );
    });
  }

  it('falls back to the right-hand corner for a corner it does not know', async () => {
    await mount();

    http.expectOne(configUrl).flush(config({ launcherPosition: 'Middle' }));
    await settle();

    expect(parent.postMessage).toHaveBeenCalledWith(
      { type: 'omniai:v1:ready', position: 'Right' },
      parentOrigin,
    );
  });

  it('says nothing to the page at all when it may not run there', async () => {
    await mount();

    // The server answers 404 for an unknown key, a website nobody approved, and
    // a website whose approval was withdrawn. All three look the same here.
    http.expectOne(configUrl).flush(null, { status: 404, statusText: 'Not Found' });
    await settle();

    expect(launcher()).toBeNull();
    expect(parent.postMessage).not.toHaveBeenCalled();
  });

  it('shows no launcher for a chat that is switched off', async () => {
    await mount();

    http.expectOne(configUrl).flush(config({ isAvailable: false }));
    await settle();

    expect(launcher()).toBeNull();
  });

  it('sends from an ordinary button, because the sandbox withholds allow-forms', async () => {
    // A real form submission is blocked by the browser in this frame, so a
    // type="submit" button would silently do nothing. Found while checking the
    // sandbox against what the composer actually needs.
    await open();

    const send = button('Send')!;

    expect(send.getAttribute('type')).toBe('button');
    // No form at all: nothing in the panel could ever be submitted.
    expect(host().querySelector('form')).toBeNull();
  });

  it('creates no conversation on load, and none on opening the panel', async () => {
    await open();

    // Only the configuration read has happened. verify() in afterEach is what
    // proves nothing was created: a start would be an unexpected POST.
    expect(composer()).not.toBeNull();
    expect(parent.postMessage).toHaveBeenCalledWith({ type: 'omniai:v1:open' }, parentOrigin);
  });

  it('starts the conversation on the first real send, and then reuses it', async () => {
    await open();
    await type('Where is my order?');

    button('Send')!.click();
    await settle();

    const start = http.expectOne(`${baseUrl}/conversations`);

    expect(start.request.headers.get('X-OmniAI-Embed-Origin')).toBe(parentOrigin);

    start.flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    const send = http.expectOne(messagesUrl);

    expect(send.request.headers.get('X-OmniAI-Embed-Session')).toBe(credential);
    expect(send.request.body.text).toBe('Where is my order?');
    expect(send.request.body.clientMessageId).toBeTruthy();

    send.flush({
      customerMessage: message('m1', 'Customer', 'Where is my order?'),
      reply: message('m2', 'AiAgent', 'It ships tomorrow.'),
    });
    await settle();

    expect(text()).toContain('It ships tomorrow.');

    expect(composer()?.value).toBe('');

    // A second message reuses the conversation rather than starting another.
    await type('Thank you.');
    button('Send')!.click();
    await settle();

    http.expectOne(messagesUrl).flush({
      customerMessage: message('m3', 'Customer', 'Thank you.'),
      reply: message('m4', 'AiAgent', 'You are welcome.'),
    });
    await settle();

    expect(text()).toContain('You are welcome.');
  });

  it('keeps the credential out of the page and out of the address', async () => {
    await open();
    await type('Hello');

    button('Send')!.click();
    await settle();

    http
      .expectOne(`${baseUrl}/conversations`)
      .flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    http.expectOne(messagesUrl).flush({
      customerMessage: message('m1', 'Customer', 'Hello'),
      reply: message('m2', 'AiAgent', 'Hi.'),
    });
    await settle();

    expect(JSON.stringify(parent.postMessage.mock.calls)).not.toContain(credential);
    expect(window.location.href).not.toContain(credential);
    expect(window.localStorage.length).toBe(0);

    // It is in this iframe's own sessionStorage, and only there.
    expect(JSON.stringify(window.sessionStorage)).toContain(credential);
  });

  it('renders what a customer typed as text, never as markup', async () => {
    await open();
    await type('<img src=x onerror="alert(1)">');

    button('Send')!.click();
    await settle();

    http
      .expectOne(`${baseUrl}/conversations`)
      .flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    http.expectOne(messagesUrl).flush({
      customerMessage: message('m1', 'Customer', '<img src=x onerror="alert(1)">'),
      reply: message('m2', 'AiAgent', '<b>bold</b>'),
    });
    await settle();

    expect(host().querySelector('[data-testid="chat-transcript"] img')).toBeNull();
    expect(host().querySelector('[data-testid="chat-transcript"] b')).toBeNull();
    expect(text()).toContain('<img src=x onerror="alert(1)">');
    expect(text()).toContain('<b>bold</b>');
  });

  it('shows the greeting as the workspace text it is, not as something the AI said', async () => {
    await open({ greeting: 'Hi — ask us anything.' });

    const greeting = host().querySelector('[data-testid="chat-greeting"]');

    expect(greeting?.textContent).toContain('Hi — ask us anything.');
    expect(host().querySelector('[data-testid="chat-message"]')).toBeNull();
  });

  it("heads the panel with the workspace's name, so a visitor knows whose chat it is", async () => {
    await open({ workspaceName: 'Northwind Traders' });

    expect(host().querySelector('[data-testid="chat-title"]')?.textContent).toContain(
      'Northwind Traders',
    );
  });

  it('respects explicit instant pacing on resume without storing a browser assignment', async () => {
    const key = 'omniai.embed.session.' + publicKey;
    const session = JSON.stringify({ conversationId, credential });
    window.sessionStorage.setItem(key, session);
    await mount();
    http.expectOne(configUrl).flush(
      config({
        pacing: {
          listeningMs: 1200,
          maxGroupMs: 3000,
          typingIndicator: true,
          splitReplies: true,
          bubbleGapMs: 500,
        },
      }),
    );
    await settle();
    http.expectOne(messagesUrl).flush({
      items: [
        message('m1', 'AiAgent', 'This is the first paragraph.\n\nThis is the rest of the answer.'),
      ],
      nextCursor: null,
      handling: 'Ai',
      pacing: null,
    });
    await settle();
    launcher()!.click();
    await settle();
    expect(host().querySelectorAll('.bubble-ai')).toHaveLength(1);
    await type('Hello');
    const send = host().querySelector<HTMLButtonElement>('[data-testid="chat-send"]')!;
    send.click();
    await settle();
    expect(send.disabled).toBe(true);
    expect(host().querySelector('[data-testid="chat-listening"]')).toBeNull();
    expect(window.sessionStorage.getItem(key)).toBe(session);
    http.expectOne(messagesUrl).flush({
      customerMessage: message('c1', 'Customer', 'Hello'),
      reply: message('m2', 'AiAgent', 'Hello.'),
      handling: 'Ai',
    });
    await settle();
  });

  it('resumes the conversation it remembers, credential and all', async () => {
    window.sessionStorage.setItem(
      `omniai.embed.session.${publicKey}`,
      JSON.stringify({ conversationId, credential }),
    );

    await mount();

    http.expectOne(configUrl).flush(config());
    await settle();

    const resumed = http.expectOne(messagesUrl);

    expect(resumed.request.headers.get('X-OmniAI-Embed-Session')).toBe(credential);

    resumed.flush({ items: [message('m1', 'AiAgent', 'Earlier answer.')], nextCursor: null });
    await settle();

    launcher()!.click();
    await settle();

    expect(text()).toContain('Earlier answer.');
  });

  it('forgets a conversation the server no longer admits, and starts clean', async () => {
    window.sessionStorage.setItem(
      `omniai.embed.session.${publicKey}`,
      JSON.stringify({ conversationId, credential }),
    );

    await mount();

    http.expectOne(configUrl).flush(config());
    await settle();

    // An expired session, or a website whose approval was withdrawn since. Both
    // leave the visitor with a fresh empty widget rather than an error.
    http.expectOne(messagesUrl).flush(null, { status: 404, statusText: 'Not Found' });
    await settle();

    expect(window.sessionStorage.getItem(`omniai.embed.session.${publicKey}`)).toBeNull();

    launcher()!.click();
    await settle();

    expect(composer()).not.toBeNull();
  });

  it('keeps the visitor words when a send fails, and retries nothing', async () => {
    await open();
    await type('Hello');

    button('Send')!.click();
    await settle();

    http
      .expectOne(`${baseUrl}/conversations`)
      .flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    http
      .expectOne(messagesUrl)
      .flush(
        { title: 'Too many requests', detail: 'Slow down.' },
        { status: 429, statusText: 'Too Many Requests', headers: { 'Retry-After': '30' } },
      );
    await settle();

    // The failed turn re-reads what the server stored, then stops. Nothing is
    // sent again: being told to wait is not licence to poll.
    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(composer()!.value).toBe('Hello');
    expect(text()).toContain('too quickly');
    expect(text()).toContain('30 seconds');
  });

  it('tells a visitor nothing about the deployment when generation fails', async () => {
    await open();
    await type('Hello');

    button('Send')!.click();
    await settle();

    http
      .expectOne(`${baseUrl}/conversations`)
      .flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    http
      .expectOne(messagesUrl)
      .flush(
        { type: 'https://omniai.dev/problems/ai-provider-unavailable', title: 'Unavailable' },
        { status: 503, statusText: 'Service Unavailable' },
      );
    await settle();

    http.expectOne(messagesUrl).flush({ items: [], nextCursor: null });
    await settle();

    expect(text()).toContain('no answer came back');
    expect(text()).not.toContain('provider');
    expect(text()).not.toContain('configured');
    // Phase 34: a 503 may mean nothing was stored, so it never claims receipt.
    expect(text()).not.toContain('was received');
  });

  it('stamps the theme the workspace chose, and leaves System to the visitor', async () => {
    await open({ theme: 'Dark' });

    expect(document.documentElement.dataset['theme']).toBe('dark');

    TestBed.resetTestingModule();

    await open({ theme: 'System' });

    expect(document.documentElement.hasAttribute('data-theme')).toBe(false);
  });

  it('makes the document transparent only once it knows it is embedded', async () => {
    // A dark canvas painted by the browser behind a launcher-sized frame is a
    // black rectangle over the customer's own design, so the colour scheme is
    // neutralised as well as the background.
    await open();

    expect(document.documentElement.style.backgroundColor).toBe('transparent');
    expect(document.documentElement.style.colorScheme).toBe('normal');
    expect(document.body.style.backgroundColor).toBe('transparent');
  });

  // ---- Phase 36.9: keyboard, names and the accent ---------------------------

  it('names the launcher by who answers, and moves focus in and back out', async () => {
    await mount();

    http.expectOne(configUrl).flush(config());
    await settle();

    expect(launcher()!.getAttribute('aria-label')).toBe('Chat with Concierge');

    launcher()!.click();
    await settle();

    // Opening puts the cursor in the message box.
    expect(document.activeElement).toBe(composer());

    // Escape closes, tells the page, and returns focus to the launcher.
    host().dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();

    expect(composer()).toBeNull();
    expect(parent.postMessage).toHaveBeenCalledWith({ type: 'omniai:v1:close' }, parentOrigin);
    expect(document.activeElement).toBe(launcher());
  });

  it('checks the accent before painting with it', async () => {
    await mount();

    // A value that could not have come from the server never reaches a style.
    http.expectOne(configUrl).flush(config({ accentColor: 'red;background:url(x)' }));
    await settle();

    const style = host().style;

    expect(style.getPropertyValue('--chat-accent')).toBe('#2563eb');
    expect(style.getPropertyValue('--chat-on-accent')).toBe('#ffffff');
    expect(style.cssText).not.toContain('url(');
    // The safe fallback blue clears 3:1 against both new panel colours.
    expect(style.getPropertyValue('--chat-brand-light')).toBe('#2563eb');
    expect(style.getPropertyValue('--chat-brand-dark')).toBe('#2563eb');
  });

  it("asks for the greeting in the frame's language", async () => {
    await mount([{ provide: APP_LANGUAGE, useValue: 'ar' }]);

    http.expectOne(`${baseUrl}?lang=ar`).flush(config({ greeting: 'أهلًا بك.' }));
    await settle();

    launcher()!.click();
    await settle();

    expect(host().querySelector('[data-testid="chat-greeting"]')?.textContent).toContain(
      'أهلًا بك.',
    );
  });

  it('wears a pale accent inside the panel only in the dark look', async () => {
    await mount();

    http.expectOne(configUrl).flush(config({ accentColor: '#ffe066' }));
    await settle();

    const style = host().style;

    expect(style.getPropertyValue('--chat-accent')).toBe('#ffe066');
    expect(style.getPropertyValue('--chat-brand-light')).toBe('');
    expect(style.getPropertyValue('--chat-brand-dark')).toBe('#ffe066');
    expect(style.getPropertyValue('--chat-on-brand-dark')).toBe('#111827');
  });

  it('starts listening before the first turn is attempted', async () => {
    await open();
    await type('Hello');

    button('Send')!.click();
    await settle();

    const realtime = TestBed.inject(PublicChatRealtime) as unknown as FakePublicChatRealtime;

    http
      .expectOne(`${baseUrl}/conversations`)
      .flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    expect(realtime.listens.length).toBe(1);

    http.expectOne(messagesUrl).flush({
      customerMessage: message('c1', 'Customer', 'Hello'),
      reply: message('a1', 'AiAgent', 'Hi'),
      handling: 'Ai',
    });
    await settle();
  });

  it('retires a failure notice once a person has answered over realtime', async () => {
    await open();
    await type('Hello');

    button('Send')!.click();
    await settle();

    http
      .expectOne(`${baseUrl}/conversations`)
      .flush({ conversationId, agentName: 'Concierge', credential });
    await settle();

    // The visitor's submission was stored, but no reply arrived yet.
    const pending = http.expectOne(messagesUrl);
    pending.flush({}, { status: 503, statusText: 'Service Unavailable' });
    await settle();
    const read = http.expectOne(messagesUrl);
    expect(read.request.headers.get('X-Client-Message-Id')).toBe(
      pending.request.body.clientMessageId,
    );
    read.flush({
      submittedMessageId: 'c1',
      items: [message('c1', 'Customer', 'Hello')],
      nextCursor: null,
      handling: 'Ai',
    });
    await settle();

    expect(host().querySelector('[data-testid="chat-error"]')).not.toBeNull();

    // A colleague takes over and replies: realtime says something changed.
    const realtime = TestBed.inject(PublicChatRealtime) as unknown as FakePublicChatRealtime;

    realtime.listens.at(-1)!.onChanged();
    await settle();
    http.expectOne(messagesUrl).flush({
      submittedMessageId: 'c1',
      items: [message('c1', 'Customer', 'Hello'), message('h1', 'HumanAgent', 'I can help.')],
      nextCursor: null,
      handling: 'Human',
    });
    await settle();

    expect(host().querySelector('[data-testid="chat-error"]')).toBeNull();
    expect(text()).toContain('A support team member will reply here.');
    expect(text()).toContain('A person from the support team joined');
  });

  // ---- One message, once (Phase 38.8) ------------------------------------
  //
  // The widget hears "stored" while the AI answers (38.7a) and re-reads. The
  // send's answer and the re-reads can arrive in either order; every state in
  // between shows each message exactly once, in the transcript's order.

  describe('one message, once', () => {
    const asked = message('c1', 'Customer', 'Where is my order?');
    const answered = message('a1', 'AiAgent', 'It ships tomorrow.');

    const rows = (): string[] =>
      [...host().querySelectorAll('[data-testid="chat-message"]')].map(
        (row) =>
          `${row.getAttribute('data-sender')}:${row.querySelector('.chat-text')?.textContent}`,
      );

    async function sendFirst(): Promise<void> {
      await open();
      await type('Where is my order?');
      button('Send')!.click();
      await settle();
      http
        .expectOne(`${baseUrl}/conversations`)
        .flush({ conversationId, agentName: 'Concierge', credential });
      await settle();
    }

    const announce = (): void => {
      const realtime = TestBed.inject(PublicChatRealtime) as unknown as FakePublicChatRealtime;

      realtime.listens.at(-1)!.onChanged();
    };

    const reRead = (items: unknown[]) =>
      http
        .expectOne({ method: 'GET', url: messagesUrl })
        .flush({ items, nextCursor: null, handling: 'Ai' });

    const answer = () =>
      http
        .expectOne({ method: 'POST', url: messagesUrl })
        .flush({ customerMessage: asked, reply: answered, handling: 'Ai' });

    const both = ['Customer:Where is my order?', 'AiAgent:It ships tomorrow.'];

    it.each(['Ai', 'Human'])(
      'keeps the next unsent draft on delayed %s confirmation',
      async (handling) => {
        await sendFirst();
        const first = http.expectOne(messagesUrl);
        expect(composer()?.readOnly).toBe(false);
        const next = 'هل لديكم استلام يوم الخميس؟';
        await type(next);
        first.flush({
          customerMessage: asked,
          reply: handling === 'Ai' ? answered : null,
          handling,
        });
        await settle();
        expect(text()).toContain(asked.text);
        expect(composer()?.value).toBe(next);
      },
    );

    it.each(['question-only', 'staff-reply'])(
      'reconciles an in-flight transcript with the send confirmation (%s)',
      async (mode) => {
        await sendFirst();
        announce();
        await settle();
        const read = http.expectOne({ method: 'GET', url: messagesUrl });
        answer();
        await settle();
        expect(rows()).toEqual(both);
        const handover = mode === 'staff-reply';
        read.flush({
          items: handover ? [asked, answered, message('h1', 'HumanAgent', 'I can help.')] : [asked],
          handling: handover ? 'Human' : 'Ai',
          nextCursor: null,
        });
        await settle();
        expect(rows()).toEqual(handover ? [...both, 'HumanAgent:I can help.'] : both);
        expect(!!host().querySelector('[data-testid="chat-handover"]')).toBe(handover);
      },
    );

    it('keeps the previous complete transcript when the server repeats a cursor', async () => {
      await sendFirst();
      answer();
      await settle();
      announce();
      await settle();
      http.expectOne(messagesUrl).flush({ items: [asked], nextCursor: 51, handling: 'Ai' });
      await settle();
      http
        .expectOne(messagesUrl + '?after=51')
        .flush({ items: [], nextCursor: 51, handling: 'Human' });
      await settle();
      expect(rows()).toEqual(both);
      expect(host().querySelector('[data-testid="chat-handover"]')).toBeNull();
      http.expectNone(messagesUrl + '?after=51');
    });

    it('leaves a fresh chat usable even if an old send returns during the new request', async () => {
      await sendFirst();
      const previous = http.expectOne(messagesUrl);
      host().querySelector<HTMLButtonElement>('[data-testid="chat-new"]')!.click();
      await settle();
      await type('New request');
      button('Send')!.click();
      await settle();
      const next = http.expectOne(baseUrl + '/conversations');
      previous.flush({ customerMessage: asked, reply: answered, handling: 'Ai' });
      await settle();
      expect(rows()).toEqual([]);
      expect(composer()?.value).toBe('New request');
      expect(host().querySelector<HTMLButtonElement>('[data-testid="chat-send"]')?.disabled).toBe(
        true,
      );
      next.flush(null, { status: 503, statusText: 'Unavailable' });
      await settle();
      expect(button('Send')!.disabled).toBe(false);
    });

    it('keeps a staff reply and handover if an older transcript arrives last', async () => {
      await sendFirst();
      answer();
      await settle();
      announce();
      await settle();
      const earlier = http.expectOne(messagesUrl);
      announce();
      await settle();
      const newer = http.expectOne(messagesUrl);
      newer.flush({
        items: [asked, answered, message('h1', 'HumanAgent', 'A staff member can arrange pickup.')],
        handling: 'Human',
        nextCursor: null,
      });
      await settle();
      expect(text()).toContain('A staff member can arrange pickup.');
      earlier.flush({ items: [asked, answered], handling: 'Ai', nextCursor: null });
      await settle();
      expect(text()).toContain('A staff member can arrange pickup.');
      expect(host().querySelector('[data-testid="chat-handover"]')).not.toBeNull();
    });

    it.each(['unchanged', 'retyped', 'unrelated', 'human'])(
      'reconciles an uncertain send only with its exact receipt (%s)',
      async (mode) => {
        await sendFirst();
        const pending = http.expectOne(messagesUrl);
        const key = pending.request.body.clientMessageId;
        pending.error(new ProgressEvent('error'));
        await settle();
        const receipt = http.expectOne(messagesUrl);
        expect(receipt.request.headers.get('X-Client-Message-Id')).toBe(key);
        if (mode === 'retyped') {
          await type('Different question');
          await type(asked.text);
        }
        receipt.flush({
          submittedMessageId: mode === 'unrelated' ? null : asked.id,
          items: mode === 'human' ? [asked] : [asked, answered],
          handling: mode === 'human' ? 'Human' : 'Ai',
          nextCursor: null,
        });
        await settle();
        expect(composer()?.value).toBe(
          mode === 'retyped' || mode === 'unrelated' ? asked.text : '',
        );
        expect(!!host().querySelector('[data-testid="chat-error"]')).toBe(mode === 'unrelated');
      },
    );

    it('cancels the next page and clears history when the host signs out mid-read', async () => {
      await sendFirst();
      answer();
      await settle();
      announce();
      await settle();
      http.expectOne(messagesUrl).flush({ items: [asked], nextCursor: 50, handling: 'Ai' });
      await settle();
      const read = http.expectOne(messagesUrl + '?after=50');
      fixture.debugElement.injector.get(EmbedBridge).onLogout!();
      await settle();
      read.flush({ items: [answered], nextCursor: 100, handling: 'Human' });
      await settle();
      expect(rows()).toEqual([]);
      expect(window.sessionStorage.length).toBe(0);
    });

    it.each(['retry', 'edited'])(
      'keeps the submission key only for an uncertain unchanged draft (%s)',
      async (mode) => {
        await sendFirst();
        const pending = http.expectOne(messagesUrl);
        const submission = pending.request.body.clientMessageId;
        pending.error(new ProgressEvent('error'));
        await settle();
        const read = http.expectOne(messagesUrl);
        expect(read.request.headers.get('X-Client-Message-Id')).toBe(submission);
        read.error(new ProgressEvent('error'));
        await settle();
        if (mode === 'edited') await type('What about pickup?');
        button('Send')!.click();
        await settle();
        const retry = http.expectOne(messagesUrl);
        if (mode === 'retry') expect(retry.request.body.clientMessageId).toBe(submission);
        else expect(retry.request.body.clientMessageId).not.toBe(submission);
        retry.flush({
          customerMessage: message('c1', 'Customer', retry.request.body.text),
          reply: answered,
          handling: 'Ai',
        });
        await settle();
        expect(composer()?.value).toBe('');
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
      window.sessionStorage.setItem(
        'omniai.embed.session.' + publicKey,
        JSON.stringify({ conversationId, credential }),
      );
      await mount();
      http.expectOne(configUrl).flush(config());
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
      expect(tail.request.headers.get('X-OmniAI-Embed-Session')).toBe(credential);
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
      launcher()!.click();
      await settle();
      expect(text()).toContain('Earlier line 49');
      expect(text()).toContain('Please use our pickup service.');
    });

    const action = (name: string): HTMLButtonElement =>
      host().querySelector<HTMLButtonElement>('[data-testid="chat-' + name + '"]')!;
    const feedbackUrl = messagesUrl.replace('/messages', '/feedback');

    it('prefills a quick question without creating a conversation or overwriting input', async () => {
      await open();
      action('hours').click();
      await settle();
      expect(composer()?.value).toBe('What are your opening hours?');
      expect(document.activeElement).toBe(composer());
      expect(action('services')).toBeNull();
      http.expectNone(baseUrl + '/conversations');
    });

    it('keeps unsent text offline and does not send files on paste or drop', async () => {
      await open();
      await type('What can I send?');
      const sensitive = new File(['mock'], 'sample.txt');
      for (const kind of ['paste', 'drop']) {
        const event = new Event(kind, { bubbles: true, cancelable: true });
        Object.defineProperty(event, kind === 'paste' ? 'clipboardData' : 'dataTransfer', {
          value: { files: [sensitive] },
        });
        composer()!.dispatchEvent(event);
        await settle();
        expect(event.defaultPrevented).toBe(true);
        expect(text()).toContain('Files can’t be sent here.');
      }
      window.dispatchEvent(new Event('offline'));
      await settle();
      expect(text()).toContain('You’re offline');
      expect(action('send').disabled).toBe(true);
      action('send').click();
      await settle();
      window.dispatchEvent(new Event('online'));
      await settle();
      expect(action('send').disabled).toBe(false);
      expect(composer()?.value).toBe('What can I send?');
      http.expectNone(baseUrl + '/conversations');
    });

    it('requests a person once per click, retries with the same key and preserves the draft', async () => {
      await open();
      await type('متى مواعيد الاستلام؟');
      const requestStaff = action('request-staff');
      requestStaff.click();
      requestStaff.click();
      await settle();
      expect(text()).toContain('Requesting a team member');
      expect(host().querySelector('[data-testid="chat-typing"]')).toBeNull();
      http
        .expectOne(baseUrl + '/conversations')
        .flush({ conversationId, agentName: 'Concierge', credential });
      await settle();
      const request = http.expectOne(messagesUrl);
      expect(request.request.body.text).toBe('I need a human');
      request.error(new ProgressEvent('error'));
      await settle();
      http.expectOne(messagesUrl).flush({ items: [], handling: 'Ai', nextCursor: null });
      await settle();
      action('request-staff').click();
      await settle();
      const retry = http.expectOne(messagesUrl);
      expect(retry.request.body).toEqual(request.request.body);
      retry.flush({
        customerMessage: message('c1', 'Customer', 'I need a human'),
        reply: null,
        handling: 'Human',
      });
      await settle();
      expect(action('request-staff')).toBeNull();
      expect(rows()).toEqual(['Customer:I need a human']);
      expect(composer()?.value).toBe('متى مواعيد الاستلام؟');
      expect(host().querySelector('[data-testid="chat-handover"]')?.getAttribute('role')).toBe(
        'status',
      );
    });

    it('rates only the latest reply on a deliberate click and never adds feedback to the chat', async () => {
      await sendFirst();
      answer();
      await settle();
      expect(action('helpful')).toBeTruthy();
      http.expectNone(feedbackUrl);
      announce();
      await settle();
      const staff = message('staff', 'HumanAgent', 'I can help.');
      http
        .expectOne(messagesUrl)
        .flush({ items: [asked, answered, staff], handling: 'Human', nextCursor: null });
      await settle();
      const rate = action('unhelpful');
      rate.click();
      rate.click();
      await settle();
      const review = http.expectOne({ method: 'POST', url: feedbackUrl });
      expect(review.request.headers.get('X-OmniAI-Embed-Session')).toBe(credential);
      expect(review.request.headers.get('X-OmniAI-Embed-Origin')).toBe(parentOrigin);
      expect(review.request.body).toEqual({ messageId: 'staff', helpful: false });
      review.flush(null, { status: 503, statusText: 'Unavailable' });
      await settle();
      expect(text()).toContain('Couldn’t save your feedback.');
      action('unhelpful').click();
      await settle();
      http.expectOne(feedbackUrl).flush(null, { status: 204, statusText: 'No Content' });
      await settle();
      expect(text()).toContain('Thanks for your feedback.');
      expect(action('helpful')).toBeNull();
      expect(rows()).toEqual([...both, 'HumanAgent:I can help.']);
    });

    it('ignores a late feedback response after logout and does not restore a saved draft', async () => {
      await sendFirst();
      answer();
      await settle();
      await type('Draft in this tab only');
      action('helpful').click();
      await settle();
      const rating = http.expectOne(feedbackUrl);
      fixture.debugElement.injector.get(EmbedBridge).onLogout!();
      await settle();
      rating.flush(null, { status: 204, statusText: 'No Content' });
      await settle();
      expect(composer()?.value).toBe('');
      expect(rows()).toEqual([]);
      expect(text()).not.toContain('Thanks for your feedback.');
    });

    it('keeps the draft only while the widget remains on the current page', async () => {
      await open();
      await type('Unsaved words');
      host().dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await settle();
      expect(JSON.stringify(window.sessionStorage)).not.toContain('Unsaved words');
      expect(JSON.stringify(window.localStorage)).not.toContain('Unsaved words');
      launcher()!.click();
      await settle();
      expect(composer()?.value).toBe('Unsaved words');
    });

    it('shows the answer once when it comes before the re-read', async () => {
      await sendFirst();

      answer();
      await settle();

      expect(rows()).toEqual(both);

      announce();
      await settle();
      reRead([asked, answered]);
      await settle();

      expect(rows()).toEqual(both);
    });

    it('shows the stored message once when the re-read comes before the answer', async () => {
      await sendFirst();

      announce();
      await settle();
      reRead([asked]);
      await settle();

      expect(rows()).toEqual(['Customer:Where is my order?']);

      answer();
      await settle();

      expect(rows()).toEqual(both);
      expect(composer()!.value).toBe('');
    });

    it('adds nothing when the answer replays what the settled re-read showed', async () => {
      await sendFirst();

      announce();
      await settle();
      reRead([asked, answered]);
      await settle();

      answer();
      await settle();

      expect(rows()).toEqual(both);
    });
  });
});
