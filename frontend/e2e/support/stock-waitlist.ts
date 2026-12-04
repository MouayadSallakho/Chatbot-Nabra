import { APIRequestContext, expect } from '@playwright/test';
import { put } from './api';

/** Give the only newly registered visitor a display name through the staff directory. */
export async function nameWaitlistVisitor(
  api: APIRequestContext,
  base: string,
  sku: string,
  name: string,
): Promise<string> {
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
