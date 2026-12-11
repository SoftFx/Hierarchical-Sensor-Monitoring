import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { request as playwrightRequest, type Page } from '@playwright/test';

const baseURL = process.env.PLAYWRIGHT_TEST_BASE_URL || 'https://localhost:443';

// #2118 part 6d: the card "Hosts that ship this product's logs" under the module table. What an agent of another product
// says is sent as that agent sends it: one text into its own product's tree, through the Sensor API. A test server has no
// log store, so no configuration to be applied: the applied hosts are played back with page.route.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: the hosts that ship a product', () => {
  const billing = uniqueName('PlShipped');
  const infra = uniqueName('PlAgent');
  const host = `pw-host-${Date.now().toString(36)}`;
  let billingId = '';
  let infraKey = '';

  const card = (page: Page) => page.locator('#plModHostsCard');
  const rows = (page: Page) => page.locator('#plModHosts tr[data-pl-shipping-host]');

  // One value of a string sensor of the agent's product.
  async function says(path: string, value: string): Promise<void> {
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/string', {
        headers: { Key: infraKey, ClientName: 'autotest-client' },
        data: { Path: path, Value: value, Time: new Date().toISOString(), Status: 1 },
      });
      expect(response.ok(), await response.text()).toBe(true);
    } finally {
      await api.dispose();
    }
  }

  async function openTab(page: Page): Promise<void> {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(billingId);
    await expect(page.locator('#plModProductName')).toHaveText(billing);
  }

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await cleanup.product(page, billing);
      await cleanup.product(page, infra);
    } finally {
      await page.close();
    }
  });

  test('A product no agent ships says so, and what to do', async ({ adminPage: page }) => {
    for (const name of [billing, infra]) {
      await page.getByRole('link', { name: 'Products' }).click();
      await page.getByRole('link', { name: 'Add product' }).click();
      await page.getByRole('textbox', { name: 'New product name' }).fill(name);
      await page.getByRole('button', { name: 'Add' }).click();
      await expect(page.getByRole('link', { name, exact: true })).toBeVisible();
    }

    await page.goto('/AccessKeys');
    const keyRow = page.getByRole('row').filter({ hasText: infra });
    await expect(keyRow.first()).toBeVisible();
    infraKey = ((await keyRow.first().getAttribute('id')) ?? '').replace('row_', '');

    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    billingId = products.find(p => p.productName === billing)!.productId;

    await openTab(page);
    await expect(card(page)).toContainText("No agent ships this product's logs yet.");
    await expect(card(page)).toContainText('hsm-linux-probe-logs --add-product-key');
    await expect(card(page)).toContainText('hsm-agent.exe --add-product-key');
    await expect(page.locator('#plModHostsTable')).toBeHidden();
  });

  test('A host of another product\'s agent that is refused shows the reason in plain words, and nothing of that product', async ({ adminPage: page }) => {
    await says(`${host}/.probe/Product logs/Other products`,
      `serves also: Secret product, ${billing}; Secret product: 00000000000000cc not fully applied: p0000000a-src-secret: /srv/secret; ${billing}: the server refuses the key (403): blocked; not shipped`);

    await openTab(page);
    await expect(rows(page)).toHaveCount(1);
    await expect(rows(page).locator('td').nth(0)).toHaveText(host);
    await expect(rows(page).locator('td').nth(1)).toHaveText('Refused');
    await expect(rows(page).locator('td').nth(2)).toHaveText("This product's key on the host is blocked, expired or may not send logs. Nothing is shipped.");
    await expect(rows(page).locator('td').nth(3)).toHaveText(/^(just now|\d+ minutes? ago)$/);
    await expect(rows(page).locator('td').nth(3)).toHaveAttribute('title', /\d/);

    const answer = await (await page.request.get(`/ProductLogs/Hosts?productId=${billingId}`)).text();
    for (const text of [answer, await card(page).innerText()])
      for (const hidden of ['Secret product', infra, 'p0000000a', '/srv/secret', '00000000000000cc', '.probe'])
        expect(text).not.toContain(hidden);
  });

  test('Applied hosts, a silent one and one without a name; a name with markup stays text', async ({ adminPage: page }) => {
    const ago = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString();
    const markup = '<img src=x onerror=alert(1)>';
    const row = (name: string | null, state: string, minutes: number, silent = false) => ({ host: name, state, text: `Text of ${state}.`, lastReport: ago(minutes), silent });

    await page.route('**/ProductLogs/Hosts?**', route => route.fulfill({
      status: 200, contentType: 'application/json; charset=utf-8',
      body: JSON.stringify({
        productId: billingId, platforms: [], deliveries: [], hosts: [],
        shippingHosts: [row(markup, 'applied', 2.5), row('web-2', 'waiting', 200, true), row(null, 'applied', 0)],
      }),
    }));

    await openTab(page);
    await expect(rows(page)).toHaveCount(3);
    await expect(rows(page).nth(0).locator('td')).toHaveText([markup, 'Applied', 'Text of applied.', '2 minutes ago']);
    await expect(rows(page).nth(1)).toContainText('Silent for 3 hours');
    await expect(rows(page).nth(2).locator('td')).toHaveText(['Unnamed host', 'Applied', 'Text of applied.', 'just now']);
    await expect(card(page).locator('img')).toHaveCount(0);
    await expect(page.locator('#plModNoHosts')).toBeHidden();
  });
});
