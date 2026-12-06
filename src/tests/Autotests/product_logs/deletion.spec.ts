import { test, expect } from '../fixtures.ts';
import { type Page, type Route } from '@playwright/test';

// #2043, step 8.7: the Deletion tab. A local server has no log store, so the store's answers are played back with
// page.route; the last test asks the server itself. Filters, names, applications and logs are written by others (any
// holder of a write login), so markup in them must arrive as text.
test.describe('Product logs page: deletion', () => {
  const markup = `<img src=x onerror=alert(1)>svc-${Date.now().toString(36)}`;
  const now = new Date().toISOString();
  const from = '2026-12-01T00:00:00Z';
  const to = '2026-12-06T10:30:15Z';
  const token = 'v1.1765017615.42.mac';

  function alerts(page: Page): string[] {
    const seen: string[] = [];
    page.on('dialog', async dialog => {
      seen.push(`${dialog.type()}: ${dialog.message()}`);
      await dialog.dismiss();
    });
    return seen;
  }

  function json(route: Route, body: unknown, status = 200): Promise<void> {
    return route.fulfill({ status, contentType: 'application/json; charset=utf-8', body: JSON.stringify(body) });
  }

  function deletions(running: boolean) {
    return {
      mode: 'bundled',
      classes: [
        {
          storageClass: 'short', deletionAvailable: true, failures: [],
          running: running ? [{ taskId: '17', tenants: ['0:0'], filter: `{product in ("${markup}")}`, startedAt: now }] : [],
        },
        { storageClass: 'long', deletionAvailable: false, failures: [], running: [] },
      ],
      recent: running ? [{ at: now, by: 'default', storageClass: 'short', tenant: '0:0', taskId: '17', lines: 42, filter: `{product in ("${markup}")}`, running: true }] : [],
    };
  }

  function preview(withToken: boolean) {
    return {
      from, to, lines: 42,
      tasks: [{
        storageClass: 'short', tenant: '0:0', filter: `{product in ("${markup}")} AND _time:[${from},${to}) AND (level:debug)`,
        status: withToken ? 'ok' : 'refused', lines: 42, truncated: false,
        groups: [{ name: markup, application: 'api', log: 'main', lines: 40 }, { name: markup, application: 'api', log: 'audit', lines: 2 }],
      }],
      confirmationToken: withToken ? token : null,
      expiresAt: withToken ? now : null,
    };
  }

  test('A preview shows the counts as text, and the confirmation sends its token and window back', async ({ adminPage: page }) => {
    const seen = alerts(page);
    const previews: any[] = [];
    const runs: any[] = [];
    let started = false;

    await page.route('**/ProductLogs/Deletions**', route => json(route, deletions(started)));
    await page.route('**/ProductLogs/PreviewDeletion**', route => {
      previews.push({ body: route.request().postDataJSON(), antiforgery: route.request().headers()['requestverificationtoken'] });
      return json(route, preview(true));
    });
    await page.route('**/ProductLogs/RunDeletion**', route => {
      runs.push(route.request().postDataJSON());
      started = true;
      return json(route, { tasks: [{ storageClass: 'short', tenant: '0:0', filter: 'f', lines: 42, taskId: '17', status: 'ok' }] });
    });

    await page.goto('/ProductLogs?tab=deletion');
    await expect(page.locator('#pl-tab-deletion')).toHaveClass(/active/);
    await expect(page.locator('#plDeletionRunning')).toHaveText('No deletion is running.');
    await expect(page.locator('#plDeletionClasses')).toContainText('No deletion in: long');
    await expect(page.locator('#plDeletionClass option')).toHaveCount(3);

    await page.locator('#plDeletionName').fill(markup);
    await page.locator('#plDeletionTenant').fill('0:0');
    await page.locator('#plDeletionClass').selectOption('short');
    await page.locator('#plDeletionExtra').fill('level:debug');
    await page.locator('#plDeletionPreview').click();

    await expect(page.locator('#plDeletionSummary')).toContainText('42 line(s)');
    expect(previews).toHaveLength(1);
    expect(previews[0].body).toMatchObject({ productId: null, name: markup, tenant: '0:0', storageClass: 'short', extra: 'level:debug', from: null, to: null });
    expect(previews[0].antiforgery).toBeTruthy();

    const row = page.locator('#plDeletionTasks tr');
    await expect(row).toHaveCount(1);
    await expect(row.nth(0)).toContainText(`${markup} / api / main: 40`);
    await expect(row.nth(0)).toContainText('AND (level:debug)');
    await expect(page.locator('#plDeletionRun')).toHaveText('Delete 42 line(s)');
    await expect(page.locator('#pl-pane-deletion img')).toHaveCount(0);

    await page.locator('#plDeletionRun').click();
    await expect(page.locator('#plDeletionOutcome')).toContainText('short 0:0 task 17');
    expect(runs).toHaveLength(1);
    expect(runs[0]).toMatchObject({ name: markup, tenant: '0:0', storageClass: 'short', extra: 'level:debug', from, to, confirmationToken: token });
    await expect(page.locator('#plDeletionConfirm')).toBeHidden();

    // The list is read again: the task runs, and the deletion is among those started from this server.
    await expect(page.locator('#plDeletionRunning tr')).toHaveCount(1);
    await expect(page.locator('#plDeletionRunning')).toContainText(markup);
    await expect(page.locator('#plDeletionRecent tr')).toHaveCount(1);
    await expect(page.locator('#pl-pane-deletion img')).toHaveCount(0);

    expect(seen).toEqual([]);
    await page.screenshot({ path: test.info().outputPath('deletion-tab.png'), fullPage: true });
  });

  test('A change after the preview drops the confirmation; a preview without a token offers none', async ({ adminPage: page }) => {
    let withToken = true;

    await page.route('**/ProductLogs/Deletions**', route => json(route, deletions(false)));
    await page.route('**/ProductLogs/PreviewDeletion**', route => json(route, preview(withToken)));

    await page.goto('/ProductLogs?tab=deletion');
    await page.locator('#plDeletionName').fill('gone');
    await page.locator('#plDeletionPreview').click();
    await expect(page.locator('#plDeletionConfirm')).toBeVisible();

    await page.locator('#plDeletionLog').fill('main');
    await expect(page.locator('#plDeletionConfirm')).toBeHidden();
    await expect(page.locator('#plDeletionNote')).toContainText('preview again');

    withToken = false;
    await page.locator('#plDeletionPreview').click();
    await expect(page.locator('#plDeletionSummary')).toContainText('short 0:0: refused');
    await expect(page.locator('#plDeletionConfirm')).toBeHidden();
  });

  test('A refused extra filter is marked on its field, and Stop names the class and task', async ({ adminPage: page }) => {
    const stops: URLSearchParams[] = [];

    await page.route('**/ProductLogs/Deletions**', route => json(route, deletions(true)));
    await page.route('**/ProductLogs/PreviewDeletion**', route => json(route, {
      error: 'validation_failed', message: 'The request is invalid.', details: { extra: ["No '|', not even inside quotes: a deletion takes a filter only."] },
    }, 422));
    await page.route('**/ProductLogs/StopDeletion**', route => {
      stops.push(new URL(route.request().url()).searchParams);
      return json(route, { storageClass: 'short', taskId: '17' });
    });

    await page.goto('/ProductLogs?tab=deletion');
    await page.locator('#plDeletionName').fill('gone');
    await page.locator('#plDeletionExtra').fill('_msg:"a|b"');
    await page.locator('#plDeletionPreview').click();
    await expect(page.locator('#plDeletionExtra')).toHaveClass(/is-invalid/);
    await expect(page.locator('#plDeletionForm')).toContainText('not even inside quotes');
    await expect(page.locator('#plDeletionResult')).toBeHidden();

    await page.locator('#plDeletionRunning button', { hasText: 'Stop' }).click();
    await expect.poll(() => stops.length).toBe(1);
    expect(stops[0].get('storageClass')).toBe('short');
    expect(stops[0].get('taskId')).toBe('17');
  });

  test('Without a log store, the server itself refuses a deletion', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=deletion');

    await expect(page.locator('#plDeletionBanner')).toContainText('not configured');
    await expect(page.locator('#plDeletionPreview')).toBeDisabled();

    // Every write checks the antiforgery token.
    const forged = await page.request.post('/ProductLogs/PreviewDeletion', { data: { name: 'gone' } });
    expect(forged.status()).toBe(400);

    const list = await page.request.get('/ProductLogs/Deletions');
    expect(list.status()).toBe(200);
    expect(await list.json()).toMatchObject({ mode: 'off', classes: [], recent: [] });
  });
});
