import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { HostedChatApi } from '../hosted-chat-api';
import { VisitorCampaignConsent } from './visitor-campaign-consent';

describe('Optional storefront campaign choices', () => {
  function mount() {
    TestBed.configureTestingModule({
      providers: [HostedChatApi, provideHttpClient(), provideHttpClientTesting()],
    });
    const http = TestBed.inject(HttpTestingController),
      fixture = TestBed.createComponent(VisitorCampaignConsent);
    fixture.componentRef.setInput('publicKey', 'shop');
    fixture.componentRef.setInput('variant', 'SIZE-38');
    fixture.detectChanges();
    const app = fixture.nativeElement as HTMLElement;
    const url = '/api/public/webchat/shop/stock-waitlist/campaign-consent';
    const get = (variant = 'SIZE-38') =>
      http.expectOne(
        (r) => r.method === 'GET' && r.url === url && r.params.get('variant') === variant,
      );
    const post = () => http.expectOne((r) => r.method === 'POST' && r.url === url);
    const input = (key: string) =>
      app.querySelector<HTMLInputElement>('[data-testid=visitor-campaign-' + key + ']');
    async function render() {
      await new Promise((r) => setTimeout(r, 0));
      fixture.detectChanges();
    }
    return { http, fixture, get, post, input, render };
  }
  it('offers no enrollment to an unproven session and ignores an earlier size lookup', async () => {
    const { fixture, get, input, render, http } = mount();
    const old = get();
    fixture.componentRef.setInput('variant', 'SIZE-42');
    fixture.detectChanges();
    get('SIZE-42').flush(null, { status: 404, statusText: 'Not found' });
    old.flush({ stockAlert: true, welcomeOffers: true });
    await render();
    expect(input('save')).toBeNull();
    expect(input('stock')).toBeNull();
    http.verify();
  });
  it('requires an independent selection, safely repeats a lost confirmation and keeps confirmed choices checked', async () => {
    const { get, post, input, render, http, fixture } = mount();
    get().flush({ stockAlert: false, welcomeOffers: false });
    await render();
    expect(input('save')?.disabled).toBe(true);
    input('stock')!.click();
    fixture.detectChanges();
    expect(input('welcome')!.checked).toBe(false);
    input('save')!.click();
    const original = post();
    const payload = original.request.body;
    expect(payload).toMatchObject({
      variant: 'SIZE-38',
      stockAlert: true,
      welcomeOffers: false,
      language: 'en',
    });
    expect(payload.eventId).toBeTruthy();
    original.error(new ProgressEvent('error'));
    await render();
    expect(input('stock')!.disabled).toBe(true);
    input('save')!.click();
    const retry = post();
    expect(retry.request.body).toEqual(payload);
    retry.flush({ stockAlert: true, welcomeOffers: false });
    await render();
    expect(input('stock')!.checked).toBe(true);
    expect(input('stock')!.disabled).toBe(true);
    expect(input('welcome')!.checked).toBe(false);
    expect(input('save')!.disabled).toBe(true);
    input('welcome')!.click();
    fixture.detectChanges();
    input('save')!.click();
    const second = post();
    expect(second.request.body).toMatchObject({ stockAlert: false, welcomeOffers: true });
    expect(second.request.body.eventId).not.toBe(payload.eventId);
    second.flush({ stockAlert: true, welcomeOffers: true });
    await render();
    expect(input('save')).toBeNull();
    http.verify();
  });
});
