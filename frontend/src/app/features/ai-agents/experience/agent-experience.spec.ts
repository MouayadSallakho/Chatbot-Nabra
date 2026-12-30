import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { PermissionService } from '@app/core/authorization/permission-service';
import { AiAgentApi } from '../ai-agent-api';
import { AgentExperience } from './agent-experience';
import { ExperienceMetric, ExperienceSettings, withMode } from './experience-settings';

const initial: ExperienceSettings = {
  mode: 'instant',
  listeningMs: 1200,
  maxGroupMs: 3000,
  maxAddedMs: 2500,
  typingIndicator: true,
  splitReplies: false,
  bubbleGapMs: 600,
  tone: 'professional',
  language: 'auto',
  dialect: 'standard',
  length: 'auto',
  emoji: 'none',
};

describe('Website conversation experience', () => {
  const path = '/api/tenants/tenant-a/ai-agents/agent-a/experience';
  const editor = signal(true);
  const analytics = signal(true);
  let fixture: ComponentFixture<AgentExperience>;
  let http: HttpTestingController;
  const view = <T extends HTMLElement>(selector: string): T =>
    (fixture.nativeElement as HTMLElement).querySelector<T>(selector)!;
  const save = () => view<HTMLButtonElement>('[data-testid="experience-save"]');
  function toggle() {
    view<HTMLButtonElement>('[data-testid="experience-toggle"]').click();
    fixture.detectChanges();
  }
  async function settle() {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }
  async function load(settings: ExperienceSettings = initial, metrics: ExperienceMetric[] = []) {
    toggle();
    http
      .expectOne({ method: 'GET', url: path })
      .flush({ settings, metrics }, { headers: { ETag: '"original"' } });
    await settle();
  }
  const mode = (value: string) => select('mode', value);
  async function select(field: string, value: string) {
    const el = view<HTMLSelectElement>('#experience-' + field);
    el.value = value;
    el.dispatchEvent(new Event('change'));
    await settle();
  }
  async function type(id: string, value: string) {
    const el = view<HTMLInputElement>('#experience-' + id);
    el.value = value;
    el.dispatchEvent(new Event('input'));
    await settle();
  }
  beforeEach(() => {
    editor.set(true);
    analytics.set(true);
    TestBed.configureTestingModule({
      imports: [AgentExperience],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        AiAgentApi,
        {
          provide: PermissionService,
          useValue: {
            has: (permission: string) =>
              permission === 'ai-agents.edit'
                ? editor()
                : permission === 'analytics.view' && analytics(),
          },
        },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(AgentExperience);
    fixture.componentRef.setInput('tenantId', 'tenant-a');
    fixture.componentRef.setInput('aiAgentId', 'agent-a');
    fixture.detectChanges();
  });
  afterEach(() => {
    http.verify();
    vi.restoreAllMocks();
  });
  it('neither fetches nor exposes the controls before the editor asks', () => {
    http.expectNone(path);
    editor.set(false);
    fixture.detectChanges();
    expect(view('[data-testid="experience-toggle"]')).toBeNull();
  });

  it('can explicitly begin measuring unchanged instant replies, without auto-enrolling or sending a consent field', async () => {
    toggle();
    http
      .expectOne(path)
      .flush(
        { settings: initial, metrics: [], configured: false },
        { headers: { ETag: '"original"' } },
      );
    await settle();
    const box = () => view<HTMLInputElement>('[data-testid="experience-measure-instant"]');
    expect(box().checked).toBe(false);
    expect(save().disabled).toBe(true);
    box().click();
    await settle();
    expect(save().disabled).toBe(false);
    expect(fixture.componentInstance.dirty()).toBe(true);
    view<HTMLButtonElement>('[data-testid="experience-discard"]').click();
    await settle();
    expect(box().checked).toBe(false);
    expect(fixture.componentInstance.dirty()).toBe(false);
    box().click();
    await settle();
    await mode('natural');
    await mode('instant');
    expect(save().disabled).toBe(true);
    box().click();
    await settle();
    save().click();
    const request = http.expectOne({ method: 'PUT', url: path });
    expect(request.request.body).toEqual(initial);
    expect(request.request.headers.get('If-Match')).toBe('"original"');
    request.flush(
      { settings: initial, metrics: [], configured: true },
      { headers: { ETag: '"next"' } },
    );
    await settle();
    expect(box()).toBeNull();
    expect(save().disabled).toBe(true);
    expect(fixture.componentInstance.dirty()).toBe(false);
  });
  it('saves the timing profile against the separate version and advances the tag', async () => {
    await load();
    expect(save().disabled).toBe(true);
    await mode('natural');
    expect(view('dd#experience-listeningMs').textContent).toContain('1.2');
    expect(fixture.componentInstance.dirty()).toBe(true);
    save().click();
    save().click();
    const request = http.expectOne({ method: 'PUT', url: path });
    expect(request.request.headers.get('If-Match')).toBe('"original"');
    expect(request.request.body).toEqual({ ...initial, mode: 'natural' });
    request.flush({ settings: request.request.body, metrics: [] }, { headers: { ETag: '"next"' } });
    await settle();
    expect(fixture.componentInstance.dirty()).toBe(false);
    await mode('detailed');
    save().click();
    const next = http.expectOne({ method: 'PUT', url: path });
    expect(next.request.headers.get('If-Match')).toBe('"next"');
    expect(next.request.body).toMatchObject({
      listeningMs: 1500,
      maxGroupMs: 4000,
      maxAddedMs: 3000,
    });
    next.flush({ settings: next.request.body, metrics: [] }, { headers: { ETag: '"another"' } });
    await settle();
  });
  it('rejects invalid custom seconds, then preserves exact milliseconds including zero', async () => {
    await load();
    await mode('custom');
    await type('maxGroupMs', '1');
    expect(save().disabled).toBe(true);
    expect(view('[role="alert"]').textContent).toContain('grouping time');
    await type('maxGroupMs', '2.1');
    for (const invalid of ['', '-1', '4.1', '0.0001']) {
      await type('maxAddedMs', invalid);
      expect(save().disabled).toBe(true);
    }
    await type('maxAddedMs', '0');
    await type('listeningMs', '1.005');
    expect(save().disabled).toBe(false);
    save().click();
    const request = http.expectOne(path);
    expect(request.request.body).toMatchObject({
      mode: 'custom',
      maxAddedMs: 0,
      maxGroupMs: 2100,
      listeningMs: 1005,
    });
    request.flush({ settings: request.request.body, metrics: [] }, { headers: { ETag: '"next"' } });
    await settle();
  });
  it('retains the unsaved draft on stale writes and failed refresh, then reloads with consent', async () => {
    await load();
    await mode('detailed');
    save().click();
    http.expectOne(path).flush(null, { status: 412, statusText: 'Precondition Failed' });
    await settle();
    expect(save().disabled).toBe(true);
    expect(view<HTMLSelectElement>('#experience-mode').value).toBe('detailed');
    const reload = () => view<HTMLButtonElement>('[data-testid="experience-reload"]').click();
    const confirm = vi.spyOn(globalThis, 'confirm').mockReturnValue(false);
    reload();
    http.expectNone(path);
    confirm.mockReturnValue(true);
    reload();
    http.expectOne(path).flush(null, { status: 503, statusText: 'Unavailable' });
    await settle();
    expect(save().disabled).toBe(true);
    reload();
    http
      .expectOne(path)
      .flush(
        { settings: withMode(initial, 'natural'), metrics: [] },
        { headers: { ETag: '"fresh"' } },
      );
    await settle();
    expect(fixture.componentInstance.dirty()).toBe(false);
    expect(view<HTMLSelectElement>('#experience-mode').value).toBe('natural');
  });
  it('cannot save when the read lacks an entity tag', async () => {
    toggle();
    http.expectOne(path).flush({ settings: initial, metrics: [] });
    await settle();
    expect(view('[data-testid="experience-reload"]')).toBeTruthy();
    expect(save()).toBeNull();
  });

  it('saves the chosen style and checks the bubble delay only when shown', async () => {
    await load(withMode(initial, 'natural'));
    await select('tone', 'friendly');
    await select('length', 'short');
    await select('language', 'en');
    expect(view('#experience-dialect')).toBeNull();
    await select('language', 'ar');
    await select('dialect', 'syrian');
    await select('emoji', 'light');
    view<HTMLInputElement>('#experience-typing').click();
    view<HTMLInputElement>('#experience-split').click();
    await settle();
    await type('bubbleGapMs', '1.501');
    expect(save().disabled).toBe(true);
    expect(view('app-timing-preview')).toBeNull();
    view<HTMLInputElement>('#experience-split').click();
    await settle();
    expect(save().disabled).toBe(false);
    view<HTMLInputElement>('#experience-split').click();
    await settle();
    await type('bubbleGapMs', '0');
    save().click();
    const request = http.expectOne({ method: 'PUT', url: path });
    expect(request.request.body).toEqual({
      ...initial,
      mode: 'natural',
      tone: 'friendly',
      length: 'short',
      language: 'ar',
      dialect: 'syrian',
      emoji: 'light',
      typingIndicator: false,
      splitReplies: true,
      bubbleGapMs: 0,
    });
    request.flush({ settings: request.request.body, metrics: [] }, { headers: { ETag: '"next"' } });
    await settle();
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  it('requires explicit consent before changing real visitor treatment and keeps it out of the API body', async () => {
    analytics.set(false);
    await load();
    const confirm = () => view<HTMLInputElement>('[data-testid="experience-confirm"]');
    await mode('compare');
    expect(save().disabled).toBe(true);
    expect(view('app-experience-results')).toBeNull();
    confirm().click();
    await settle();
    expect(save().disabled).toBe(false);
    await mode('custom');
    await mode('compare');
    expect(save().disabled).toBe(true);
    confirm().click();
    await settle();
    await select('tone', 'friendly');
    save().click();
    const request = http.expectOne(path);
    expect(request.request.body).toEqual({ ...initial, mode: 'compare', tone: 'friendly' });
    request.flush({ settings: request.request.body, metrics: [] }, { headers: { ETag: '"next"' } });
    await settle();
    expect(confirm()).toBeNull();
  });

  it('keeps experiment and ordinary data separate with no estimates for missing replies or ratings', async () => {
    const sample = {
      mode: 'natural',
      messages: 22,
      grouped: 4,
      replies: 16,
      interrupted: 1,
      handoffs: 1,
      conversations: 6,
      rated: 5,
      helpful: 4,
      meanReplyMs: 2145,
    };
    await load(initial, [
      sample,
      { ...sample, mode: 'compare-natural', meanReplyMs: 0, replies: 0, rated: 0, helpful: 0 },
    ]);
    const tables = (fixture.nativeElement as HTMLElement).querySelectorAll(
      'app-experience-results table',
    );
    expect(tables).toHaveLength(2);
    expect(tables[0].textContent).toContain('Website comparison');
    expect(tables[0].textContent?.match(/—/g)).toHaveLength(2);
    expect(tables[1].textContent).toContain('2.145');
    expect(tables[1].textContent).toContain('4 / 5');
    analytics.set(false);
    fixture.detectChanges();
    expect(view('app-experience-results')).toBeNull();
  });

  it('refreshes real measurements from the API only when draft edits are safe', async () => {
    await load();
    const refresh = () => view<HTMLButtonElement>('[data-testid="experience-refresh"]');
    expect(view('app-experience-results').textContent).toContain('No website activity');
    await mode('natural');
    expect(refresh().disabled).toBe(true);
    view<HTMLButtonElement>('[data-testid="experience-discard"]').click();
    await settle();
    refresh().click();
    http
      .expectOne({ method: 'GET', url: path })
      .flush({ settings: initial, metrics: [] }, { headers: { ETag: '"next"' } });
    await settle();
    expect(refresh().disabled).toBe(false);
  });
  it('keeps unsaved timing on collapse, and discards it only on request', async () => {
    await load();
    await mode('custom');
    await type('listeningMs', '0.4');
    toggle();
    toggle();
    expect(fixture.componentInstance.dirty()).toBe(true);
    view<HTMLButtonElement>('[data-testid="experience-discard"]').click();
    await settle();
    expect(fixture.componentInstance.dirty()).toBe(false);
    expect(view<HTMLSelectElement>('#experience-mode').value).toBe('instant');
  });
  it('discards late results for another workspace or agent', async () => {
    toggle();
    const first = http.expectOne(path);
    fixture.componentRef.setInput('tenantId', 'tenant-b');
    fixture.componentRef.setInput('aiAgentId', 'agent-b');
    fixture.detectChanges();
    first.flush({ settings: initial, metrics: [] }, { headers: { ETag: '"wrong"' } });
    await settle();
    expect(view('#experience-mode')).toBeNull();
    toggle();
    http
      .expectOne('/api/tenants/tenant-b/ai-agents/agent-b/experience')
      .flush(
        { settings: withMode(initial, 'natural'), metrics: [] },
        { headers: { ETag: '"other"' } },
      );
    await settle();
    expect(view<HTMLSelectElement>('#experience-mode').value).toBe('natural');
    editor.set(false);
    fixture.detectChanges();
    expect(view('#experience-mode')).toBeNull();
  });
});
