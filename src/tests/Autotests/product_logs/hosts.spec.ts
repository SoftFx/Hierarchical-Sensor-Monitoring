import { test, expect } from '../fixtures.ts';
import { type Page, type Route } from '@playwright/test';

// #2043, step 8.6: the Hosts tab. A local server has no reporting host, so the answers are played back with page.route
// where the tab needs them. Host names and problems are written by others (any host), so markup in them must arrive as text.
test.describe('Product logs page: hosts', () => {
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

  test('Without a reporting host, the server itself answers the tab', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs');

    const hosts = await page.request.get('/ProductLogs/AllHosts?limit=501');
    expect(hosts.status()).toBe(400);
    expect((await hosts.json()).details).toHaveProperty('limit');

    // A local server has no reporting host: the tab says so, and the Products tab's own hosts table is not written to.
    await page.goto('/ProductLogs?tab=hosts');
    await expect(page.locator('#plAllHosts')).toHaveText('No host matches the filters.');
    await expect(page.locator('#plHosts tr')).toHaveCount(0);
  });
});
