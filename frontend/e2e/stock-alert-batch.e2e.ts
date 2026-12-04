import { post } from './support/api';
import { closeWithin, e2eWorkspace, expect, signedInTest as test } from './support/fixtures';
import { nameWaitlistVisitor } from './support/stock-waitlist';
import { BASE_URL } from './support/target';
import { agentWithChat } from './support/website-chat';

test('a late withdrawal is skipped and a repeated restock creates just one simulated alert', async ({
  page,
  browser,
  appLanguage,
}, info) => {
  test.setTimeout(120_000);
  const { tenantId } = e2eWorkspace();
  const tenant = `/api/tenants/${tenantId}`;
  const marketing = tenant + '/marketing/stock-alerts';
  const channel = await agentWithChat(page.request, tenant, 'Local stock batch ' + appLanguage);
  const sku = 'RUN-40-' + appLanguage.toUpperCase();
  const eventId = 'RESTOCK-40-' + appLanguage.toUpperCase();
  const waitlist = `/api/public/webchat/${channel}/stock-waitlist`;
  const guests = [
    {
      name: appLanguage === 'ar' ? 'نور' : 'Noor',
      context: await browser.newContext({ baseURL: BASE_URL }),
    },
    {
      name: appLanguage === 'ar' ? 'ليلى' : 'Layla',
      context: await browser.newContext({ baseURL: BASE_URL }),
    },
  ];
  try {
    const customers: string[] = [];
    for (const { name, context } of guests) {
      expect((await context.request.get(waitlist, { params: { variant: sku } })).ok()).toBe(true);
      await post(context.request, waitlist + '/request', {
        variant: sku,
        affirmativeConsent: true,
      });
      customers.push(await nameWaitlistVisitor(page.request, tenant, sku, name));
    }

    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/customers/stock-waitlist');
    await page.getByTestId('waitlist-team-variant').fill(sku);
    await page.getByTestId('waitlist-quantity').fill('2');
    await page.getByTestId('stock-batch-reference').fill(eventId);
    async function batchAction(button: string, path: string) {
      const [response] = await Promise.all([
        page.waitForResponse(
          (r) => r.request().method() === 'POST' && new URL(r.url()).pathname === marketing + path,
        ),
        page.getByTestId(button).click(),
      ]);
      expect(response.ok()).toBe(true);
      return response.json();
    }
    expect(await batchAction('stock-batch-prepare', '/batches')).toMatchObject({
      eventId,
      status: 'prepared',
      selectedCount: 2,
      simulatedCount: 0,
      replayed: false,
    });
    const visitor = await guests[1].context.newPage();
    await visitor.setViewportSize({ width: 390, height: 844 });
    await visitor.goto(`/chat/${channel}?lang=${appLanguage}&waitlist=1&variant=${sku}`);
    const [withdrawal] = await Promise.all([
      visitor.waitForResponse((r) => r.url().endsWith('/stock-waitlist/withdraw')),
      visitor.getByTestId('waitlist-withdraw').click(),
    ]);
    expect(await withdrawal.json()).toMatchObject({ variant: sku, consent: 'withdrawn' });
    await expect(visitor.getByTestId('waitlist-status')).toContainText(
      appLanguage === 'ar' ? 'سُحب طلبك' : 'Your request was withdrawn',
    );
    await info.attach('batch-withdrawal', {
      body: await visitor.screenshot(),
      contentType: 'image/png',
    });

    const completed = await batchAction('stock-batch-run', '/batches/' + eventId + '/run');
    expect(completed).toMatchObject({
      eventId,
      status: 'completed',
      selectedCount: 2,
      simulatedCount: 1,
      skippedCount: 1,
    });
    expect(completed.items).toEqual(
      expect.arrayContaining([
        expect.objectContaining({ customerId: customers[0], status: 'simulated' }),
        expect.objectContaining({
          customerId: customers[1],
          status: 'skipped',
          reason: 'withdrawn',
        }),
      ]),
    );
    const replay = await batchAction('stock-batch-prepare', '/batches');
    expect(replay).toMatchObject({
      eventId,
      status: 'completed',
      replayed: true,
      simulatedCount: 1,
      skippedCount: 1,
      items: completed.items,
    });
    await expect(page.getByTestId('stock-batch-replay-status')).toBeVisible();
    const rows = page.getByTestId('stock-batch-rows');
    await expect(rows.locator('[data-outcome="simulated"]')).toContainText(guests[0].name);
    await expect(rows.locator('[data-outcome="skipped"]')).toContainText(guests[1].name);
    await expect(page.getByTestId('stock-batch-simulated-count')).toHaveText(/^\s*[1١]\s*$/u);
    await page.getByTestId('stock-batch-result').scrollIntoViewIfNeeded();
    await info.attach('batch-replayed', {
      body: await page.getByTestId('stock-batch-result').screenshot(),
      contentType: 'image/png',
    });
    await page.reload();
    await expect(page.getByTestId('stock-batch-simulated-count')).toHaveText(/^\s*[1١]\s*$/u);
    await expect(rows.locator('[data-outcome="skipped"]')).toContainText(guests[1].name);
    // Verify saved customer histories independently of the batch totals and UI.
    for (const [index, customerId] of customers.entries()) {
      const result = await page.request.get(marketing, { params: { customerId, variant: sku } });
      expect(result.ok()).toBe(true);
      const { history } = await result.json();
      expect(history.filter((e: { action: string }) => e.action === 'simulated')).toHaveLength(
        index === 0 ? 1 : 0,
      );
    }
  } finally {
    await Promise.all(guests.map((g) => closeWithin(g.context)));
  }
});
