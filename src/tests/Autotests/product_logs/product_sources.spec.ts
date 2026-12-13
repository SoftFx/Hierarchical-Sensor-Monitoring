import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Page } from '@playwright/test';

// #2118, owner 2026-12-13: what a product reads has one owner, its type when it has one. "Logs of a type" is the one
// editor: the type's sources (a journal source, a folder source) are categories of its tree, each edited in a card and
// saved with the type's revision. The conventions stay the product's: read-only under its default module, named after
// the product. "Logs of a product" only says where the module folders are: of the sources, the conventional folder row.
// A product of a type that still has sources of its own is told so on the type's tab, with "Move to the type".
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: the sources of a type on "Logs of a type"', () => {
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

  async function typeOf(page: Page): Promise<any> {
    return (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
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

  test('A product of a type whose type reads a journal source and a folder source is set up', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    await page.goto('/ProductLogs?tab=kinds');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;

    const type = await write(page, 'CreateProductType', '', { name: typeName, description: null });
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });
    await write(page, 'SetProductTypeSources', `name=${encodeURIComponent(typeName)}`, {
      sources: [
        { kind: 'journal', module: 'journal', logKind: 'system', units: ['systemd-journald.service', 'cron.service'], enabled: true },
        { kind: 'folder', module: 'var-log', logKind: 'files', path: '/var/log', include: ['*.log'], enabled: true },
      ],
      expectedRevision: type.revision,
    });
  });

  test('Logs of a product: module folders only, the conventional folder the one source row', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);

    const sources = page.locator('#plModSourceRows');
    await expect(sources.locator('tr[data-pl-source]')).toHaveCount(1);
    const root = sources.locator('tr[data-pl-source="convention:root"]');
    await expect(root.locator('td.pl-source-module')).toHaveText(productName);
    await expect(root).toContainText('conventional folder');
    await expect(root).toContainText('HSM convention');
    // The type's sources and the containers convention are on "Logs of a type".
    await expect(sources).not.toContainText('journal');
    await expect(sources).not.toContainText('containers');
    await expect(sources.locator('input, button')).toHaveCount(0);
  });

  test('Logs of a type: the type\'s sources are categories of the tree, edited in a card and saved with the type', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);

    const tree = page.locator('#plKindModules');
    const journal = tree.locator('> li[data-pl-own-module="journal"]');
    await expect(journal.locator('.pl-tree-module .pl-app-marker')).toHaveText('source');
    await expect(journal.locator('[data-pl-own-kind="system"]')).toBeVisible();
    await expect(tree.locator('> li[data-pl-own-module="var-log"] [data-pl-own-kind="files"]')).toBeVisible();
    // The conventions are the product's: read-only, under its default module.
    await expect(tree.locator(`> li[data-pl-source-module="${productName}"] [data-pl-source-kind="conventional folder"]`)).toBeVisible();
    await expect(tree.locator(`> li[data-pl-source-module="${productName}"] [data-pl-source-kind="containers"]`)).toBeVisible();

    // The card of a type's source: its module, category, what it reads and the field by what it reads.
    await journal.getByRole('button', { name: 'system', exact: true }).click();
    await expect(journal.locator('[data-pl-own-kind="system"]')).toHaveClass(/pl-selected/);
    const card = page.locator('#plKindOwn');
    await expect(card).toBeVisible();
    await expect(card.locator('h6')).toHaveText('journal / system');
    await expect(card.getByLabel('Module')).toHaveValue('journal');
    await expect(card.getByLabel('Category (kind)')).toHaveValue('system');
    await expect(card).toContainText('Journal units');
    await expect(card).toContainText(`Product type ${typeName}`);
    // A saved category keeps what it reads: no kind select.
    await expect(card.locator('[data-pl-own-kind-select]')).toHaveCount(0);
    await expect(page.locator('#plKindSaveBar')).toBeVisible();
    await expect(page.locator('#plKindDirty')).toBeHidden();

    await card.getByLabel('Journal units').fill('systemd-journald.service, cron.service, ssh.service');
    await expect(page.locator('#plKindDirty')).toBeVisible();
    await page.locator('#plKindSave').click();
    await expect(page.locator('#plKindDirty')).toBeHidden();
    const saved = (await typeOf(page)).sources.find((s: any) => s.module === 'journal');
    expect(saved.units).toEqual(['systemd-journald.service', 'cron.service', 'ssh.service']);

    // A convention's card stays read-only.
    await tree.locator(`> li[data-pl-source-module="${productName}"]`).getByRole('button', { name: 'conventional folder', exact: true }).click();
    await expect(page.locator('#plKindSource')).toBeVisible();
    await expect(page.locator('#plKindSource').locator('input, textarea, select')).toHaveCount(0);
    await expect(page.locator('#plKindOwn')).toBeHidden();
  });

  test('Logs of a type: "Add source" makes a new category of the type, its kind chosen while it is new', async ({ adminPage: page }) => {
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(typeName)}`);
    await expect(page.locator('#plKindTypeSelect')).toHaveValue(typeName);
    await page.locator('#plKindAddSource').click();

    const card = page.locator('#plKindOwn');
    await expect(card.locator('[data-pl-own-kind-select]')).toBeVisible();
    await card.locator('[data-pl-own-kind-select]').selectOption('folder');
    await card.getByLabel('Module').fill('shop');
    await card.getByLabel('Category (kind)').fill('main');
    await card.getByLabel('Folder').fill('/opt/shop/logs');
    await card.getByLabel('Files to read').fill('*.log, Archives/*.zip');
    await expect(page.locator('#plKindModules > li[data-pl-own-module="shop"] [data-pl-own-kind="main"]')).toBeVisible();
    await page.locator('#plKindSave').click();
    await expect(page.locator('#plKindDirty')).toBeHidden();

    const shop = (await typeOf(page)).sources.find((s: any) => s.module === 'shop');
    expect(shop).toMatchObject({ kind: 'folder', logKind: 'main', path: '/opt/shop/logs', include: ['*.log', 'Archives/*.zip'] });
    expect(shop.id).toBeTruthy();

    // Removing it is saved the same way.
    await page.locator('#plKindModules > li[data-pl-own-module="shop"]').getByRole('button', { name: 'main', exact: true }).click();
    await page.locator('#plKindOwn [data-pl-own-remove]').click();
    await page.locator('#plKindSave').click();
    await expect(page.locator('#plKindDirty')).toBeHidden();
    expect((await typeOf(page)).sources.some((s: any) => s.module === 'shop')).toBe(false);
  });

  // Owner, 2026-12-13: the states are coloured as in the prototype, "Read" and "ok" green, a problem red, the rest muted.
  // A local server has no reporting host, so the Hosts answer is the server's with one host added that reads the journal
  // source and reports the folder source in error.
  test('States are coloured as in the prototype: ok green, a problem red', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    const type = await typeOf(page);
    const idOf = (module: string): string => type.sources.find((s: any) => s.module === module)!.id;
    const now = new Date().toISOString();

    await page.route(url => url.pathname === '/ProductLogs/Hosts', async route => {
      const response = await route.fetch();
      const hosts = await response.json();
      hosts.hosts = [{
        host: 'pl-colors-1', name: 'pl-colors-1', platform: 'linux', version: null, applied: true, current: true, problem: null, status: null, at: now,
        sources: [
          { componentId: 'src-journal', sourceId: idOf('journal'), state: 'ok', detail: null, at: now },
          { componentId: 'src-var-log', sourceId: idOf('var-log'), state: 'error', detail: 'the folder is not found', at: now },
        ],
      }];
      await route.fulfill({ response, json: hosts });
    });

    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);
    const tree = page.locator('#plKindModules');
    const ok = tree.locator('[data-pl-own-kind="system"] [data-pl-kind-state]');
    await expect(ok).toHaveText('ok');
    await expect(ok).toHaveClass(/\btext-success\b/);
    const count = tree.locator('[data-pl-own-kind="files"] [data-pl-kind-state]');
    await expect(count).toHaveText('1');
    await expect(count).toHaveClass(/\btext-danger\b/);

    await tree.locator('[data-pl-own-kind="system"]').getByRole('button', { name: 'system', exact: true }).click();
    const state = page.locator('#plKindOwn [data-pl-own-state] .pl-state');
    await expect(state).toHaveText('Read');
    await expect(state).toHaveClass(/\btext-success\b/);
    await page.setViewportSize({ width: 1300, height: 900 });
    await page.screenshot({ path: test.info().outputPath('type-tab-card.png'), fullPage: true });
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // A host that ships several products (#2118 part 6c): another product's agent applies this product's configuration and
  // says so in its own product's tree; this product's Hosts answer has the host as a shipping host and no state per source.
  test('A host that ships this product through another product\'s agent shows its sources as applied there', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    const type = await typeOf(page);
    const now = new Date().toISOString();

    await page.route(url => url.pathname === '/ProductLogs/Hosts', async route => {
      const response = await route.fetch();
      const hosts = await response.json();
      hosts.hosts = [];
      hosts.platforms = [{ platform: 'linux', state: 'composed', reason: null, version: '0123456789abcdef',
        sources: type.sources.map((s: any) => ({ sourceId: s.id, componentId: `src-${s.id}`, skipped: null })), deliveries: [] }];
      hosts.shippingHosts = [{ host: 'shared-host-1', state: 'applied', text: 'Applied by the agent of another product on this host.', lastReport: now, silent: false }];
      await route.fulfill({ response, json: hosts });
    });

    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    const state = page.locator('#plKindModules [data-pl-own-kind="system"] [data-pl-kind-state]');
    await expect(state).toHaveAttribute('data-pl-kind-state', 'applied');
    await expect(state).toHaveAttribute('title', /shared-host-1 by another product's agent/);

    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModHosts tr[data-pl-shipping-host="shared-host-1"]')).toContainText('Applied');
    await page.setViewportSize({ width: 1300, height: 900 });
    await page.screenshot({ path: test.info().outputPath('shared-host-product-tab.png'), fullPage: true });
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('A product of a type that still has sources of its own is told so, and "Move to the type" moves them under the same ids', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    const product = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    const written = await write(page, 'SetProductSources', `productId=${productId}`, {
      sources: [{ kind: 'journal', module: 'backup', logKind: 'jobs', units: ['backup.service'], enabled: true }],
      disabledTypeSourceIds: [],
      expectedRevision: product.revision,
    });
    const ownId = written.sources.find((s: any) => s.module === 'backup').id;

    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(typeName)}`);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);
    const notice = page.locator('#plKindMoveNotice');
    await expect(notice).toBeVisible();
    await expect(notice).toContainText('1 source of its own');
    await expect(notice).toContainText('backup / jobs');
    // Read until moved (the composition is unchanged): the notice says so.
    await expect(notice).toContainText(`Its hosts still read them; move them into the type ${typeName} to edit them here.`);
    // Not mixed into the type's categories.
    await expect(page.locator('#plKindModules [data-pl-own-module="backup"]')).toHaveCount(0);
    // No category chosen and nothing unsaved: no Save bar under "Choose a category in the tree".
    await expect(page.locator('#plKindEmpty')).toBeVisible();
    await expect(page.locator('#plKindSaveBar')).toBeHidden();
    await page.setViewportSize({ width: 1300, height: 900 });
    await page.screenshot({ path: test.info().outputPath('move-notice.png'), fullPage: true });

    await page.locator('#plKindMoveToType').click();
    await expect(notice).toBeHidden();
    await expect(page.locator('#plKindModules > li[data-pl-own-module="backup"] [data-pl-own-kind="jobs"]')).toBeVisible();
    const moved = (await typeOf(page)).sources.find((s: any) => s.module === 'backup');
    expect(moved.id).toBe(ownId);
    const after = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    expect(after.sources.filter((s: any) => !String(s.id).startsWith('convention:'))).toHaveLength(0);
  });
});

