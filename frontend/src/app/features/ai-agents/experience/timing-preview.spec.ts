import { ComponentFixture, TestBed } from '@angular/core/testing';
import type { ExperienceSettings } from './experience-settings';
import { TimingPreview } from './timing-preview';

const natural: ExperienceSettings = {
  mode: 'natural',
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

describe('Local timing preview', () => {
  let fixture: ComponentFixture<TimingPreview>;
  const view = <T extends HTMLElement>(selector: string): T =>
    (fixture.nativeElement as HTMLElement).querySelector<T>(selector)!;
  const count = (selector: string) =>
    (fixture.nativeElement as HTMLElement).querySelectorAll(selector).length;
  function configure(change: Partial<ExperienceSettings> = {}) {
    fixture.componentRef.setInput('settings', { ...natural, ...change });
    fixture.detectChanges();
  }
  function elapse(ms: number) {
    vi.advanceTimersByTime(ms);
    fixture.detectChanges();
  }
  function input(lines: string) {
    const field = view<HTMLTextAreaElement>('#experience-lines');
    field.value = lines;
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }
  function play() {
    view<HTMLButtonElement>('[data-testid="experience-play"]').click();
    fixture.detectChanges();
  }

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    TestBed.configureTestingModule({ imports: [TimingPreview] });
    fixture = TestBed.createComponent(TimingPreview);
    configure();
  });
  afterEach(() => {
    fixture.destroy();
    vi.useRealTimers();
  });

  it('lets the last line restart the listening window and delivers a single answer', () => {
    play();
    expect(count('.visitor')).toBe(1);
    elapse(600);
    expect(count('.visitor')).toBe(3);
    elapse(1199);
    expect(view('[role="log"]').textContent).toContain('Waiting for more details');
    expect(count('.reply')).toBe(0);
    elapse(1);
    expect(view('[role="log"]').textContent).toContain('preparing a reply');
    elapse(1300);
    expect(count('.reply')).toBe(1);
    expect(view('.reply').textContent).toContain('AI assistant');
    expect(view('.reply').textContent).toContain('Which day');
  });
  it('honors the total grouping deadline and the indicator setting', () => {
    configure({ mode: 'custom', maxGroupMs: 1500, typingIndicator: false });
    play();
    elapse(1499);
    expect(view('[role="log"]').textContent).not.toContain('Waiting');
    expect(count('.reply')).toBe(0);
    elapse(1);
    expect(count('.reply')).toBe(1);
  });
  it('simulates Syrian replies and separates bubbles without increasing answer count', () => {
    configure({
      dialect: 'syrian',
      tone: 'friendly',
      emoji: 'light',
      splitReplies: true,
      length: 'detailed',
    });
    input('مرحبا\nممكن غيّر موعدي؟');
    play();
    elapse(300);
    elapse(2500);
    expect(count('.reply p')).toBe(1);
    elapse(600);
    expect(count('.reply p')).toBe(2);
    expect(count('.reply')).toBe(1);
    expect(view('.reply').textContent).toContain('أي يوم بناسبك؟');
    expect(view('.reply').textContent).toContain('🙂');
  });
  it('distinguishes all three live comparison options using example replies only', () => {
    configure({ mode: 'compare', tone: 'friendly' });
    const arm = (value: string) => {
      const field = view<HTMLSelectElement>('#experience-arm');
      field.value = value;
      field.dispatchEvent(new Event('change'));
      play();
      elapse(4000);
    };
    arm('instant');
    expect(count('.reply')).toBe(3);
    arm('paced');
    expect(count('.reply')).toBe(1);
    expect(view('.reply').textContent).not.toContain('Happy to help');
    arm('natural');
    expect(count('.reply')).toBe(1);
    expect(view('.reply').textContent).toContain('Happy to help');
  });
  it('cancels replay, edits, reset and pending timers without delivering a stale response', () => {
    play();
    elapse(400);
    play();
    elapse(600);
    expect(count('.visitor')).toBe(3);
    configure({ tone: 'friendly' });
    elapse(5000);
    expect(count('.visitor,.reply')).toBe(0);
    play();
    input('New draft');
    elapse(5000);
    expect(count('.visitor,.reply')).toBe(0);
    play();
    view('[data-testid="experience-reset"]').click();
    elapse(5000);
    expect(count('.visitor,.reply')).toBe(0);
  });
  it('suppresses an isolated dot, skips the artificial wait for urgent requests, and limits samples', () => {
    input('.');
    play();
    elapse(4000);
    expect(count('.reply')).toBe(0);
    input('بدي أغيّر موعدي\nلحظة');
    play();
    elapse(4000);
    expect(count('.reply')).toBe(0);
    input('urgent request');
    play();
    expect(count('.reply')).toBe(1);
    input('a\nb\nc\nd\ne\nf\ng');
    expect(view<HTMLButtonElement>('[data-testid="experience-play"]').disabled).toBe(true);
    expect(view('[role="alert"]').textContent).toContain('six messages');
  });
});
