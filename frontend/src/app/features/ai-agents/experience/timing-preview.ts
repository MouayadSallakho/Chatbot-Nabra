import {
  ChangeDetectionStrategy,
  Component,
  computed,
  input,
  OnChanges,
  OnDestroy,
  signal,
} from '@angular/core';
import type { ChatMessage } from '@app/features/chat/hosted-chat-api';
import { VisitorPace } from '@app/features/chat/visitor-pace';
import { ExperienceSettings, modeNames } from './experience-settings';
import { sampleDelay, sampleQuestion, sampleReply } from './sample-reply';

@Component({
  selector: 'app-timing-preview',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './timing-preview.html',
  styleUrl: './timing-preview.scss',
})
export class TimingPreview implements OnChanges, OnDestroy {
  readonly settings = input.required<ExperienceSettings>();
  protected readonly modeNames = modeNames;
  protected readonly arm = signal('natural');
  protected readonly draft = signal(
    [
      $localize`:@@experience.first:Hi`,
      $localize`:@@experience.second:Can I change my appointment`,
      $localize`:@@experience.third:to next week?`,
    ].join('\n'),
  );
  protected readonly lines = computed(() =>
    this.draft()
      .split('\n')
      .map((l) => l.trim())
      .filter(Boolean),
  );
  protected readonly pace = new VisitorPace();
  private readonly rows = signal<ChatMessage[]>([]);
  protected readonly transcript = computed(() => this.rows().map((row) => this.pace.format(row)));
  private timers: ReturnType<typeof setTimeout>[] = [];
  private replyTimer?: ReturnType<typeof setTimeout>;
  private burst: string[] = [];
  private startedAt = 0;

  ngOnChanges(): void {
    this.reset();
  }
  ngOnDestroy(): void {
    this.reset();
  }

  protected reset(): void {
    this.timers.forEach(clearTimeout);
    this.timers = [];
    clearTimeout(this.replyTimer);
    this.pace.reset();
    this.rows.set([]);
    this.burst = [];
  }

  protected play(): void {
    this.reset();
    const lines = this.lines();
    if (!lines.length || lines.length > 6) return;
    const draft = this.settings();
    const mode = draft.mode === 'compare' ? this.arm() : draft.mode;
    const settings = mode === 'instant' ? { ...draft, mode: 'instant' as const } : draft;
    this.pace.config.set(mode === 'instant' ? null : settings);
    const style = mode === 'paced' ? { ...settings, mode: 'instant' as const } : settings;
    lines.forEach((text, index) => {
      const admit = () => this.receive(text, settings, style);
      if (index === 0) admit();
      else this.timers.push(setTimeout(admit, index * 300));
    });
  }

  private receive(text: string, settings: ExperienceSettings, style: ExperienceSettings): void {
    clearTimeout(this.replyTimer);
    if (!this.burst.length) this.startedAt = Date.now();
    const id = this.append('Customer', text);
    this.pace.start(id, false);
    this.burst.push(text);
    const question = settings.mode === 'instant' ? text : sampleQuestion(this.burst);
    const answer = sampleReply(style, question);
    const delay = sampleDelay(settings, question, answer, Date.now() - this.startedAt);
    if (delay === null) {
      this.pace.stop();
      return;
    }
    const deliver = () => {
      this.burst = [];
      const before = this.rows();
      this.append('AiAgent', answer);
      this.pace.update(before, this.rows(), 'Ai', true);
    };
    if (delay === 0) deliver();
    else this.replyTimer = setTimeout(deliver, delay);
  }

  private append(sender: ChatMessage['sender'], text: string): string {
    const id = String(this.rows().length);
    this.rows.update((rows) => [...rows, { id, sender, text, sentAt: new Date().toISOString() }]);
    return id;
  }
}
