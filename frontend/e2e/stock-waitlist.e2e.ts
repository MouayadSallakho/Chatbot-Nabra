import { APIRequestContext, BrowserContext } from '@playwright/test';
import { put } from './support/api';
import { e2eWorkspace, expect, signedInTest as test } from './support/fixtures';
import { BASE_URL } from './support/target';
import { agentWithChat } from './support/website-chat';

async function nameDemoCustomer(api: APIRequestContext, base: string, sku: string, name: string) {
  const audience = await api.get(base + '/marketing/stock-alerts/waitlist', {
    params: { variant: sku, quantity: 3 },
  });
  expect(audience.ok()).toBe(true);
  const { items } = await audience.json();
  const newlyJoined = items.filter((row: { displayName: string | null }) => !row.displayName);
  expect(newlyJoined).toHaveLength(1);
  const path = `${base}/customers/${newlyJoined[0].customerId}`;
  const detail = await api.get(path);
  expect(detail.ok()).toBe(true);
  await put(
    api,
    path + '/display-name',
    { displayName: name },
    { 'If-Match': detail.headers()['etag'] },
  );
  return newlyJoined[0].customerId as string;
}

test('size requests are voluntary and the restock preview explains withdrawals and stock limits', async ({
  page,
  browser,
  appLanguage,
}, info) => {
  test.setTimeout(120_000);
  const { tenantId } = e2eWorkspace();
  const base = `/api/tenants/${tenantId}`;
  const key = await agentWithChat(page.request, base, 'Waitlist ' + appLanguage);
  const sku = 'RUN-38-' + appLanguage.toUpperCase();
  const names = appLanguage === 'ar' ? ['ليلى', 'سامر', 'نور'] : ['Layla', 'Samer', 'Noor'];
  async function inboxIds(): Promise<string[]> {
    const inbox = await page.request.get(base + '/conversations');
    expect(inbox.ok()).toBe(true);
    const { items } = await inbox.json();
    return items.map((row: { id: string }) => row.id).sort();
  }
  const existingInbox = await inboxIds();
  const customerIds: string[] = [];
  const guests: BrowserContext[] = [];
  try {
    for (const [index, name] of names.entries()) {
      const guest = await browser.newContext({
        baseURL: BASE_URL,
        viewport: { width: 390, height: 844 },
      });
      guests.push(guest);
      const visitor = await guest.newPage();
      const storefront = `/chat/${key}?lang=${appLanguage}&waitlist=1&variant=${sku}`;
      await visitor.goto(storefront);
      await expect(visitor.getByTestId('waitlist-variant')).toHaveValue(sku);
      const join = visitor.getByTestId('waitlist-request');
      await expect(join).toBeDisabled();
      await visitor.getByTestId('waitlist-consent').check();
      const [requested] = await Promise.all([
        visitor.waitForResponse((r) => r.url().endsWith(`/webchat/${key}/stock-waitlist/request`)),
        join.click(),
      ]);
      expect(requested.ok()).toBe(true);
      expect(await requested.json()).toMatchObject({ variant: sku, consent: 'granted' });
      await expect(visitor.getByTestId('waitlist-withdraw')).toBeVisible();
      customerIds.push(await nameDemoCustomer(page.request, base, sku, name));
      if (index === 0) {
        await visitor.reload();
        await expect(visitor.getByTestId('waitlist-withdraw')).toBeVisible();
        await info.attach('visitor-requested-size', {
          body: await visitor.screenshot(),
          contentType: 'image/png',
        });
      }
      if (index === 1) {
        const [withdrawn] = await Promise.all([
          visitor.waitForResponse((r) => r.url().endsWith('/stock-waitlist/withdraw')),
          visitor.getByTestId('waitlist-withdraw').click(),
        ]);
        expect(await withdrawn.json()).toMatchObject({ consent: 'withdrawn' });
      }
    }
    expect(await inboxIds()).toEqual(existingInbox);

    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/customers');
    await page.getByTestId('waitlist-team-link').click();
    await expect(page).toHaveURL(/\/customers\/stock-waitlist$/u);
    await page.getByTestId('waitlist-team-variant').fill(sku);
    async function restock(quantity: number) {
      await page.getByTestId('waitlist-quantity').fill(String(quantity));
      const [preview] = await Promise.all([
        page.waitForResponse(
          (r) => new URL(r.url()).pathname === `${base}/marketing/stock-alerts/waitlist`,
        ),
        page.getByTestId('waitlist-preview').click(),
      ]);
      expect(preview.ok()).toBe(true);
      return preview.json();
    }
    const first = await restock(1);
    expect(first).toMatchObject({ total: 3, eligibleCount: 1, excludedCount: 2 });
    expect(first.items).toEqual(
      expect.arrayContaining([
        expect.objectContaining({ displayName: names[0], reason: null }),
        expect.objectContaining({ displayName: names[1], reason: 'withdrawn' }),
        expect.objectContaining({ displayName: names[2], reason: 'insufficient_stock' }),
      ]),
    );
    const eligible = page.getByTestId('waitlist-eligible');
    const excluded = page.getByTestId('waitlist-excluded');
    await expect(eligible).toContainText(names[0]);
    await expect(excluded).toContainText(names[1]);
    await expect(excluded).toContainText(names[2]);
    await info.attach('team-restock-preview', {
      body: await page.screenshot({ fullPage: true }),
      contentType: 'image/png',
    });

    expect(await restock(2)).toMatchObject({ total: 3, eligibleCount: 2, excludedCount: 1 });
    await expect(eligible).toContainText(names[2]);
    await expect(excluded).toContainText(names[1]);
    await expect(excluded).not.toContainText(names[2]);
    // The same visitor can then start a real support chat in the normal way.
    const support = await guests[0].newPage();
    await support.goto(`/chat/${key}?lang=${appLanguage}`);
    await support.getByTestId('chat-input').fill('Can you help me choose a size?');
    const [started] = await Promise.all([
      support.waitForResponse(
        (r) => r.url().endsWith(`/webchat/${key}/conversations`) && r.request().method() === 'POST',
      ),
      support.getByTestId('chat-send').click(),
    ]);
    expect(started.ok()).toBe(true);
    const { conversationId } = await started.json();
    await expect.poll(inboxIds).toEqual([...existingInbox, conversationId].sort());
    const thread = await page.request.get(`${base}/conversations/${conversationId}`);
    expect(await thread.json()).toMatchObject({ customer: { id: customerIds[0] } });
  } finally {
    await Promise.all(guests.map((g) => g.close()));
  }
});
