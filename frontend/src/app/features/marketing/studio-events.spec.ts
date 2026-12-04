import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { PermissionService } from '@app/core/authorization/permission-service';
import { StudioEvents } from './studio-events';
import { Journey, LocalEvent, StudioApi } from './studio-api';

describe('Staff event entry', () => {
  it('keeps the original source, scope, timestamp and id when an event confirmation is lost', async () => {
    const events: LocalEvent[] = [];
    const api = {
      contacts: async () => [{ customerId: 'c', displayName: 'Amal' }],
      events: async () => [],
      event: async (_t: string, event: LocalEvent) => {
        events.push(event);
        if (events.length === 1) throw new HttpErrorResponse({ status: 0 });
      },
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: StudioApi, useValue: api },
        { provide: PermissionService, useValue: { has: () => true } },
      ],
    });
    const f = TestBed.createComponent(StudioEvents);
    const j: Journey = {
      key: 'seasonal-launch',
      titleEn: 'Seasonal',
      titleAr: 'موسمي',
      channel: 'whatsapp',
      purpose: 'product-news',
      trigger: 'interest-declared',
      defaultDelayMinutes: 0,
      conversionKind: 'purchase-confirmed',
      eventKinds: ['interest-declared', 'consent-withdrawn'],
    };
    f.componentRef.setInput('tenant', 't');
    f.componentRef.setInput('journeys', [j]);
    f.componentRef.setInput('initialCustomer', 'c');
    f.detectChanges();
    await f.whenStable();
    f.detectChanges();
    const app = f.nativeElement as HTMLElement;
    function enter(id: string, value: string) {
      const el = app.querySelector<HTMLInputElement | HTMLSelectElement>(
        '[data-testid=' + id + ']',
      )!;
      el.value = value;
      el.dispatchEvent(new Event(el.tagName === 'SELECT' ? 'change' : 'input'));
      f.detectChanges();
    }
    enter('studio-event-subject', 'SHOE-38');
    enter('studio-event-type', 'consent-withdrawn');
    await f.whenStable();
    f.detectChanges();
    enter('studio-event-identity', 'demo-amal');
    const btn = app.querySelector<HTMLButtonElement>('[data-testid=studio-event-save]')!;
    const record = async () => {
      btn.click();
      await f.whenStable();
      f.detectChanges();
    };
    await vi.waitFor(() => {
      f.detectChanges();
      expect(
        btn.disabled,
        Array.from(app.querySelectorAll('input.ng-invalid, select.ng-invalid'))
          .map((el) => el.getAttribute('name'))
          .join(' '),
      ).toBe(false);
    });
    await record();
    await vi.waitFor(() => expect(events).toHaveLength(1));
    expect(
      (app.querySelector('[data-testid=studio-event-identity]') as HTMLInputElement).closest(
        'fieldset',
      )!.disabled,
    ).toBe(true);
    await record();
    await vi.waitFor(() => expect(events[1]).toEqual(events[0]));
    expect(events[0]).toMatchObject({
      customerId: 'c',
      subject: 'SHOE-38',
      kind: 'consent-withdrawn',
      data: { purpose: 'product-news', channel: 'whatsapp', identity: 'demo-amal' },
    });
    expect(app.textContent).toContain('Event recorded');
  });
});
