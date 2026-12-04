import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { CustomerPreferences } from './customer-preferences';

describe('customer marketing preferences', () => {
  function mount() {
    const fragment = new BehaviorSubject<string | null>('original');
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { fragment } },
      ],
    });
    const fixture = TestBed.createComponent(CustomerPreferences);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const read = () => http.expectOne('/api/public/marketing/preferences/read');
    const writes = () => http.expectOne('/api/public/marketing/preferences/withdraw');
    async function render() {
      await fixture.whenStable();
      fixture.detectChanges();
    }
    return { fixture, http, fragment, read, writes, render };
  }

  it('uses the link in the fragment, confirms only an explicit selection and retries the same action', async () => {
    const { fixture, http, read, writes, render } = mount();
    const lookup = read();
    expect(lookup.request.body.token).toBe('original');
    lookup.flush({
      subject: 'SKU-42',
      channel: 'whatsapp',
      purpose: 'stock-alert',
      canStopChannel: true,
    });
    await render();
    const element = fixture.nativeElement as HTMLElement;
    const scopes = element.querySelectorAll<HTMLInputElement>('input');
    expect(scopes.length).toBe(3);
    scopes[2].dispatchEvent(new Event('change'));
    const submit = () =>
      element.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    submit();
    const first = writes();
    expect(first.request.body.scope).toBe('all');
    first.flush({}, { status: 503, statusText: 'Unavailable' });
    await render();
    submit();
    const replay = writes();
    expect(replay.request.body).toEqual(first.request.body);
    replay.flush(null);
    await render();
    expect(element.querySelector('[role=status]')?.textContent).toContain('saved');
    http.verify();
  });

  it('discards an old link response after navigation and exposes no controls for an invalid link', async () => {
    const { fixture, http, fragment, read, render } = mount();
    const original = read();
    fragment.next('different');
    const replacement = read();
    replacement.flush({}, { status: 404, statusText: 'Not Found' });
    original.flush({
      subject: 'previous recipient',
      channel: 'whatsapp',
      purpose: 'stock-alert',
      canStopChannel: true,
    });
    await render();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelector('form')).toBeNull();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('expired');
    http.verify();
  });
});
