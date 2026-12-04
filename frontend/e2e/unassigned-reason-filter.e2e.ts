import { randomBytes } from 'node:crypto';
import { post } from './support/api';
import { expect, test } from './support/fixtures';

test('a saved inbox view restores the unassigned reason and can be cleared', async ({
  page,
  appLanguage,
}) => {
  const id = randomBytes(5).toString('hex');
  await post(page.request, '/api/auth/register', {
    email: 'reason.' + id + '@example.test',
    password: randomBytes(24).toString('base64url'),
    language: appLanguage,
  });
  const tenant = await (
    await post(page.request, '/api/tenants', { name: 'Reason filter', slug: 'reasons-' + id })
  ).json();
  const endpoint = '/api/tenants/' + tenant.id + '/conversations';
  const nextList = (reason: string | null) =>
    page.waitForResponse((response) => {
      const url = new URL(response.url());
      return (
        response.request().method() === 'GET' &&
        url.pathname === endpoint &&
        url.searchParams.get('unassignedReason') === reason &&
        response.ok()
      );
    });
  await page.goto('/conversations');
  const form = page.getByRole('search');
  await form.locator('summary').click();
  const filter = page.getByTestId('filter-unassigned-reason');
  await filter.selectOption('noEligibleMember');
  await Promise.all([
    nextList('noEligibleMember'),
    form.locator('details button[type=submit]').click(),
  ]);
  await page.getByTestId('saved-views').click();
  await page.getByTestId('view-name').fill('Review team eligibility');
  await page.getByTestId('save-view').click();
  const saved = page.getByTestId('apply-saved-view').filter({ hasText: 'Review team eligibility' });
  await expect(saved).toBeVisible();
  await page.reload();
  await page.getByTestId('saved-views').click();
  await Promise.all([nextList('noEligibleMember'), saved.click()]);
  await expect(saved).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('applied-routing-reason')).toBeVisible();
  await form.locator('summary').click();
  await expect(filter).toHaveValue('noEligibleMember');
  await expect(form.locator('[name=assignee]')).toHaveValue('unassigned');
  await expect(form.locator('[name=status]')).toHaveValue('Open');
  await Promise.all([nextList(null), form.locator(':scope > button[type=button]').click()]);
  await expect(filter).toHaveValue('');
  await expect(saved).toHaveAttribute('aria-pressed', 'false');
  await expect(page.getByTestId('applied-routing-reason')).toHaveCount(0);
});
