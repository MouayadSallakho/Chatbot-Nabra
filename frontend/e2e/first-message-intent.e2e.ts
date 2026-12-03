import { randomBytes } from 'node:crypto';
import { post } from './support/api';
import { expect, test } from './support/fixtures';

test('disabling a first-message destination applies only to new conversations', async ({
  page,
  appLanguage,
}) => {
  const id = randomBytes(5).toString('hex');
  const email = 'intent.' + id + '@example.test';
  await post(page.request, '/api/auth/register', {
    email,
    password: randomBytes(24).toString('base64url'),
    language: appLanguage,
  });
  const tenant = await (
    await post(page.request, '/api/tenants', { name: 'Intent routing', slug: 'intent-' + id })
  ).json();
  const base = '/api/tenants/' + tenant.id;
  const agent = await post(page.request, base + '/ai-agents', {
    name: 'Support',
    instructions: 'Answer briefly.',
  });
  await post(
    page.request,
    base + '/ai-agents/' + (await agent.json()).id + '/activate',
    {},
    { 'If-Match': agent.headers()['etag'] },
  );

  async function settings() {
    await page.goto('/workspace-settings');
    await page.getByTestId('routing-settings').click();
  }
  async function send(channel: string, message: string) {
    await page.goto('/channels/' + channel + '-simulator');
    await page.locator('#sim-text').fill(message);
    const [result] = await Promise.all([
      page.waitForResponse(
        (r) =>
          r.request().method() === 'POST' &&
          /\/(direct|page)-events$/.test(new URL(r.url()).pathname),
      ),
      page.locator('form button[type="submit"]').click(),
    ]);
    expect(result.status()).toBe(200);
    return (await result.json()).conversationId as string;
  }
  async function assignment(conversation: string) {
    return (await (await page.request.get(base + '/conversations/' + conversation)).json())
      .assignedTo;
  }
  await settings();
  const delivery = page.locator('[data-intent="delivery"]');
  await delivery.selectOption({ label: 'Owner' });
  await expect(delivery).toBeEnabled();
  const first = await send('messenger', 'وين صار طلبي؟');
  expect((await assignment(first)).email).toBe(email);
  await settings();
  await delivery.selectOption('');
  await expect(delivery).toBeEnabled();
  await settings();
  await expect(delivery).toHaveValue('');
  const second = await send('instagram', 'Where is my order?');
  expect(await assignment(second)).toBeNull();
  await settings();
  const billing = page.locator('[data-intent="billing"]');
  await billing.selectOption({ label: 'Owner' });
  await expect(billing).toBeEnabled();
  expect(await send('instagram', 'Please check my invoice.')).toBe(second);
  expect(await assignment(second)).toBeNull();
  expect((await assignment(first)).email).toBe(email);
  await page.goto('/conversations/' + first);
  await page.getByTestId('show-assignment-history').click();
  const entry = page.getByTestId('assignment-event');
  await expect(entry).toHaveCount(1);
  await expect(page.getByTestId('unassigned-routing')).toHaveCount(0);
  await expect(entry).toContainText('Owner');
  await expect(entry).toContainText(appLanguage === 'ar' ? 'تتبّع الطلب' : 'delivery or tracking');
  await page.goto('/conversations/' + second);
  await expect(page.getByTestId('unassigned-routing')).toContainText(
    appLanguage === 'ar' ? 'رسالة العميل الأولى' : 'first customer message',
  );
  await page.getByTestId('show-assignment-history').click();
  await expect(page.getByTestId('assignment-history')).toContainText(
    appLanguage === 'ar' ? 'لا توجد عمليات إسناد' : 'No automatic assignments',
  );
  await expect(entry).toHaveCount(0);
});
