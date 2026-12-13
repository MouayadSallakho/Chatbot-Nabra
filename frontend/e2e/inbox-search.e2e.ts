import { e2eLongConversation, expect, signedInTest as test } from './support/fixtures';

test('finds an older message, clears a miss and keeps the inbox usable on a narrow screen', async ({
  page,
  appLanguage,
}) => {
  await page.setViewportSize({ width: 360, height: 800 });
  await page.goto('/conversations');
  const search = page.getByRole('searchbox');
  await expect(search).toHaveAccessibleName(
    appLanguage === 'ar'
      ? 'ابحث بالاسم أو المرجع أو نص الرسالة'
      : 'Search names, references or messages',
  );
  await search.fill('Opening message');
  await search.press('Enter');
  const row = page.locator('a.conversation-row').filter({ hasText: 'Reply number 49' });
  await expect(row).toHaveAttribute('href', new RegExp(e2eLongConversation()));
  await page.locator('form[role="search"] summary').click();
  await page.locator('select[name="channel"]').selectOption('WhatsApp');
  const apply = page.getByRole('button', {
    name: appLanguage === 'ar' ? 'تطبيق التصفية' : 'Apply filters',
  });
  await apply.click();
  await expect(
    page.getByText(appLanguage === 'ar' ? 'لا توجد محادثات مطابقة' : 'No matching conversations'),
  ).toBeVisible();
  await expect(row).toHaveCount(0);
  await page.locator('select[name="channel"]').selectOption('WebChat');
  await page.locator('select[name="status"]').selectOption('Open');
  await search.press('Enter');
  await expect(row).toBeVisible();
  await search.fill('طلب بلا نتيجة %_');
  await search.press('Enter');
  await expect(
    page.getByText(appLanguage === 'ar' ? 'لا توجد محادثات مطابقة' : 'No matching conversations'),
  ).toBeVisible();
  await page
    .getByRole('button', { name: appLanguage === 'ar' ? 'مسح البحث' : 'Clear search' })
    .click();
  await expect(search).toHaveValue('');
  await expect(search).toBeFocused();
  await expect(row).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(
    true,
  );
});

test('opens the overdue view directly and keeps queue selection explicit', async ({ page }) => {
  await page.setViewportSize({ width: 1366, height: 768 });
  await page.goto('/overview');
  await page.getByTestId('overview-overdue').click();
  await expect(page.getByTestId('view-overdue')).toHaveAttribute('aria-current', 'true');
  await expect(page).toHaveURL(/\/conversations\?view=overdue$/);
  await page.goto('/conversations?view=all');
  const search = page.getByRole('searchbox');
  await search.fill('Opening message');
  await search.press('Enter');
  const open = page.getByTestId('open-first-result');
  await expect(open).toHaveAttribute('href', new RegExp(e2eLongConversation()));
  const target = await open.getAttribute('href');
  expect(target).toContain('?view=all');
  await open.click();
  await expect(page).toHaveURL(target!);
  await expect(search).toHaveValue('Opening message');
});
