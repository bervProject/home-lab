import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { expect, test } from '@playwright/test';

// The host (scripts/e2e-host.mjs) starts with an empty database and this folder as the only source.
const root = process.env.E2E_ROOT ?? join(tmpdir(), 'bm-e2e');
const sourceDir = join(root, 'source');
const PASSWORD = 'correct horse battery staple';

// Finding: a Job created after the page connected does not appear until the page reloads (see below).
// No S3 bucket is configured in this environment, so the backup job cannot finish successfully.
// The test asserts that the job is created and shown with a live or terminal state, and that the
// progress UI or the failure message is rendered. It does not assert a successful upload.
test.describe.configure({ mode: 'serial' });

test('first-run setup, then sign out and sign in again', async ({ page }) => {
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Create a password' })).toBeVisible();

  await page.getByLabel('Password', { exact: true }).fill('short');
  await page.getByLabel('Confirm password').fill('short');
  await page.getByRole('button', { name: 'Set password' }).click();
  await expect(page.getByRole('alert')).toContainText('at least 12');

  await page.getByLabel('Password', { exact: true }).fill(PASSWORD);
  await page.getByLabel('Confirm password').fill(PASSWORD);
  await page.getByRole('button', { name: 'Set password' }).click();
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
  await expect(page.getByRole('status', { name: 'Connection status' })).toHaveText('Live');

  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();

  await page.getByLabel('Password').fill('wrong password here');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('alert')).toBeVisible();

  await page.getByLabel('Password').fill(PASSWORD);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();
});

test('create a rule, run it, and see the job and its progress or failure', async ({ page }) => {
  await page.goto('/');
  await page.getByLabel('Password').fill(PASSWORD);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Overview' })).toBeVisible();

  // Create a rule.
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Rules' }).click();
  await page.getByRole('button', { name: 'New rule' }).click();
  await page.getByLabel('Name').fill('E2E rule');
  await page.getByLabel('Sources (one folder per line)').fill(sourceDir);
  await page.getByRole('button', { name: 'Save rule' }).click();
  await expect(page.getByRole('cell', { name: 'E2E rule', exact: true })).toBeVisible();

  // Run it (Requirement 10.2). The dashboard has no "run now" button, so use the same API the host exposes,
  // with the browser session and its anti-forgery token.
  const rules = await page.request.get('/api/rules');
  expect(rules.ok()).toBeTruthy();
  const rule = (await rules.json()).find((r: { name: string }) => r.name === 'E2E rule');
  const status = await (await page.request.get('/api/auth/status')).json();
  const run = await page.request.post(`/api/rules/${rule.id}/run`, { headers: { 'X-CSRF-TOKEN': status.csrfToken } });
  expect(run.status()).toBe(202);
  const { jobId } = await run.json();

  // The hub snapshot is sent on connect, and the dashboard currently ignores a JobUpdated event for a job
  // it has not seen. Reloading reconnects and loads the new job, so the test reloads before checking the list.
  await page.reload();
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Jobs' }).click();
  const row = page.getByRole('row').filter({ has: page.getByRole('link', { name: `#${jobId}` }) });
  await expect(row).toBeVisible();
  await expect(row).toContainText(/Queued|Running|Paused|Failed|Succeeded|Completed|Cancelled/);

  // Detail page shows state, and either live progress or the failure / log.
  await row.getByRole('link', { name: `#${jobId}` }).click();
  await expect(page.getByRole('heading', { name: new RegExp(`Job #${jobId}`) })).toBeVisible();
  await expect(page.getByText(/State:/)).toBeVisible();
  await expect(
    page.locator('.progress, [role="alert"], ol.log').first(),
  ).toBeVisible({ timeout: 30_000 });
});

