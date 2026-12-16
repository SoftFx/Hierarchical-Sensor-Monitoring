import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Page } from '@playwright/test';

// #2118, mockup v3 (2026-12-15): the type's tree holds the type's modules and categories only. The product's conventions
// are not on it: the conventional folder is a row of "Logs of a product", the containers convention too but only when it
// names containers (without names it reads nothing). A type's sources outside its modules (old data) are not on the tree
// either: named under it and edited under "Advanced settings". A product of a type that still has sources of its own is
// told so on the type's tab, with "Move to the type". A product without a type keeps its own sources as its categories.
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
    // The type's sources are under Advanced settings; the containers convention names no container, so it reads nothing.
    await expect(sources).not.toContainText('journal');
    await expect(sources).not.toContainText('containers');
    await expect(sources.locator('input, button')).toHaveCount(0);
  });

  test('Logs of a product: the containers convention is a row only while it names containers', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    const product = await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json();
    const named = await write(page, 'SetProductSources', `productId=${productId}`, {
      sources: [{ id: 'convention:containers', kind: 'containers', origin: 'convention', includeNames: ['shop-legacy-'], enabled: true }],
      disabledTypeSourceIds: [],
      expectedRevision: product.revision,
    });

    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    const sources = page.locator('#plModSourceRows');
    await expect(sources.locator('tr[data-pl-source]')).toHaveCount(2);
    const containers = sources.locator('tr[data-pl-source="convention:containers"]');
    await expect(containers).toContainText('containers');
    await expect(containers).toContainText('shop-legacy-');
    // Not on the type's tree.
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(typeName)}`);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);
    await expect(page.locator('#plKindTree')).not.toContainText('shop-legacy-');

    // Without names it reads nothing again, and the row goes.
    await write(page, 'SetProductSources', `productId=${productId}`, { sources: [], disabledTypeSourceIds: [], expectedRevision: named.revision });
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModSourceRows tr[data-pl-source]')).toHaveCount(1);
    await expect(page.locator('#plModSourceRows tr[data-pl-source="convention:containers"]')).toHaveCount(0);
  });

  test('Logs of a type: no product group and no type sources on the tree; the sources outside modules are named and open under Advanced settings', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);

    const tree = page.locator('#plKindTree');
    await expect(page.locator('#plKindModules > li[data-pl-source-module], #plKindModules > li[data-pl-own-module], #plKindModules [data-pl-source-kind], #plKindModules [data-pl-own-kind]')).toHaveCount(0);
    await expect(tree).not.toContainText('conventional folder');
    await expect(tree).not.toContainText(productName);
    await expect(page.locator('#plKindModules')).toContainText('No module yet.');
    await expect(page.locator('#plKindAddSource')).toBeHidden();

    const outside = page.locator('#plKindOutsideModules');
    await expect(outside).toBeVisible();
    await expect(outside).toContainText('The type also reads 2 sources outside its modules (journal / system, var-log / files)');
    const link = outside.locator('[data-pl-outside-link]');
    await expect(link).toHaveAttribute('href', `/ProductLogs?tab=types&type=${encodeURIComponent(typeName)}&section=sources`);
    await expect(page.locator('#plKindSaveBar')).toBeHidden();

    // "State of" is the same with the group gone: the product's hosts still answer (no move notice: it has no own sources).
    await expect(page.locator('#plKindMoveNotice')).toBeHidden();

    // Both links to Advanced settings leave the page: with unsaved changes each asks first, and a "no" keeps them.
    await page.locator('#plKindAddModuleToggle').click();
    await page.locator('#plKindNewModule').fill('draft');
    await page.locator('#plKindNewModule').press('Enter');
    await expect(page.locator('#plKindModules > li[data-pl-module="draft"]')).toBeVisible();
    await expect(page.locator('#plKindDirty')).toBeVisible();

    for (const leave of [link, page.locator('#plKindAdvanced')]) {
      let asked = '';
      page.once('dialog', dialog => { asked = dialog.message(); void dialog.dismiss(); });
      await leave.click();
      await expect(page.locator('#plKindModules > li[data-pl-module="draft"]')).toBeVisible();
      expect(asked).toBe('The open type has unsaved changes. Leaving drops them. Go on?');
    }

    page.once('dialog', dialog => void dialog.accept());
    await link.click();
    await expect(page.locator('#plTypeSourcesCard')).toBeVisible();
    await expect(page).toHaveURL(/section=sources/);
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
    await expect(notice).toContainText(`Its hosts still read them; move them into the type ${typeName}, where they are edited under Advanced settings.`);
    // Not mixed into the type's categories.
    await expect(page.locator('#plKindModules [data-pl-own-module="backup"]')).toHaveCount(0);
    // No category chosen and nothing unsaved: no Save bar under "Choose a category in the tree".
    await expect(page.locator('#plKindEmpty')).toBeVisible();
    await expect(page.locator('#plKindSaveBar')).toBeHidden();
    await page.setViewportSize({ width: 1300, height: 900 });
    await page.screenshot({ path: test.info().outputPath('move-notice.png'), fullPage: true });

    await page.locator('#plKindMoveToType').click();
    await expect(notice).toBeHidden();
    // Moved among the type's sources outside its modules: named under the tree, not on it.
    await expect(page.locator('#plKindOutsideModules')).toContainText('3 sources outside its modules');
    await expect(page.locator('#plKindOutsideModules')).toContainText('backup / jobs');
    await expect(page.locator('#plKindModules [data-pl-own-module="backup"]')).toHaveCount(0);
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

  test('A product without a type with a journal source and a folder source is set up', async ({ adminPage: page }) => {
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
      data: {
        sources: [
          { kind: 'journal', module: 'journal', logKind: 'system', units: ['cron.service'], enabled: true },
          { kind: 'folder', module: 'var-log', logKind: 'files', path: '/var/log', include: ['*.log'], enabled: true },
        ],
        disabledTypeSourceIds: [],
        expectedRevision: product.revision,
      },
    });
    expect(response.status(), await response.text()).toBe(200);
  });

  async function sourcesOf(page: Page): Promise<any[]> {
    return (await (await page.request.get(`/ProductLogs/Product?productId=${productId}`)).json()).sources;
  }

  // Owner, 2026-12-13: the states are coloured as in the prototype, "Read" and "ok" green, a problem red, the rest muted.
  // A local server has no reporting host, so the Hosts answer is the server's with one host added that reads the journal
  // source and reports the folder source in error.
  test('States are coloured as in the prototype: ok green, a problem red', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    const sources = await sourcesOf(page);
    const idOf = (module: string): string => sources.find((s: any) => s.module === module)!.id;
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

    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(`product:${productId}`)}`);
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
    const sources = await sourcesOf(page);
    const now = new Date().toISOString();

    await page.route(url => url.pathname === '/ProductLogs/Hosts', async route => {
      const response = await route.fetch();
      const hosts = await response.json();
      hosts.hosts = [];
      hosts.platforms = [{ platform: 'linux', state: 'composed', reason: null, version: '0123456789abcdef',
        sources: sources.map((s: any) => ({ sourceId: s.id, componentId: `src-${s.id}`, skipped: null })), deliveries: [] }];
      hosts.shippingHosts = [{ host: 'shared-host-1', state: 'applied', text: 'Applied by the agent of another product on this host.', lastReport: now, silent: false }];
      await route.fulfill({ response, json: hosts });
    });

    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(`product:${productId}`)}`);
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

  // #2118, 2026-12-16: a product whose type and sources were removed, its old lines still in the store (their name makes
  // its logs "in use"), gets no configuration. A local server has no log store, so the Hosts answer is the one a server
  // with a store gives then (HostLogConfigurationServiceTests.CollectsLogs).
  test('A product whose collection nobody set up says that nothing is sent', async ({ adminPage: page }) => {
    const reason = "The collection of the product's logs is not set up: it has no product type, source, module folder or log name added by an administrator.";
    await page.route(url => url.pathname === '/ProductLogs/Hosts', async route => {
      const response = await route.fetch();
      const hosts = await response.json();
      hosts.hosts = [];
      hosts.shippingHosts = [];
      hosts.platforms = ['linux', 'windows'].map(platform => ({ platform, state: 'nothingToSend', reason, version: null, sources: [], deliveries: [] }));
      await route.fulfill({ response, json: hosts });
    });

    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    const root = page.locator('#plModSourceRows tr[data-pl-source="convention:root"]');
    await expect(root.locator('.pl-state')).toHaveText('Not sent');
    await expect(root.locator('.pl-state')).toHaveAttribute('title', reason);
    await expect(root).not.toContainText('Read');
    await expect(page.locator('.card', { has: page.locator('#plModHosts') }).last()).toContainText("No agent ships this product's logs yet.");
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // Codex review, finding 5: the card of a removed source keeps no hidden field to take the error of the source that has
  // its place in the list now.
  test('After a category is removed, the error of the remaining one is said, not put on a hidden field', async ({ adminPage: page }) => {
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(`product:${productId}`)}`);
    const pick = (kind: string) => page.locator(`#plKindModules [data-pl-own-kind="${kind}"]`).getByRole('button', { name: kind, exact: true }).click();
    await pick('files');
    await page.locator('#plKindOwn').getByLabel('Category (kind)').fill('bad name!');
    await pick('system');
    await page.locator('#plKindOwn [data-pl-own-remove]').click();

    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductSources'));
    await page.locator('#plKindSave').click();
    expect((await answered).status()).toBe(422);
    await expect(page.locator('#plKindSummary')).toBeVisible();
    await expect(page.locator('#plKindSummary')).toContainText('sources[0].logKind');
    await expect(page.locator('#plKindOwn [data-error-key]')).toHaveCount(0);
    expect(await sourcesOf(page)).toHaveLength(2);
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
    // A product without a type adds sources of its own; it has no type sources outside modules to name.
    await expect(page.locator('#plKindAddSource')).toBeVisible();
    await expect(page.locator('#plKindOutsideModules')).toBeHidden();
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

  test('"Make a type from this product" moves its categories to the new type under the same ids, outside its modules', async ({ adminPage: page }) => {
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
    // The type's sources outside its modules are named under the tree, not drawn on it (mockup v3).
    await expect(page.locator('#plKindModules [data-pl-own-module]')).toHaveCount(0);
    await expect(page.locator('#plKindOutsideModules')).toContainText('2 sources outside its modules (journal / jobs, var-log / files)');
    await expect(page.locator('#plKindAddSource')).toBeHidden();
    await expect(page.locator('#plKindMoveNotice')).toBeHidden();

    const type = await (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
    expect(type.sources.map((s: any) => s.id)).toEqual(before.sources.map((s: any) => s.id));
    expect(type.sources.map((s: any) => s.id)).toContain(ownId);
    expect(type.sources.find((s: any) => s.id === ownId).units).toEqual(['cron.service', 'anacron.service']);
    expect(type.productIds).toEqual([productId]);
  });
});