// A product without a type owns what it reads (owner, 2026-12-13): it is picked on "Logs of a type" under "Products
// without a type", and edited there the same way; "Make a type from this product" makes its categories a new type's.
test.describe('Product logs page: a product without a type on "Logs of a type"', () => {
  const productName = uniqueName('PlOwn');
  const typeName = `plown-${Date.now().toString(36)}`;
  let productId = '';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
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

  test('A product without a type with a journal source is set up', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    await page.goto('/ProductLogs?tab=kinds');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;
    const product = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    const response = await page.request.post(`/ProductLogs/SetProductSources?productId=${productId}`, {
      headers: { RequestVerificationToken: await token(page) },
      data: { sources: [{ kind: 'journal', module: 'journal', logKind: 'system', units: ['cron.service'], enabled: true }], disabledTypeSourceIds: [], expectedRevision: product.revision },
    });
    expect(response.status(), await response.text()).toBe(200);
  });

  test('It is edited on "Logs of a type" as its own categories, saved to the product', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    const option = page.locator('#plKindTypeSelect optgroup[data-pl-typeless] option', { hasText: productName });
    await expect(option).toHaveAttribute('value', `product:${productId}`);
    await page.locator('#plKindTypeSelect').selectOption(`product:${productId}`);

    await expect(page.locator('#plKindTypeBadge')).toHaveText('Product without a type');
    await expect(page.locator('#plKindProductBox')).toBeVisible();
    await expect(page.locator('#plKindProductBox')).toContainText('Parsing is set on a type');
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);
    await expect(page.locator('#plKindStateOf')).toBeDisabled();
    await expect(page.locator('#plKindAddModuleToggle')).toBeHidden();
    // A product without a type has its own categories: the type's placeholder for them is not drawn.
    await expect(page.locator('#plKindOnlyOnProduct')).toBeHidden();
    await expect(page.locator('#plKindSaveBar')).toBeHidden();

    const journal = page.locator('#plKindModules > li[data-pl-own-module="journal"]');
    await expect(journal.locator('.pl-tree-module .pl-app-marker')).toHaveText('on this product');
    await journal.getByRole('button', { name: 'system', exact: true }).click();
    const card = page.locator('#plKindOwn');
    await expect(card).toContainText(`This product (${productName})`);
    await expect(card.locator('[data-pl-parsing-on-type]')).toBeVisible();
    await card.getByLabel('Category (kind)').fill('jobs');
    await card.getByLabel('Journal units').fill('cron.service, anacron.service');
    await page.setViewportSize({ width: 1300, height: 900 });
    await page.screenshot({ path: test.info().outputPath('typeless-product.png'), fullPage: true });
    await page.locator('#plKindSave').click();
    await expect(page.locator('#plKindDirty')).toBeHidden();

    const product = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    const own = product.sources.find((s: any) => s.module === 'journal');
    expect(own).toMatchObject({ logKind: 'jobs', units: ['cron.service', 'anacron.service'] });
    await expect(page.locator('#plKindModules [data-pl-own-kind="jobs"]')).toBeVisible();
  });

  test('"Make a type from this product" makes its categories the new type\'s, under the same ids, still editable', async ({ adminPage: page }) => {
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(`product:${productId}`)}`);
    await expect(page.locator('#plKindTypeSelect')).toHaveValue(`product:${productId}`);
    const before = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    const ownId = before.sources.find((s: any) => s.module === 'journal').id;

    await page.locator('#plKindMakeTypeToggle').click();
    await page.locator('#plKindMakeTypeName').fill(typeName);
    await page.locator('#plKindMakeType').click();

    await expect(page.locator('#plKindTypeSelect')).toHaveValue(typeName);
    await expect(page.locator('#plKindProductBox')).toBeHidden();
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);
    const journal = page.locator('#plKindModules > li[data-pl-own-module="journal"]');
    await expect(journal.locator('.pl-tree-module .pl-app-marker')).toHaveText('source');
    await journal.getByRole('button', { name: 'jobs', exact: true }).click();
    await expect(page.locator('#plKindOwn').getByLabel('Journal units')).toHaveValue('cron.service, anacron.service');
    await expect(page.locator('#plKindMoveNotice')).toBeHidden();

    const type = await (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
    expect(type.sources.map((s: any) => s.id)).toEqual([ownId]);
    expect(type.productIds).toEqual([productId]);
  });
});
