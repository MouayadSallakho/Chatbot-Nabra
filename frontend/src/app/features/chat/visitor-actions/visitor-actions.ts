import { ChangeDetectionStrategy, Component, input, output, OnInit } from '@angular/core';
import type { VisitorTranscript } from '../visitor-transcript';

/** Actions outside the transcript. Only a deliberate staff request sends a chat message. */
@Component({
  selector: 'app-visitor-actions',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './visitor-actions.html',
  styleUrl: './visitor-actions.scss',
  host: {
    '(window:online)': 'chat().offline.set(false)',
    '(window:offline)': 'chat().offline.set(true)',
  },
})
export class VisitorActions implements OnInit {
  readonly chat = input.required<VisitorTranscript>();
  readonly disabled = input.required<boolean>();
  readonly feedback = output<boolean>();
  readonly requestStaff = output<void>();
  readonly retryMessage = output<{ id: string; staff: boolean }>();
  readonly suggestion = output<string>();
  protected readonly hours = $localize`:@@visitor.action.hoursText:What are your opening hours?`;
  protected readonly services = $localize`:@@visitor.action.servicesText:What services do you offer?`;

  ngOnInit(): void {
    // The launcher may have been closed while the connection changed.
    this.chat().offline.set(!navigator.onLine);
  }
}
