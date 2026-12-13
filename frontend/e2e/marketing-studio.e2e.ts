import {
  expect as defaultExpect,
  signedInTest as test,
  directionOf,
  e2eWorkspace,
} from './support/fixtures';
import { Page } from '@playwright/test';
import { agentWithChat } from './support/website-chat';
import { BASE_URL } from './support/target';
test('a storefront visitor independently requests stock and welcome journeys and sees the saved choices after reopening', async ({
  page,
  browser,
  appLanguage,
}) => {
  test.setTimeout(120000);
  const base = '/api/tenants/' + e2eWorkspace().tenantId;
  const key = await agentWithChat(page.request, base, 'Studio storefront ' + appLanguage);
  const variant = 'STUDIO-' + Date.now();
  const guest = await browser.newContext({
    baseURL: BASE_URL,
    viewport: { width: 390, height: 844 },
    locale: appLanguage,
  });
  try {
    const visitor = await guest.newPage();
    await visitor.goto('/chat/' + key + '?waitlist=1&variant=' + variant + '&lang=' + appLanguage);
    await expect(visitor.getByTestId('visitor-campaign-save')).toHaveCount(0);
    await visitor.getByTestId('waitlist-consent').check();
    await visitor.getByTestId('waitlist-request').click();
    const stock = visitor.getByTestId('visitor-campaign-stock'),
      welcome = visitor.getByTestId('visitor-campaign-welcome'),
      save = visitor.getByTestId('visitor-campaign-save');
    await expect(stock).not.toBeChecked();
    await expect(welcome).not.toBeChecked();
    await expect(save).toBeDisabled();
    async function apply(stockAlert: boolean, welcomeOffers: boolean) {
      const [res] = await Promise.all([
        visitor.waitForResponse(
          (r) => r.request().method() === 'POST' && r.url().endsWith('/campaign-consent'),
        ),
        save.click(),
      ]);
      expect(res.ok()).toBe(true);
      expect(await res.json()).toMatchObject({ stockAlert, welcomeOffers });
    }
    await stock.check();
    await apply(true, false);
    await visitor.reload();
    await expect(stock).toBeChecked();
    await expect(stock).toBeDisabled();
    await expect(welcome).not.toBeChecked();
    await welcome.check();
    await apply(true, true);
    await visitor.reload();
    await expect(welcome).toBeChecked();
    await expect(welcome).toBeDisabled();
    const forSubject = async (subject: string) =>
      (await page.request.get(base + '/marketing/studio/events', { params: { subject } })).json();
    const stockEvents = await forSubject(variant);
    const trigger = stockEvents.find((e: { kind: string }) => e.kind === 'stock-requested');
    expect(trigger.customerId).toBeTruthy();
    expect(stockEvents).toEqual(
      expect.arrayContaining([
        expect.objectContaining({
          kind: 'consent-granted',
          customerId: trigger.customerId,
          data: expect.objectContaining({ channel: 'whatsapp', purpose: 'stock-alert' }),
        }),
      ]),
    );
    const offers = await forSubject('store-welcome');
    expect(offers).toEqual(
      expect.arrayContaining([
        expect.objectContaining({ kind: 'subscribed', customerId: trigger.customerId }),
        expect.objectContaining({
          kind: 'consent-granted',
          customerId: trigger.customerId,
          data: expect.objectContaining({ channel: 'whatsapp', purpose: 'welcome-offer' }),
        }),
      ]),
    );
  } finally {
    await guest.close();
  }
});

const expect = defaultExpect.configure({ timeout: 20000 });

async function runSimulation(page: Page, id: string) {
  const [delivery] = await Promise.all([
    page.waitForResponse(
      (r) => r.request().method() === 'POST' && r.url().endsWith('/campaigns/' + id + '/run'),
    ),
    page.getByTestId('studio-run').click(),
  ]);
  expect(delivery.ok()).toBe(true);
  return delivery.json();
}

const journeyKeys = [
  'back-in-stock',
  'abandoned-cart',
  'welcome-offer',
  'seasonal-launch',
  'replenishment',
  'win-back',
  'booking-waitlist',
  'travel-quote',
  'booking-reminder',
  'instagram-comment',
  'messenger-ad',
  'support-feedback',
];
test('all twelve journeys move an eligible example from a saved draft to one local receipt', async ({
  page,
}) => {
  test.setTimeout(300000);
  for (const key of journeyKeys) {
    await test.step(key, async () => {
      const id = await draft(page, key, 'Studio journey · ' + key);
      await page.getByTestId('studio-approve').click();
      expect(await runSimulation(page, id)).toMatchObject({ selected: 1, delivered: 1 });
      await expect(page.getByTestId('studio-delivered')).toHaveText('1', { timeout: 20000 });
      await expect(page.getByTestId('studio-run')).toBeEnabled();
      const result = await page.request.get(
        '/api/tenants/' + e2eWorkspace().tenantId + '/marketing/studio/campaigns/' + id + '/report',
      );
      expect(await result.json()).toMatchObject({
        selected: 1,
        delivered: 1,
        rows: [{ attempts: 1, status: 'delivered' }],
      });
    });
  }
});

test('journey shortcuts prepare the chosen draft without saving it', async ({ page }) => {
  await page.goto('/marketing');
  await expect(page.locator('[data-journey]')).toHaveCount(journeyKeys.length);
  for (const key of journeyKeys) {
    await page.locator('[data-journey="' + key + '"]').click();
    await expect(page.getByTestId('studio-journey')).toHaveValue(key);
    await expect(page.getByTestId('studio-name')).toHaveValue('');
    await page.getByTestId('studio-cancel-draft').click();
  }
});

