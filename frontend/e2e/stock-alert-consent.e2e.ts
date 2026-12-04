import { post } from './support/api';
import { e2eWorkspace, expect, signedInTest as test } from './support/fixtures';

test('a one-time stock alert respects withdrawal at dispatch and remains scoped to its variant', async ({
  page,
  appLanguage,
}, info) => {
  const { tenantId } = e2eWorkspace();
  const base = `/api/tenants/${tenantId}`;
  const customers = await page.request.get(`${base}/customers?page=1&pageSize=1`);
  expect(customers.ok()).toBe(true);
  const { items } = await customers.json();
  expect(items).toHaveLength(1);
  const customerId: string = items[0].id;
  const stockAlerts = `${base}/marketing/stock-alerts`;
  const variant = `shoe-38-${appLanguage}`;
  const otherVariant = `shoe-39-${appLanguage}`;

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/customers/${customerId}`);
  const panel = page.getByTestId('stock-alert-panel');
  const control = (name: string) => panel.getByTestId('stock-alert-' + name);

  async function act(button: string, method: 'GET' | 'POST', suffix = '') {
    const [response] = await Promise.all([
      page.waitForResponse(
        (r) =>
          new URL(r.url()).pathname === stockAlerts + suffix && r.request().method() === method,
      ),
      control(button).click(),
    ]);
    expect(response.ok()).toBe(true);
    return response.json();
  }

  async function preview(sku: string) {
    await control('variant').fill(sku);
    return act('preview', 'GET');
  }

  async function requestAndQueue(sku: string) {
    expect(await preview(sku)).toMatchObject({ consent: 'none', reason: 'consent_required' });
    await expect(control('grant')).toBeDisabled();
    await control('evidence').check();
    expect(await act('grant', 'POST', '/consent')).toMatchObject({ consent: 'granted' });
    expect(await act('queue', 'POST', '/queue')).toMatchObject({ delivery: 'pending' });
  }

  await requestAndQueue(variant);
  expect(await act('withdraw', 'POST', '/withdraw')).toMatchObject({
    consent: 'withdrawn',
    delivery: 'cancelled',
    reason: 'withdrawn',
  });

  // A stale worker or a second staff tab may still try to run the queued alert.
  const stale = await post(page.request, stockAlerts + '/simulate', { customerId, variant });
  expect(await stale.json()).toMatchObject({ delivery: 'cancelled', reason: 'withdrawn' });
  await page.reload();
  const cancelled = await preview(variant);
  expect(cancelled.history.map((event: { action: string }) => event.action)).not.toContain(
    'simulated',
  );
  await expect(control('state')).toContainText(
    appLanguage === 'ar' ? /سحب|مسحوب|سُحب|ألغ/ : /withdraw/i,
  );
  await expect(control('simulate')).toHaveCount(0);
  await panel.locator('summary').click();
  await expect(panel.locator('details li')).toHaveCount(3);
  await expect(panel.locator('details li').last()).toContainText(
    appLanguage === 'ar' ? 'سُجّل الانسحاب' : 'Request withdrawn',
  );
  await info.attach('withdrawn-stock-alert', {
    body: await panel.screenshot(),
    contentType: 'image/png',
  });

  await requestAndQueue(otherVariant);
  expect(await act('simulate', 'POST', '/simulate')).toMatchObject({ delivery: 'simulated' });
  const retry = await post(page.request, stockAlerts + '/simulate', {
    customerId,
    variant: otherVariant,
  });
  const delivered = await retry.json();
  expect(
    delivered.history.filter((event: { action: string }) => event.action === 'simulated'),
  ).toHaveLength(1);
  expect((await preview(variant)).delivery).toBe('cancelled');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.emulateMedia({ colorScheme: 'dark' });
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
  await preview(otherVariant);
  await expect(control('state')).toBeVisible();
  expect(await panel.evaluate((element) => element.scrollWidth <= element.clientWidth + 1)).toBe(
    true,
  );
  await info.attach('simulated-stock-alert-mobile', {
    body: await panel.screenshot(),
    contentType: 'image/png',
  });
});
