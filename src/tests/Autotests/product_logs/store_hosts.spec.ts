import { test, expect } from '../fixtures.ts';
import { type Page, type Route } from '@playwright/test';

// #2043, step 8.6: the Store and Hosts tabs. A local server has no log store and no reporting host, so the answers are
// played back with page.route where the tab needs them. Store names, applications, logs, host names and problems are
// written by others (any holder of a write login, any host), so markup in them must arrive as text.
test.describe('Product logs page: store and hosts', () => {
  const markup = `<img src=x onerror=alert(1)>svc-${Date.now().toString(36)}`;
  const productId = '0b6d3c8e-5a1f-4c2e-9d7b-1f2e3a4b5c6d';

  function alerts(page: Page): string[] {
    const seen: string[] = [];
    page.on('dialog', async dialog => {
      seen.push(`${dialog.type()}: ${dialog.message()}`);
      await dialog.dismiss();
    });
    return seen;
  }

  function json(route: Route, body: unknown): Promise<void> {
    return route.fulfill({ status: 200, contentType: 'application/json; charset=utf-8', body: JSON.stringify(body) });
  }

  const now = new Date().toISOString();

  function store(hits: boolean) {
    const storeClass = (name: string, retentionDays: number, maxDisk: string, storedBytes: number) => ({
      name, retentionDays, maxDisk, nameField: 'name', streamFields: ['name'], tenants: [{ tenant: '0:0', streamFields: ['name'] }],
      deletionAvailable: false,
      disk: { sampledAt: now, available: true, status: 'ok', freeBytes: 50 * 1024 ** 3, totalBytes: 200 * 1024 ** 3, storedBytes, readOnly: false },
      hits: hits ? {
        status: 'ok', from: now, to: now, computedAt: now, oldestDay: '2026-11-07', totalLines: 123456,
        days: [{ day: '2026-11-06', lines: 0 }, { day: '2026-11-07', lines: 1000 }, { day: '2026-12-06', lines: 122456 }], failures: [],
      } : undefined,
    });

    return { mode: 'bundled', readPath: 'gate', defaultClass: 'short', classes: [storeClass('short', 30, '20GiB', 3 * 1024 ** 3), storeClass('long', 365, '100GiB', 40 * 1024 ** 3)] };
  }

  test('The store shows each class, and its volumes only when asked, a store name of markup as text', async ({ adminPage: page }) => {
    const seen = alerts(page);
    const volumeRequests: string[] = [];

    await page.route('**/ProductLogs/Store**', route => json(route, store(new URL(route.request().url()).searchParams.get('hits') === 'true')));
    await page.route('**/ProductLogs/Volumes**', route => {
      volumeRequests.push(route.request().url());
      return json(route, {
        window: '7d', mode: 'bundled',
        classes: [
          {
            name: 'short', status: 'ok', from: now, to: now, computedAt: now, truncated: true, failures: [],
            volumes: [
              { tenant: '0:0', name: 'gateway', application: 'api', log: 'main', lines: 5000, bytes: 3 * 1024 ** 2, productId, productName: 'Gateway' },
              { tenant: '0:0', name: markup, application: markup, log: 'main', lines: 10, bytes: 900, productId: null, productName: null },
            ],
          },
          { name: 'long', status: 'partial', from: now, to: now, computedAt: now, truncated: false, failures: ['7:0: Refused'], volumes: [] },
        ],
      });
    });

    await page.goto('/ProductLogs?tab=store');
    await expect(page.locator('#pl-tab-store')).toHaveClass(/active/);

    const classes = page.locator('#plStoreClasses > tr');
    await expect(classes).toHaveCount(2);
    await expect(classes.nth(0)).toContainText('short');
    await expect(classes.nth(0)).toContainText('30 days');
    await expect(classes.nth(0)).toContainText('20GiB');
    await expect(classes.nth(0)).toContainText('stored 3.0 GB');
    await expect(classes.nth(0)).toContainText('oldest day kept: 2026-11-07');
    await expect(classes.nth(1)).toContainText('365 days');

    // Volumes are a heavy read of the store: none until asked.
    await page.waitForTimeout(500);
    expect(volumeRequests).toEqual([]);

    await page.locator('#plVolumesWindow').selectOption('7d');
    await page.locator('#plVolumesLoad').click();

    const rows = page.locator('#plVolumes tr');
    await expect(rows).toHaveCount(2);
    expect(volumeRequests).toHaveLength(1);
    expect(new URL(volumeRequests[0]).searchParams.get('window')).toBe('7d');

    await expect(rows.nth(0).getByRole('link', { name: 'Gateway' })).toHaveAttribute('href', `/ProductLogs?tab=products&product=${productId}`);
    await expect(rows.nth(1).locator('td').nth(2)).toHaveText(markup);
    await expect(rows.nth(1)).toContainText('no product');
    await expect(page.locator('#plVolumesNote')).toContainText('only the largest volumes are shown');
    await expect(page.locator('#plVolumesNote')).toContainText('7:0: Refused');
    await expect(page.locator('#pl-pane-store img')).toHaveCount(0);

    // The filter narrows the rows on the page without another read.
    await page.locator('#plVolumesFilter').fill('gateway');
    await expect(rows).toHaveCount(1);
    expect(volumeRequests).toHaveLength(1);
    await page.locator('#plVolumesFilter').fill('');

    expect(seen).toEqual([]);
    await page.screenshot({ path: test.info().outputPath('store-tab.png'), fullPage: true });
  });

  test('The hosts tab opens with the filters of its link, sends them, and shows a host of markup as text', async ({ adminPage: page }) => {
    const seen = alerts(page);
    const requests: URLSearchParams[] = [];

    await page.route('**/ProductLogs/AllHosts**', route => {
      const query = new URL(route.request().url()).searchParams;
      requests.push(query);
      return json(route, {
        total: 150, offset: Number(query.get('offset') ?? 0), limit: 100,
        hosts: [
          {
            productId, productName: 'Gateway', host: markup, platform: 'linux', version: 'v1', currentVersion: 'v2', applied: true,
            state: 'behind', configuration: 'composed', problem: `${markup} refused`, status: 'Ok',
            skippedSources: [{ sourceId: 'iis', reason: 'windows only' }], lastSeen: now,
            // #2101: a source the host reports in error is listed in the Problems cell with its text.
            sourceProblems: [{ componentId: 'src-containers', sourceId: null, state: 'error', detail: `container ${markup} is not read` }],
          },
        ],
      });
    });

    await page.goto('/ProductLogs?tab=hosts&platform=linux&state=behind');
    await expect(page.locator('#pl-tab-hosts')).toHaveClass(/active/);
    await expect(page.locator('#plAllHostsPlatform')).toHaveValue('linux');
    await expect(page.locator('#plAllHostsState')).toHaveValue('behind');

    const rows = page.locator('#plAllHosts tr');
    await expect(rows).toHaveCount(1);
    expect(requests[0].get('platform')).toBe('linux');
    expect(requests[0].get('state')).toBe('behind');
    expect(requests[0].get('offset')).toBe('0');

    await expect(rows.nth(0).locator('td').nth(0)).toHaveText(markup);
    await expect(rows.nth(0)).toContainText(`${markup} refused`);
    await expect(rows.nth(0)).toContainText('current: v2');
    await expect(rows.nth(0)).toContainText('iis: windows only');
    await expect(rows.nth(0)).toContainText(`src-containers: error — container ${markup} is not read`);
    await expect(page.locator('#plAllHostsNote')).toHaveText('Hosts 1–1 of 150.');
    await expect(page.locator('#pl-pane-hosts img')).toHaveCount(0);

    // The next page is asked for by offset; a filter change starts again at the first and moves the address.
    await page.locator('#plAllHostsNext').click();
    await expect.poll(() => requests.length).toBe(2);
    expect(requests[1].get('offset')).toBe('100');

    await page.locator('#plAllHostsState').selectOption('current');
    await expect.poll(() => requests.length).toBe(3);
    expect(requests[2].get('state')).toBe('current');
    expect(requests[2].get('offset')).toBe('0');
    await expect(page).toHaveURL(/tab=hosts&platform=linux&state=current/);

    expect(seen).toEqual([]);
    await page.screenshot({ path: test.info().outputPath('hosts-tab.png'), fullPage: true });
  });

  test('Without a log store, the server itself answers the tabs', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=store');

    await expect(page.locator('#plStoreSummary')).toContainText('not configured');
    await page.locator('#plVolumesLoad').click();
    await expect(page.locator('#plVolumesNote')).toHaveText('The log store is not configured.');

    const hosts = await page.request.get('/ProductLogs/AllHosts?limit=501');
    expect(hosts.status()).toBe(400);
    expect((await hosts.json()).details).toHaveProperty('limit');

    const volumes = await page.request.get('/ProductLogs/Volumes?window=2h');
    expect(volumes.status()).toBe(400);
    expect((await volumes.json()).details).toHaveProperty('window');

    // A local server has no reporting host: the tab says so, and the Products tab's own hosts table is not written to.
    await page.goto('/ProductLogs?tab=hosts');
    await expect(page.locator('#plAllHosts')).toHaveText('No host matches the filters.');
    await expect(page.locator('#plHosts tr')).toHaveCount(0);
  });
});