async function draft(page: Page, journey: string, name: string) {
  await page.goto('/marketing');
  await page.getByTestId('studio-new').click();
  const journeys = page.getByTestId('studio-journey');
  await expect(journeys.locator('option')).toHaveCount(12);
  await journeys.selectOption(journey);
  await page.getByTestId('studio-name').fill(name);
  await page.getByTestId('studio-example').click();
  await expect(page.getByTestId('studio-example-ready')).toBeVisible();
  await page.getByTestId('studio-template-approved').check();
  await page.getByTestId('studio-save').click();
  await expect(page.getByTestId('studio-review')).toBeVisible();
  await expect(page.getByTestId('studio-eligible')).toHaveText('1');
  return new URL(page.url()).searchParams.get('campaign')!;
}

test('campaign staff can recover a lost delivery confirmation, inspect the receipt, and route the response into the team inbox', async ({
  page,
  appLanguage,
}) => {
  test.setTimeout(120000);
  const title = 'Stock confirmation ' + Date.now();
  const id = await draft(page, 'back-in-stock', title);
  await expect(page.locator('html')).toHaveAttribute('dir', directionOf(appLanguage));
  await page.getByTestId('studio-approve').click();
  await page.getByTestId('studio-outcome').selectOption('unknown');
  expect(await runSimulation(page, id)).toMatchObject({ unknown: 1 });
  await page.getByTestId('studio-reconcile').click();
  await expect(page.getByTestId('studio-delivered')).toHaveText('1');
  await page.getByTestId('studio-outcome').selectOption('delivered');
  expect(await runSimulation(page, id)).toMatchObject({ delivered: 1 });
  await expect(page.getByTestId('studio-run')).toBeEnabled();
  const api = '/api/tenants/' + e2eWorkspace().tenantId + '/marketing/studio/campaigns/' + id;
  const report = await (await page.request.get(api + '/report')).json();
  expect(report.rows).toHaveLength(1);
  expect(report.rows[0]).toMatchObject({ status: 'delivered', attempts: 1 });
  await page.reload();
  await expect(page.getByTestId('studio-delivered')).toHaveText('1');
  await expect(page.getByTestId('service-delivered')).toHaveText(/1\s*\/\s*1/);
  await expect(page.getByTestId('service-first-reply')).toHaveText('—');
  await expect(page.getByTestId('service-samples')).toHaveText('0');
  const reply = page.locator('app-marketing-reply-simulator');
  await reply
    .getByRole('button', {
      name: appLanguage === 'ar' ? 'معاينة رابط التفضيلات' : 'Preview preference link',
    })
    .click();
  const [preferences] = await Promise.all([
    page.waitForEvent('popup'),
    reply
      .getByRole('link', {
        name: appLanguage === 'ar' ? 'فتح تفضيلات العميل' : 'Open customer preferences',
      })
      .click(),
  ]);
  try {
    await preferences.getByRole('radio').last().check();
    const [withdrawal] = await Promise.all([
      preferences.waitForResponse(
        (r) => r.request().method() === 'POST' && r.url().endsWith('/preferences/withdraw'),
      ),
      preferences
        .getByRole('button', {
          name: appLanguage === 'ar' ? 'تأكيد تفضيلاتي' : 'Confirm preference',
        })
        .click(),
    ]);
    expect(withdrawal.ok()).toBe(true);
    await expect(preferences.getByRole('status')).toContainText(
      appLanguage === 'ar' ? 'حُفظ اختيارك' : 'Your choice has been saved',
    );
  } finally {
    await preferences.close();
  }
  await reply
    .getByRole('button', {
      name: appLanguage === 'ar' ? 'محاكاة ردّ العميل' : 'Simulate a customer reply',
    })
    .click();
  await reply
    .locator('textarea')
    .fill(appLanguage === 'ar' ? 'أرغب في تفاصيل المقاس' : 'Please send the size details.');
  await reply.locator('button[type=submit]').click();
  await reply
    .getByRole('link', { name: appLanguage === 'ar' ? 'فتح المحادثة' : 'Open the conversation' })
    .click();
  await expect(page).toHaveURL(/\/conversations\/[a-f0-9-]+/);
});

test('withdrawing through the staff activity page after approval excludes a named test customer at dispatch', async ({
  page,
}) => {
  test.setTimeout(120000);
  await page.setViewportSize({ width: 390, height: 844 });
  const id = await draft(page, 'seasonal-launch', 'Seasonal withdrawal ' + Date.now());
  await page.getByTestId('studio-approve').click();
  await expect(page.getByTestId('studio-run')).toBeVisible();
  await page.getByTestId('studio-audience').locator('article button').click();
  await page.getByTestId('studio-event-type').selectOption('consent-withdrawn');
  await expect(page.getByTestId('studio-event-identity')).not.toHaveValue('');
  const [recorded] = await Promise.all([
    page.waitForResponse(
      (r) => r.request().method() === 'POST' && r.url().endsWith('/studio/events'),
    ),
    page.getByTestId('studio-event-save').click(),
  ]);
  expect(recorded.ok()).toBe(true);
  await page.getByTestId('studio-return-review').click();
  await expect(page.getByTestId('studio-eligible')).toHaveText('0');
  expect(await runSimulation(page, id)).toMatchObject({ skipped: 1 });
  await expect(page.getByTestId('studio-run')).toBeEnabled();
  const api = '/api/tenants/' + e2eWorkspace().tenantId + '/marketing/studio/campaigns/' + id;
  const report = await (await page.request.get(api + '/report')).json();
  expect(report).toMatchObject({ delivered: 0, skipped: 1 });
  expect(report.rows[0]).toMatchObject({ reason: 'withdrawn', attempts: 0 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(
    true,
  );
});
