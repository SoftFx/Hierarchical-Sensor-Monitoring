import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Page } from '@playwright/test';

// #2118, owner 2026-12-12: a product that reads its logs through its own sources (a journal source, a folder source, the
// conventions) shows them on the two simple tabs, read-only: as rows of the module card on "Logs of a product" and as
// modules and kinds of the tree on "Logs of a type" for the product in "State of", which opens at the type's first
// product. What names no module (the conventional folder, the containers) is the product's default module, named after
// the product. The sources are set through the action the Products tab calls (SetProductSources).
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: a product\'s own sources on the two simple tabs', () => {
  const productName = uniqueName('PlSrc');
  const typeName = `plsrc-${Date.now().toString(36)}`;
  let productId = '';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function write(page: Page, action: string, query: string, data: unknown): Promise<any> {
    const response = await page.request.post(`/ProductLogs/${action}?${query}`, { headers: { RequestVerificationToken: await token(page) }, data });
    expect(response.status(), `${action}: ${await response.text()}`).toBe(200);
    return response.json();
  }

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await page.goto('/ProductLogs?tab=kinds');
      await page.request.post(`/ProductLogs/SetProductType?productId=${productId}`, { headers: { RequestVerificationToken: await token(page) }, data: { productType: '' } });
      await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(typeName)}`, { headers: { RequestVerificationToken: await token(page) } });
      await cleanup.product(page, productName);
    } finally {
      await page.close();
    }
  });

  test('A product of a type with a journal source and a folder source is set up', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    await page.goto('/ProductLogs?tab=kinds');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;

    await write(page, 'CreateProductType', '', { name: typeName, description: null });
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });

    const product = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    await write(page, 'SetProductSources', `productId=${productId}`, {
      sources: [
        { kind: 'journal', module: 'journal', logKind: 'system', units: ['systemd-journald.service', 'cron.service', 'systemd-logind.service', 'polkit.service'], enabled: true },
        { kind: 'folder', module: 'var-log', logKind: 'files', path: '/var/log', include: ['*.log'], enabled: true },
      ],
      disabledTypeSourceIds: [],
      expectedRevision: product.revision,
    });
  });

  test('Logs of a product: each source is a read-only row under its module, the conventions under the default module', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);

    const sources = page.locator('#plModSourceRows');
    const journal = sources.locator('tr[data-pl-source-module="journal"]');
    await expect(journal).toHaveCount(1);
    await expect(journal).toContainText('system');
    await expect(journal).toContainText('On the server');
    // A long list of units is cut, the whole list in the title.
    await expect(journal.locator('.pl-source-list')).toHaveText('systemd-journald.service, cron.service, systemd-logind.service +1');
    await expect(journal.locator('.pl-source-list')).toHaveAttribute('title', /polkit\.service/);
    // No agent reported: the state says so, as a module row's does.
    await expect(journal.locator('.pl-state')).toHaveText(/Not sent|Waiting for hosts/);

    const folder = sources.locator('tr[data-pl-source-module="var-log"]');
    await expect(folder).toContainText('files');
    await expect(folder.locator('.pl-path')).toHaveText('/var/log');
    await expect(folder).toContainText('*.log');

    // The conventions name no module: the product's default module, named after the product, one cell over its rows.
    const defaults = sources.locator(`tr[data-pl-source-module="${productName}"]`);
    await expect(defaults).toHaveCount(2);
    await expect(defaults.first().locator('td.pl-source-module')).toHaveText(productName);
    await expect(defaults.nth(0)).toContainText('conventional folder');
    await expect(defaults.nth(0)).toContainText('HSM convention');
    await expect(defaults.nth(1)).toContainText('containers');

    // Read-only: no input, no Remove; nothing to save; no "no module folder" note.
    await expect(sources.locator('input, button')).toHaveCount(0);
    await expect(page.locator('#plModRows')).not.toContainText('No module folder yet');
    await expect(page.locator('#plModSaveBox')).toBeHidden();
  });

  test('Logs of a type: "State of" opens at the first product, whose sources are modules and kinds of the tree', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);

    const tree = page.locator('#plKindModules');
    await expect(tree).not.toContainText('No module yet');
    const journal = tree.locator('> li[data-pl-source-module="journal"]');
    // A module of sources only carries the quiet "source" mark once, on its header.
    await expect(journal.locator('.pl-tree-module .pl-app-marker')).toHaveText('source');
    await expect(journal.locator('[data-pl-source-kind="system"] .pl-app-marker')).toHaveCount(0);
    await expect(tree.locator('> li[data-pl-source-module="var-log"] [data-pl-source-kind="files"]')).toBeVisible();
    await expect(tree.locator(`> li[data-pl-source-module="${productName}"] [data-pl-source-kind="conventional folder"]`)).toBeVisible();

    // The card of a source: read-only, what it reads, who set it, its state and where it is changed.
    await journal.getByRole('button', { name: 'system', exact: true }).click();
    await expect(journal.locator('[data-pl-source-kind="system"]')).toHaveClass(/pl-selected/);
    const card = page.locator('#plKindSource');
    await expect(card).toBeVisible();
    await expect(card.locator('h6')).toHaveText('journal / system');
    await expect(card).toContainText('Journal units');
    await expect(card).toContainText('On the server');
    await expect(card.locator('input, textarea, select, button')).toHaveCount(0);
    await expect(card.locator('[data-pl-source-advanced]')).toHaveAttribute('href', `/ProductLogs?tab=products&product=${productId}`);
    await expect(page.locator('#plKind')).toBeHidden();
    await expect(page.locator('#plKindDirty')).toBeHidden();
    // Save writes the type's tree, not a source: with nothing unsaved the card has no Save and no "Applied on".
    await expect(page.locator('#plKindSaveBar')).toBeHidden();
    await expect(card.locator('.form-control')).toHaveCount(0);

    // "+ Add module" is a quiet row that opens the name in place.
    await expect(page.locator('#plKindNewModule')).toBeHidden();
    await page.locator('#plKindAddModuleToggle').click();
    await expect(page.locator('#plKindNewModule')).toBeVisible();
    await page.locator('#plKindAddModuleCancel').click();
    await expect(page.locator('#plKindAddModuleToggle')).toBeVisible();
  });
});
