import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { request as playwrightRequest, type Page } from '@playwright/test';

const baseURL = process.env.PLAYWRIGHT_TEST_BASE_URL || 'https://localhost:443';

// #2118: an administrator removes, by hand, a row a module's collector reported on "Logs of a product". The row is seeded
// the way a collector sends it: a log folder report (LogFolderRequest, Type 1) on the Sensor API's commands route, with the
// product's default key. If the module reports again, the row comes back (owner decision 2026-12-09).
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: removing a reported row', () => {
  const productName = uniqueName('PlReport');
  const typeName = `plreport-${Date.now().toString(36)}`;
  const host = `pw-host-${Date.now().toString(36)}`;
  const folder = '/var/log/pw-report/api';
  let productId = '';
  let key = '';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function write(page: Page, action: string, query: string, data: unknown): Promise<any> {
    const response = await page.request.post(`/ProductLogs/${action}?${query}`, { headers: { RequestVerificationToken: await token(page) }, data });
    expect(response.status(), `${action}: ${await response.text()}`).toBe(200);
    return response.json();
  }

  // What a collector with this computer name sends at its start; with kinds, the kinds its module declares (#2118 part 5a).
  async function report(kinds?: unknown[]): Promise<void> {
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: 'Api', Folder: folder, ...(kinds ? { Kinds: kinds } : {}), Path: `${host}/Api` }],
      });
      expect(response.status(), await response.text()).toBe(200);
      expect(await response.json()).toEqual({});
    } finally {
      await api.dispose();
    }
  }

  function reportedRow(page: Page) {
    return page.locator('#plModRows tr[data-pl-reported]').filter({ hasText: host });
  }

  async function openTab(page: Page): Promise<void> {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);
  }

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await page.goto('/ProductLogs?tab=types');
      await page.request.post(`/ProductLogs/SetProductType?productId=${productId}`, { headers: { RequestVerificationToken: await token(page) }, data: { productType: '' } });
      await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(typeName)}`, { headers: { RequestVerificationToken: await token(page) } });
      await cleanup.product(page, productName);
    } finally {
      await page.close();
    }
  });

  test('A product of a type with the module reports its folder through the Sensor API', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    // The product's default key (the /AccessKeys row id is row_<key>) may add sensors, which a report needs.
    await page.goto('/AccessKeys');
    const keyRow = page.getByRole('row').filter({ hasText: productName });
    await expect(keyRow.first()).toBeVisible();
    key = ((await keyRow.first().getAttribute('id')) ?? '').replace('row_', '');
    expect(key).not.toBe('');

    await page.goto('/ProductLogs?tab=types');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;

    const type = await write(page, 'CreateProductType', '', { name: typeName, description: 'Reported rows' });
    await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
      modules: [{ name: 'Api', kinds: [{ name: 'event', mask: '*.log', parsing: null }] }],
      parsings: [],
      expectedRevision: type.revision,
    });
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });

    await report();

    const modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    expect(modules.modules.map((m: { module: string; host: string; origin: string }) => [m.module, m.host, m.origin])).toEqual([['Api', host, 'collector']]);
  });

  test('Remove on a reported row works: it asks, saying the row comes back, and the table drops the row', async ({ adminPage: page }) => {
    await openTab(page);

    const row = reportedRow(page);
    await expect(row).toHaveCount(1);
    await expect(row).toContainText(`Application (${host})`);

    // Remove is a working control now; Open logs next to it is still a placeholder.
    const remove = row.locator('button:not([data-pl-not-yet])', { hasText: 'Remove' });
    await expect(remove).toBeEnabled();
    await expect(remove).not.toHaveAttribute('aria-disabled', 'true');
    await expect(row.locator('button.pl-not-yet', { hasText: 'Remove' })).toHaveCount(0);
    await expect(row.locator('button.pl-not-yet', { hasText: 'Open logs' })).toBeDisabled();
    // While a module reported its folder, no example row is drawn.
    await expect(page.locator('#plModRows tr.pl-not-yet')).toHaveCount(0);

    // Dismissed: nothing is sent, the row stays.
    const sent: string[] = [];
    const listener = (request: { url(): string }) => { if (request.url().includes('/ProductLogs/RemoveReportedModuleFolder')) sent.push(request.url()); };
    page.on('request', listener);
    page.once('dialog', dialog => void dialog.dismiss());
    await remove.click();
    await page.waitForTimeout(300);
    expect(sent).toEqual([]);
    await expect(row).toHaveCount(1);

    // Accepted: the confirmation names the row and says it comes back if the module reports again.
    let message = '';
    page.once('dialog', dialog => { message = dialog.message(); void dialog.accept(); });
    const removed = page.waitForResponse(r => r.url().includes('/ProductLogs/RemoveReportedModuleFolder'));
    await remove.click();
    expect((await removed).status()).toBe(200);
    page.off('request', listener);

    expect(message).toContain(folder);
    expect(message).toContain(host);
    expect(message).toContain('If the module reports its folder again, the row comes back.');

    // The table is read again: the row is gone, and the example row is drawn instead.
    await expect(reportedRow(page)).toHaveCount(0);
    await expect(page.locator('#plModRows tr.pl-not-yet')).toHaveCount(1);
    await expect(page.locator('#plModDirty')).toBeHidden();
    await expect(page.locator('#plModSummary')).toBeHidden();
  });

  test('The module reports again: the row is back', async ({ adminPage: page }) => {
    await report();
    await openTab(page);

    await expect(reportedRow(page)).toHaveCount(1);
    await expect(reportedRow(page)).toContainText(folder);
  });

  // #2118 part 5a: the kinds a module declares are shown on its reported row, read-only; part 5c: they are read, each with
  // its state, and one the type has a kind of the same name for is marked overridden by it.
  test('The kinds the module declares are shown on its row, read-only, read with their state, or overridden by the type', async ({ adminPage: page }) => {
    await report([
      { Name: 'event', Mask: '*.log', StartPattern: '^\\d{4}-', Vrl: '.kind = "event"' },
      { Name: 'counters', Mask: '*.csv' },
    ]);
    await openTab(page);

    const row = reportedRow(page);
    await expect(row).toHaveCount(1);

    const declared = row.locator('[data-pl-declared-kinds]');
    await expect(declared).toBeVisible();
    await expect(declared).toContainText('Kinds declared by the application');
    // Read now: no "not read yet" mark.
    await expect(declared.locator('.pl-not-yet-mark')).toHaveCount(0);
    await expect(declared).not.toContainText('not read yet', { ignoreCase: true });

    await expect(declared.locator('[data-pl-declared-kind]')).toHaveCount(2);
    const event = declared.locator('[data-pl-declared-kind="event"]');
    await expect(event).toContainText('*.log');
    await expect(declared.locator('[data-pl-declared-kind="counters"]')).toContainText('*.csv');

    // The type has a kind "event" in the module: it wins, and the declared one says so. "counters" is read: it has a state.
    await expect(event.locator('.pl-declared-overridden')).toHaveText("overridden by the type's kind");
    await expect(declared.locator('[data-pl-declared-kind="counters"] .badge')).toHaveCount(1);
    await expect(declared.locator('[data-pl-declared-kind="counters"] .pl-declared-overridden')).toHaveCount(0);

    // The parsing is behind an expander: closed at first, it shows the start pattern and the VRL when opened.
    await expect(event.locator('pre')).toBeHidden();
    await event.locator('summary').click();
    await expect(event).toContainText('^\\d{4}-');
    await expect(event.locator('pre')).toHaveText('.kind = "event"');
    await expect(declared.locator('[data-pl-declared-kind="counters"] details')).toHaveCount(0);

    // Read-only: nothing on the row edits them, and the table is not dirty.
    await expect(declared.locator('input, textarea, select')).toHaveCount(0);
    await expect(page.locator('#plModDirty')).toBeHidden();

    // The read answers them too, with the kinds read: the type's "event" and the declared "counters".
    const modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    expect(modules.modules[0].declaredKinds.map((k: { name: string; overriddenByType: boolean }) => [k.name, k.overriddenByType])).toEqual([['event', true], ['counters', false]]);
    expect(modules.modules[0].kinds.map((k: { kind: string; origin: string }) => [k.kind, k.origin])).toEqual([['event', 'type'], ['counters', 'application']]);

    // On the type's tab, the declared kinds show with the origin "application", grouped under their module: "counters"
    // read-only with its (disabled) Override and Switch off, "event" overridden by the kind set here.
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();
    const api = page.locator('#plKindModules > li').filter({ hasText: 'Api' });
    const counters = api.locator('[data-pl-application-kind="counters"]');
    await expect(counters.locator('.pl-origin-application')).toHaveText('application');
    await expect(counters).toContainText('*.csv');
    await expect(counters).toContainText(`declared by ${productName} (${host})`);
    await expect(counters.locator('button.pl-not-yet', { hasText: 'Override' })).toBeDisabled();
    await expect(counters.locator('button.pl-not-yet', { hasText: 'Switch off' })).toBeDisabled();
    await expect(api.locator('[data-pl-application-kind="event"] .pl-declared-overridden')).toHaveText('overridden: set here wins');
    await expect(page.locator('#plKindDirty')).toBeHidden();

    // With the product chosen in "State of", the same kinds, with their hosts' state.
    await page.locator('#plKindStateOf').selectOption(productId);
    await expect(api.locator('[data-pl-application-kind="counters"]')).toContainText('hosts ok');

    // A report without kinds leaves the row none.
    await report();
    await openTab(page);
    await expect(reportedRow(page)).toHaveCount(1);
    await expect(reportedRow(page).locator('[data-pl-declared-kinds]')).toHaveCount(0);
  });
});
