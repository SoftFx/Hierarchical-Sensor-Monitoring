import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { request as playwrightRequest, type Page } from '@playwright/test';

const baseURL = process.env.PLAYWRIGHT_TEST_BASE_URL || 'https://localhost:443';

// #2118, server 3.46.18: a type's category may read the module's containers (readsFrom "container"). "Logs of a type"
// keeps it through a save, shows "<module containers>" and no file mask for it (mockup v3, server 3.46.21), and does not
// take it for a kind that overrides a declared kind of its name: the server still reads that declaration.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: a container category of a type', () => {
  const productName = uniqueName('PlContainer');
  const typeName = `plcontainer-${Date.now().toString(36)}`;
  const host = `pw-host-${Date.now().toString(36)}`;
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

  async function openType(page: Page): Promise<void> {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();
  }

  const moduleHere = (page: Page) => page.locator('#plKindModules > li[data-pl-module="Api"]');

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

  test('A type with a file and a container category; its product declares a kind of the container category name', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    await page.goto('/AccessKeys');
    const keyRow = page.getByRole('row').filter({ hasText: productName });
    await expect(keyRow.first()).toBeVisible();
    key = ((await keyRow.first().getAttribute('id')) ?? '').replace('row_', '');
    expect(key).not.toBe('');

    await page.goto('/ProductLogs?tab=types');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;

    const type = await write(page, 'CreateProductType', '', { name: typeName, description: 'Container category' });
    const tree = await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
      modules: [{ name: 'Api', kinds: [{ name: 'event', mask: '*.log', parsing: null }, { name: 'audit', mask: null, parsing: null, readsFrom: 'container' }] }],
      parsings: [],
      expectedRevision: type.revision,
    });
    expect(tree.modules[0].kinds.map((k: { name: string; readsFrom: string }) => [k.name, k.readsFrom])).toEqual([['event', 'files'], ['audit', 'container']]);
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });

    // The module reports its folder and declares "audit", the name of the type's container category.
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: 'Api', Folder: '/var/log/pw-container/api', Kinds: [{ Name: 'audit', Mask: 'audit*.log' }], Path: `${host}/Api` }],
      });
      expect(response.status(), await response.text()).toBe(200);
    } finally {
      await api.dispose();
    }

    const modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    const row = modules.modules.find((m: { host: string }) => m.host === host);
    expect(row.declaredKinds.map((k: { name: string; overriddenByType: boolean }) => [k.name, k.overriddenByType])).toEqual([['audit', false]]);
  });

  test('The declared kind is not taken as overridden by the container category: Override and Switch off stay open', async ({ adminPage: page }) => {
    await openType(page);

    const audit = moduleHere(page).locator('[data-pl-application-kind="audit"]');
    await expect(audit).not.toContainText('overridden');
    await audit.getByRole('button', { name: 'audit', exact: true }).click();

    const card = page.locator('#plKindDeclared');
    await expect(card.locator('.pl-declared-overridden')).toHaveCount(0);
    await expect(card.locator('button[data-pl-switch-off]')).toBeEnabled();
  });

  test('The container category reads "<module containers>" with no file mask, and a save keeps it a container category', async ({ adminPage: page }) => {
    await openType(page);

    await moduleHere(page).locator('[data-pl-kind="audit"]').getByRole('button', { name: 'audit', exact: true }).click();
    await expect(page.locator('#plKindName')).toHaveValue('audit');
    await expect(page.locator('#plKindReadsFrom')).toHaveValue('container');
    await expect(page.locator('#plKindContainersBox')).toBeVisible();
    await expect(page.locator('#plKindContainersBox .pl-prefix-chip')).toHaveText('<module containers>');
    await expect(page.locator('#plKindFilesBox')).toBeHidden();
    await expect(moduleHere(page).locator('[data-pl-kind="audit"] [data-pl-reads]')).toHaveText('· container');

    // A file category beside it still has its mask to edit, under the module's folder.
    await moduleHere(page).locator('[data-pl-kind="event"]').getByRole('button', { name: 'event', exact: true }).click();
    await expect(page.locator('#plKindReadsFrom')).toHaveValue('files');
    await expect(page.locator('#plKindFilesBox .pl-prefix-chip')).toHaveText('<module folder>/');
    await expect(page.locator('#plKindMask')).toHaveValue('*.log');
    await expect(page.locator('#plKindMask')).toHaveJSProperty('readOnly', false);
    await expect(moduleHere(page).locator('[data-pl-kind="event"] [data-pl-reads]')).toHaveText('· files');

    // An edit of the tree saved from the page keeps the container category as it is.
    await page.locator('#plKindMask').fill('*.txt.log');
    const saved = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    await page.locator('#plKindSave').click();
    expect((await saved).status()).toBe(200);

    const type = await (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
    expect(type.modules[0].kinds.map((k: { name: string; mask: string | null; readsFrom: string }) => [k.name, k.mask, k.readsFrom]))
      .toEqual([['event', '*.txt.log', 'files'], ['audit', null, 'container']]);
  });
});
