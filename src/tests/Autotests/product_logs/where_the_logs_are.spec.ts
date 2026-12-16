import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Page } from '@playwright/test';

// #2118, the owner's mockup v3 (2026-12-15), server 3.46.21: "Where the logs are". On "Logs of a product" a module shows
// its root folder (entered here) and its containers (entered here, else the type's default, greyed, with Change; an own
// entry with "Reset to default"), each with what the type reads there. On "Logs of a type" a file category reads files
// under "<module folder>/", a container category "<module containers>", each with what that is on the product in
// "State of"; a module's first container category prefills its default container from the module's name.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: where the logs are', () => {
  const productName = uniqueName('Shop');
  const otherName = uniqueName('ShopB');
  const typeName = `shop-${Date.now().toString(36)}`;
  let productId = '';
  let otherId = '';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function write(page: Page, action: string, query: string, data: unknown): Promise<any> {
    const response = await page.request.post(`/ProductLogs/${action}?${query}`, { headers: { RequestVerificationToken: await token(page) }, data });
    expect(response.status(), `${action}: ${await response.text()}`).toBe(200);
    return response.json();
  }

  async function readType(page: Page): Promise<any> {
    return (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
  }

  async function readModules(page: Page): Promise<any> {
    return (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
  }

  async function openProduct(page: Page): Promise<void> {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);
    await expect(page.locator('#plModProductType')).toHaveText(typeName);
  }

  async function openCategory(page: Page, module: string, kind: string): Promise<void> {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    // The type has two products: "State of" is the one these tests enter.
    await expect(page.locator(`#plKindStateOf option[value="${productId}"]`)).toHaveCount(1);
    await page.locator('#plKindStateOf').selectOption(productId);
    await expect(page.locator('#plKindStateOf')).toHaveValue(productId);
    await page.locator(`#plKindModules > li[data-pl-module="${module}"] [data-pl-kind="${kind}"]`).getByRole('button', { name: kind, exact: true }).click();
    await expect(page.locator('#plKindTitle')).toHaveText(`${module} / ${kind}`);
  }

  async function save(page: Page, button: string, action: string): Promise<any> {
    const sent = page.waitForRequest(r => r.url().includes(`/ProductLogs/${action}`));
    const answered = page.waitForResponse(r => r.url().includes(`/ProductLogs/${action}`));
    await page.locator(button).click();
    const body = (await sent).postDataJSON();
    expect((await answered).status()).toBe(200);
    return body;
  }

  const row = (page: Page, module: string) => page.locator(`#plModRows tr[data-pl-module-row="${module}"]`);

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await page.goto('/ProductLogs?tab=kinds');
      // Both products have the type: it is deleted only when no product does.
      for (const id of [productId, otherId].filter(id => id !== ''))
        await write(page, 'SetProductType', `productId=${id}`, { productType: '' });

      const deleted = await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(typeName)}`, { headers: { RequestVerificationToken: await token(page) } });
      expect(deleted.ok(), await deleted.text()).toBe(true);
      await cleanup.product(page, productName);
      await cleanup.product(page, otherName);
    } finally {
      await page.close();
    }
  });

  test('A product of a type with file categories, container categories and a default container', async ({ adminPage: page }) => {
    for (const name of [productName, otherName]) {
      await page.getByRole('link', { name: 'Products' }).click();
      await page.getByRole('link', { name: 'Add product' }).click();
      await page.getByRole('textbox', { name: 'New product name' }).fill(name);
      await page.getByRole('button', { name: 'Add' }).click();
      await expect(page.getByRole('link', { name, exact: true })).toBeVisible();
    }

    await page.goto('/ProductLogs?tab=kinds');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;
    otherId = products.find(p => p.productName === otherName)!.productId;

    const type = await write(page, 'CreateProductType', '', { name: typeName, description: 'Where the logs are' });
    await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
      modules: [
        { name: 'api', kinds: [{ name: 'requests', mask: 'requests-*.log', parsing: null }, { name: 'errors', mask: 'errors-*.log', parsing: null }] },
        // A file-only module, its mask written with a Windows separator.
        { name: 'web', kinds: [{ name: 'pages', mask: 'pages\\*.log', parsing: null }] },
        { name: 'worker', kinds: [{ name: 'app', mask: null, parsing: 'worker-lines', readsFrom: 'container' }] },
        { name: 'db', kinds: [{ name: 'app', mask: null, parsing: null, readsFrom: 'container' }], defaultContainer: { name: 'shop-db' } },
      ],
      parsings: [{ name: 'worker-lines', startPattern: '^\\d{4}-', vrl: null }],
      expectedRevision: type.revision,
    });
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });
    await write(page, 'SetProductType', `productId=${otherId}`, { productType: typeName });
  });

  test('Logs of a type: a file category reads under "<module folder>/", the tree says what each category reads', async ({ adminPage: page }) => {
    await openCategory(page, 'api', 'requests');

    const tree = page.locator('#plKindModules');
    await expect(tree.locator('li[data-pl-module="api"] [data-pl-kind="requests"] [data-pl-reads]')).toHaveText('· files');
    await expect(tree.locator('li[data-pl-module="worker"] [data-pl-kind="app"] [data-pl-reads]')).toHaveText('· container');

    await expect(page.locator('#plKindReadsFrom')).toHaveValue('files');
    await expect(page.locator('#plKindFilesBox .pl-prefix-chip')).toHaveText('<module folder>/');
    await expect(page.locator('#plKindMask')).toHaveValue('requests-*.log');
    await expect(page.locator('#plKindContainersBox')).toBeHidden();
    // api reads no container: no default container on its cards.
    await expect(page.locator('#plKindDefaults')).toBeHidden();
    // The product has no folder for api yet.
    await expect(page.locator('#plKindFilesOn [data-pl-no-folder]')).toHaveText(`${productName} has no folder for this module`);
  });

  test('Logs of a type: a module\'s first container category prefills its default container from the module\'s name', async ({ adminPage: page }) => {
    await openCategory(page, 'api', 'requests');

    await page.locator('#plKindModules > li[data-pl-module="api"]').getByRole('button', { name: '+ category' }).click();
    await page.locator('#plKindName').fill('app');
    await page.locator('#plKindReadsFrom').selectOption('container');

    await expect(page.locator('#plKindContainersBox')).toBeVisible();
    await expect(page.locator('#plKindContainersBox .pl-prefix-chip')).toHaveText('<module containers>');
    await expect(page.locator('#plKindFilesBox')).toBeHidden();
    await expect(page.locator('#plKindDefaults')).toBeVisible();
    await expect(page.locator('#plKindDefaultsHead')).toHaveText('Module api: where its logs are, by default');
    await expect(page.locator('#plKindDefaultName')).toHaveValue('api');
    await expect(page.locator('#plKindDefaultMatch')).toHaveValue('exact');
    await expect(page.locator('#plKindDefaultPrefilled')).toBeVisible();
    await expect(page.locator('#plKindModules li[data-pl-module="api"] [data-pl-kind="app"] [data-pl-reads]')).toHaveText('· container');

    // The administrator edits it.
    await page.locator('#plKindDefaultName').fill('shop-api');
    await expect(page.locator('#plKindDefaultPrefilled')).toBeHidden();
    const body = await save(page, '#plKindSave', 'SetProductTypeModules');
    expect(body.modules.find((m: { name: string }) => m.name === 'api').defaultContainer).toEqual({ name: 'shop-api', prefix: false });
    // A module without a container category sends no default at all (not even {}, which would clear one).
    expect(body.modules.find((m: { name: string }) => m.name === 'web')).not.toHaveProperty('defaultContainer');
    expect(body.modules.find((m: { name: string }) => m.name === 'api').kinds.map((k: { name: string; mask: string | null; readsFrom: string }) => [k.name, k.mask, k.readsFrom]))
      .toEqual([['requests', 'requests-*.log', 'files'], ['errors', 'errors-*.log', 'files'], ['app', null, 'container']]);

    const type = await readType(page);
    const api = type.modules.find((m: { name: string }) => m.name === 'api');
    expect([api.defaultContainer.name, api.defaultContainer.prefix]).toEqual(['shop-api', false]);
    expect(type.modules.find((m: { name: string }) => m.name === 'worker').defaultContainer ?? null).toBeNull();
    expect(type.modules.find((m: { name: string }) => m.name === 'db').defaultContainer.name).toBe('shop-db');
  });

  test('Logs of a type: clearing the default container\'s name removes it ({}), and a name sets it again', async ({ adminPage: page }) => {
    await openCategory(page, 'db', 'app');
    await expect(page.locator('#plKindDefaultName')).toHaveValue('shop-db');
    await expect(page.locator('#plKindDefaultPrefilled')).toBeHidden();
    // The product lists none of its own: it reads the default.
    await expect(page.locator('#plKindContainersOn [data-pl-container-chip="shop-db"]')).toBeVisible();
    await expect(page.locator('#plKindContainersOn')).toContainText('default from type');

    await page.locator('#plKindDefaultName').fill('');
    let body = await save(page, '#plKindSave', 'SetProductTypeModules');
    expect(body.modules.find((m: { name: string }) => m.name === 'db').defaultContainer).toEqual({});
    expect((await readType(page)).modules.find((m: { name: string }) => m.name === 'db').defaultContainer ?? null).toBeNull();

    // Save reads the type again and closes the card: open the category again.
    await page.locator('#plKindModules > li[data-pl-module="db"] [data-pl-kind="app"]').getByRole('button', { name: 'app', exact: true }).click();
    await expect(page.locator('#plKindDefaultName')).toHaveValue('');
    await expect(page.locator('#plKindContainersOn [data-pl-no-containers]')).toHaveText(`${productName} lists no containers for this module`);

    await page.locator('#plKindDefaultName').fill('shop-db');
    body = await save(page, '#plKindSave', 'SetProductTypeModules');
    expect(body.modules.find((m: { name: string }) => m.name === 'db').defaultContainer).toEqual({ name: 'shop-db', prefix: false });
    expect((await readType(page)).modules.find((m: { name: string }) => m.name === 'db').defaultContainer.name).toBe('shop-db');
  });

  test('Logs of a product: "Where the logs are" holds a root folder and containers; the type\'s default is greyed', async ({ adminPage: page }) => {
    await openProduct(page);

    // The column of v3; the Set by column is gone (the mark sits on each kind).
    await expect(page.locator('table:has(#plModRows) thead th')).toHaveText(['Module', 'Where the logs are', 'State', 'Actions']);
    await expect(page.locator('#plModEffectiveRule')).toHaveText("A host reads the product's own entry if there is one, otherwise the type's default.");

    // api: no root folder yet, reported or entered: said so, with Change and no empty input (each file category under it),
    // and its container from the type's default.
    const api = row(page, 'api');
    await expect(api.locator('[data-pl-root-folder="none"]')).toContainText('The module has not reported its folder yet');
    await expect(api.locator('[data-pl-root-folder] input')).toHaveCount(0);
    await expect(api.locator('button[data-pl-change-folder]')).toHaveText('Change');
    await expect(api.locator('[data-pl-root-folder] .pl-where-reads')).toContainText('<root folder>/requests-*.log');
    const apiContainers = api.locator('[data-pl-containers]');
    await expect(apiContainers).toHaveAttribute('data-pl-containers', 'type');
    await expect(apiContainers.locator('.pl-src-default')).toHaveText(`Default from type ${typeName}`);
    await expect(apiContainers.locator('input')).toHaveValue('shop-api');
    await expect(apiContainers.locator('input')).toHaveJSProperty('readOnly', true);
    await expect(apiContainers.locator('select')).toBeDisabled();
    await expect(apiContainers.locator('button[data-pl-change-default]')).toHaveText('Change');
    await expect(apiContainers.locator('.pl-where-reads')).toContainText('app');
    await expect(apiContainers.locator('.pl-where-reads')).toContainText('reads this container');

    // worker: no default, nothing listed, so its container category reads nothing.
    const worker = row(page, 'worker').locator('[data-pl-containers]');
    await expect(worker).toHaveAttribute('data-pl-containers', 'none');
    await expect(worker).toContainText('none listed');
    await expect(worker.locator('.pl-where-reads')).toContainText('reads nothing: no containers listed and no default');
    await expect(worker.locator('.pl-where-reads')).not.toContainText('reads this container');

    // Each kind's state comes from the server.
    const modules = await readModules(page);
    const apiState = modules.containerModules.find((c: { module: string }) => c.module === 'api');
    expect([apiState.setBy, apiState.default.name]).toEqual(['type', 'shop-api']);
    await expect(api.locator(`[data-pl-state-of="containers"] .pl-state-${apiState.state}`)).toHaveCount(1);
  });

  test('Logs of a product: a root folder shows each file category\'s full path; containers are entered exact or by prefix', async ({ adminPage: page }) => {
    await openProduct(page);

    const api = row(page, 'api');
    await expect(api.locator('[data-pl-state-of="folder"]')).toContainText('No root folder');
    await api.locator('button[data-pl-change-folder]').click();
    // Opened empty: nothing to save until a folder is typed.
    await expect(api.getByLabel('Root folder of api')).toBeFocused();
    await expect(page.locator('#plModDirty')).toBeHidden();
    await api.getByLabel('Root folder of api').fill('/srv/shop/api');
    // The state follows the edit: the old one is not left beside the new value.
    await expect(api.locator('[data-pl-state-of="folder"]')).toContainText('Not saved');
    await expect(api.locator('[data-pl-state-of="folder"]')).not.toContainText('No root folder');
    const reads = api.locator('[data-pl-root-folder] .pl-where-reads');
    await expect(reads.locator('[data-pl-path]')).toHaveCount(2);
    await expect(reads.locator('[data-pl-path]').nth(0)).toHaveAttribute('data-pl-path', '/srv/shop/api/requests-*.log');
    await expect(reads.locator('[data-pl-path]').nth(1)).toHaveAttribute('data-pl-path', '/srv/shop/api/errors-*.log');
    await expect(reads.locator('.pl-path-mask').nth(0)).toHaveText('requests-*.log');
    await expect(api.locator('[data-pl-root-folder] .pl-src-here')).toHaveText('Entered here');

    const worker = row(page, 'worker');
    await worker.locator('button[data-pl-add-container]').click();
    await worker.getByLabel('Container of worker').fill('shop-worker-');
    await worker.getByLabel('How the name matches').selectOption({ label: 'Names starting with' });
    await expect(worker.locator('.pl-where-reads')).toContainText('reads these containers');
    await expect(worker.locator('[data-pl-state-of="containers"]')).toContainText('Not saved');

    // A mask written with '\' joins a Linux folder with '/', as the server composes it.
    await row(page, 'web').locator('button[data-pl-change-folder]').click();
    await row(page, 'web').getByLabel('Root folder of web').fill('/srv/shop/web');
    await expect(row(page, 'web').locator('[data-pl-root-folder] [data-pl-path]')).toHaveAttribute('data-pl-path', '/srv/shop/web/pages/*.log');
    await row(page, 'web').getByLabel('Root folder of web').fill('');

    const body = await save(page, '#plModSave', 'SetProductModules');
    expect(body.modules).toEqual([{ module: 'api', folder: '/srv/shop/api' }]);
    expect(body.containers).toEqual([{ module: 'worker', name: 'shop-worker-', prefix: true }]);
    await expect(page.locator('#plModDirty')).toBeHidden();

    // Read again: entered here, as saved.
    await expect(row(page, 'api').locator('[data-pl-root-folder] input')).toHaveValue('/srv/shop/api');
    const saved = row(page, 'worker').locator('[data-pl-containers]');
    await expect(saved).toHaveAttribute('data-pl-containers', 'product');
    await expect(saved.locator('.pl-src-here')).toHaveText('Entered here');
    await expect(saved.getByLabel('Container of worker')).toHaveValue('shop-worker-');
    await expect(saved.getByLabel('How the name matches')).toHaveValue('prefix');
    // worker has no default: nothing to reset to.
    await expect(saved.locator('button[data-pl-reset-default]')).toHaveCount(0);

    const modules = await readModules(page);
    expect(modules.containers.map((c: { module: string; name: string; prefix: boolean }) => [c.module, c.name, c.prefix])).toEqual([['worker', 'shop-worker-', true]]);
  });

  test('Logs of a product: Change copies the default into an own entry; Reset to default removes the module\'s own entries', async ({ adminPage: page }) => {
    await openProduct(page);

    let db = row(page, 'db').locator('[data-pl-containers]');
    await expect(db).toHaveAttribute('data-pl-containers', 'type');
    await db.locator('button[data-pl-change-default]').click();

    db = row(page, 'db').locator('[data-pl-containers]');
    await expect(db).toHaveAttribute('data-pl-containers', 'product');
    await expect(db.locator('.pl-src-here')).toHaveText('Entered here');
    await expect(db.getByLabel('Container of db')).toHaveValue('shop-db');
    await expect(db.getByLabel('Container of db')).toHaveJSProperty('readOnly', false);
    await expect(db.locator('button[data-pl-reset-default]')).toHaveText('Reset to default (shop-db)');

    await db.getByLabel('Container of db').fill('shop-db-main');
    let body = await save(page, '#plModSave', 'SetProductModules');
    expect(body.containers).toEqual([{ module: 'worker', name: 'shop-worker-', prefix: true }, { module: 'db', name: 'shop-db-main', prefix: false }]);
    let modules = await readModules(page);
    expect(modules.containerModules.find((c: { module: string }) => c.module === 'db').setBy).toBe('product');

    db = row(page, 'db').locator('[data-pl-containers]');
    await expect(db.getByLabel('Container of db')).toHaveValue('shop-db-main');
    await db.locator('button[data-pl-reset-default]').click();
    db = row(page, 'db').locator('[data-pl-containers]');
    await expect(db).toHaveAttribute('data-pl-containers', 'type');
    await expect(db.locator('input')).toHaveValue('shop-db');
    await expect(row(page, 'db').locator('[data-pl-state-of="containers"]')).toHaveText('Not saved');

    body = await save(page, '#plModSave', 'SetProductModules');
    expect(body.containers).toEqual([{ module: 'worker', name: 'shop-worker-', prefix: true }]);
    modules = await readModules(page);
    const state = modules.containerModules.find((c: { module: string }) => c.module === 'db');
    expect([state.setBy, state.containers.map((c: { name: string }) => c.name)]).toEqual(['type', ['shop-db']]);
  });

  test('Logs of a product: a refused container name is marked on its field', async ({ adminPage: page }) => {
    await openProduct(page);

    const worker = row(page, 'worker');
    await worker.getByLabel('Container of worker').fill('bad name!');
    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductModules'));
    await page.locator('#plModSave').click();
    expect((await answered).status()).toBe(422);
    await expect(worker.getByLabel('Container of worker')).toHaveClass(/is-invalid/);
    await expect(page.locator('#plModDirty')).toBeVisible();
  });

  test('Logs of a product: a module only the product has gets a root folder; the type has no category for it', async ({ adminPage: page }) => {
    await openProduct(page);

    await page.locator('#plModAdd').click();
    const added = page.locator('#plModRows tr[data-pl-module-row=""]');
    await added.getByLabel('Module', { exact: true }).fill('backup');
    await added.getByLabel('Root folder of the module').fill('/var/log/shop/backup');
    await expect(added.locator('.pl-where-reads')).toContainText('The type has no file category for backup');

    const body = await save(page, '#plModSave', 'SetProductModules');
    expect(body.modules).toEqual([{ module: 'api', folder: '/srv/shop/api' }, { module: 'backup', folder: '/var/log/shop/backup' }]);
    const backup = row(page, 'backup');
    await expect(backup.locator('[data-pl-root-folder] input')).toHaveValue('/var/log/shop/backup');
    await expect(backup.locator('[data-pl-root-folder] .pl-src-here')).toHaveText('Entered here');
  });

  test('Logs of a type: "On <product>" names the full path under the product\'s root folder and the containers it reads', async ({ adminPage: page }) => {
    await openCategory(page, 'api', 'errors');
    const path = page.locator('#plKindFilesOn [data-pl-path]');
    await expect(path).toHaveAttribute('data-pl-path', '/srv/shop/api/errors-*.log');
    await expect(page.locator('#plKindFilesOn')).toContainText(`entered on ${productName}`);

    // The mask follows as it is typed.
    await page.locator('#plKindMask').fill('errors-*.json.log');
    await expect(path).toHaveAttribute('data-pl-path', '/srv/shop/api/errors-*.json.log');

    await page.locator('#plKindModules > li[data-pl-module="worker"] [data-pl-kind="app"]').getByRole('button', { name: 'app', exact: true }).click();
    await expect(page.locator('#plKindContainersOn [data-pl-container-chip="shop-worker-"]')).toContainText('names starting with');
    await expect(page.locator('#plKindContainersOn')).toContainText(`entered on ${productName}`);

    await page.locator('#plKindModules > li[data-pl-module="api"] [data-pl-kind="app"]').getByRole('button', { name: 'app', exact: true }).click();
    await expect(page.locator('#plKindContainersOn [data-pl-container-chip="shop-api"]')).toBeVisible();
    await expect(page.locator('#plKindContainersOn')).toContainText('default from type');
  });

  // Codex review of the pages: switching products while the next one loads must not let the open draft be saved to it.
  test('Logs of a product: a Save while another product loads writes nothing to that product', async ({ adminPage: page }) => {
    await openProduct(page);
    await row(page, 'api').getByLabel('Root folder of api').fill('/srv/shop/api-draft');
    await expect(page.locator('#plModSave')).toBeVisible();

    const writes: string[] = [];
    page.on('request', r => { if (r.url().includes('/ProductLogs/SetProductModules')) writes.push(r.url()); });
    let release!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === otherId, async route => {
      await held;
      await route.continue();
    });

    await page.locator('#plModProductSelect').selectOption(otherId);
    // The click a hurried administrator makes while the other product loads.
    await page.locator('#plModSave').dispatchEvent('click');
    await page.waitForTimeout(500);
    release();
    await expect(page.locator('#plModProductName')).toHaveText(otherName);

    expect(writes).toEqual([]);
    const other = await (await page.request.get(`/ProductLogs/ProductModules?productId=${otherId}`)).json();
    expect(other.modules.filter((m: { origin: string }) => m.origin !== 'collector')).toEqual([]);
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // Codex review, finding 1: A, then B, then A again. The first answer of A comes last: it is of an older selection, and
  // must not replace the table drawn since, nor the edits made in it.
  test('Logs of a product: a late answer of an earlier selection of the same product does not drop the edits', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    let release!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    let reads = 0;
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === productId, async route => {
      if (++reads === 1)
        await held;

      await route.continue();
    });

    await page.locator('#plModProductSelect').selectOption(productId);
    await page.locator('#plModProductSelect').selectOption(otherId);
    await expect(page.locator('#plModProductName')).toHaveText(otherName);
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);
    await row(page, 'api').getByLabel('Root folder of api').fill('/srv/shop/api-draft');

    // The late answer, then the type it makes the page read: the page is through with it once that is answered.
    const type = page.waitForResponse(r => r.url().includes('/ProductLogs/ProductType?'));
    release();
    await (await type).finished();
    await page.waitForLoadState('networkidle');

    await expect(row(page, 'api').getByLabel('Root folder of api')).toHaveValue('/srv/shop/api-draft');
    await expect(page.locator('#plModDirty')).toBeVisible();
    expect(reads).toBe(2);
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // Finding 1 too: the reload of A fails. The table left is gone, so a Save must not write an empty one over A's.
  test('Logs of a product: after a failed read of the product, Save writes nothing', async ({ adminPage: page }) => {
    await openProduct(page);
    const before = await readModules(page);
    await row(page, 'api').getByLabel('Root folder of api').fill('/srv/shop/api-draft');
    await page.locator('#plModProductSelect').selectOption(otherId);
    await expect(page.locator('#plModProductName')).toHaveText(otherName);

    const writes: string[] = [];
    page.on('request', r => { if (r.url().includes('/ProductLogs/SetProductModules')) writes.push(r.url()); });
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === productId,
      route => route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ message: 'the row cannot be read' }) }));
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModSummary')).toContainText('the row cannot be read');

    await expect(page.locator('#plModAdd')).toBeDisabled();
    await page.locator('#plModSave').dispatchEvent('click');
    await page.waitForLoadState('networkidle');
    expect(writes).toEqual([]);
    await page.unrouteAll({ behavior: 'ignoreErrors' });
    expect((await readModules(page)).revision).toBe(before.revision);
  });

  // Finding 2: what is typed while a product loads would be lost with its answer, so nothing can be.
  test('Logs of a product: the table takes no edits while a product loads', async ({ adminPage: page }) => {
    await openProduct(page);
    let release!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === otherId, async route => {
      await held;
      await route.continue();
    });

    await page.locator('#plModProductSelect').selectOption(otherId);
    const card = page.locator('.card', { has: page.locator('#plModRows') }).last();
    await expect(card).toHaveAttribute('inert', '');
    await expect(page.locator('#plModAdd')).toBeDisabled();
    await page.locator('#plModAdd').dispatchEvent('click');
    await expect(page.locator('#plModDirty')).toBeHidden();
    await expect(page.locator('#plModRows').getByLabel('Module', { exact: true })).toHaveCount(0);

    release();
    await expect(page.locator('#plModProductName')).toHaveText(otherName);
    await expect(card).not.toHaveAttribute('inert', '');
    await expect(page.locator('#plModAdd')).toBeEnabled();
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // Finding 8: a Windows folder may end with either separator.
  test('Logs of a product: a Windows folder with a trailing separator is joined with one', async ({ adminPage: page }) => {
    await openProduct(page);
    await row(page, 'web').locator('button[data-pl-change-folder]').click();

    for (const [folder, path] of [['D:/Logs/', 'D:/Logs\\pages\\*.log'], ['D:\\Logs\\', 'D:\\Logs\\pages\\*.log'], ['D:\\Logs', 'D:\\Logs\\pages\\*.log']]) {
      await row(page, 'web').getByLabel('Root folder of web').fill(folder);
      await expect(row(page, 'web').locator('[data-pl-root-folder] [data-pl-path]')).toHaveAttribute('data-pl-path', path);
    }
  });

  test('Logs of a product: Advanced settings asks before it drops an unsaved table', async ({ adminPage: page }) => {
    await openProduct(page);
    await row(page, 'api').getByLabel('Root folder of api').fill('/srv/shop/api-draft');
    page.once('dialog', dialog => void dialog.dismiss());
    await page.locator('#plModAdvanced').click();
    await expect(row(page, 'api').getByLabel('Root folder of api')).toHaveValue('/srv/shop/api-draft');
  });

  test('Logs of a product: a folder error lands on the module sent, and a container-only module\'s name on its Module field', async ({ adminPage: page }) => {
    await openProduct(page);

    // api and backup are written; web (empty) is not, and must not take backup's error key.
    await row(page, 'web').locator('button[data-pl-change-folder]').click();
    await row(page, 'backup').getByLabel('Root folder of backup').fill('relative/backup');
    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductModules'));
    await page.locator('#plModSave').click();
    expect((await answered).status()).toBe(422);
    await expect(row(page, 'backup').getByLabel('Root folder of backup')).toHaveClass(/is-invalid/);
    await expect(row(page, 'web').getByLabel('Root folder of web')).not.toHaveClass(/is-invalid/);

    // A module added with a container and no name: the container's module key lands on its Module field.
    await openProduct(page);
    await page.locator('#plModAdd').click();
    const added = page.locator('#plModRows tr[data-pl-module-row=""]');
    await added.locator('button[data-pl-add-container]').click();
    await added.getByLabel('Container of the module').fill('shop-extra');
    const refused = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductModules'));
    await page.locator('#plModSave').click();
    expect((await refused).status()).toBe(422);
    await expect(added.getByLabel('Module', { exact: true })).toHaveClass(/is-invalid/);
  });

  test('Logs of a product: a type that cannot be read is said so, not shown as a type without categories', async ({ adminPage: page }) => {
    await page.route(url => url.pathname === '/ProductLogs/ProductType', route => route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ message: 'the type row cannot be read' }) }));
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);

    await expect(page.locator('#plModSummary')).toBeVisible();
    await expect(page.locator('#plModSummary')).toContainText(`The product type ${typeName} could not be read`);
    await expect(page.locator('#plModRows')).not.toContainText('The type has no file category');
    await expect(row(page, 'api').locator('[data-pl-root-folder] .pl-where-reads')).toContainText('could not be read');
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('Logs of a type: a refused default container of a module whose card is closed is said in the summary', async ({ adminPage: page }) => {
    await openCategory(page, 'db', 'app');
    // Hex digits only: it could also match container ids, so it is refused.
    await page.locator('#plKindDefaultName').fill('abcdef12');
    // web reads files only: its card has no default container.
    await page.locator('#plKindModules > li[data-pl-module="web"] [data-pl-kind="pages"]').getByRole('button', { name: 'pages', exact: true }).click();
    await expect(page.locator('#plKindDefaults')).toBeHidden();

    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    await page.locator('#plKindSave').click();
    expect((await answered).status()).toBe(422);
    await expect(page.locator('#plKindSummary')).toBeVisible();
    await expect(page.locator('#plKindSummary')).toContainText('defaultContainer');
  });

  test('Logs of a type: a container category says its parsing\'s start pattern is not applied to containers yet', async ({ adminPage: page }) => {
    await openCategory(page, 'worker', 'app');
    await expect(page.locator('#plKindStart')).toHaveValue('^\\d{4}-');
    await expect(page.locator('#plKindStartNote')).toBeVisible();
    await expect(page.locator('#plKindStartNote')).toContainText('not applied to containers yet');

    await page.locator('#plKindModules > li[data-pl-module="api"] [data-pl-kind="requests"]').getByRole('button', { name: 'requests', exact: true }).click();
    await expect(page.locator('#plKindStartNote')).toBeHidden();
  });

  // Finding 4: a module reports from several hosts; the tree shows the worst of them, whichever row comes first.
  test('Logs of a type: the tree shows the host that has a problem, not the first row\'s state', async ({ adminPage: page }) => {
    let bad = 'host-2';
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === productId, async route => {
      const response = await route.fetch();
      const answer = await response.json();
      answer.modules = [...answer.modules.filter((m: { module: string }) => m.module !== 'web'), ...['host-1', 'host-2'].map(host => {
        const state = host === bad ? 'problem' : 'read';
        const detail = host === bad ? `${host}: pages: not applied (disk full)` : null;
        return { module: 'web', origin: 'collector', folder: '/srv/web', host, declaredKinds: [], state, detail,
          kinds: [{ kind: 'pages', origin: 'type', readOnHost: null, sourceId: `module:web@${host}/pages`, componentId: 'x', skipped: null, state, detail,
            hosts: [{ host, state: host === bad ? 'not applied' : 'ok', detail: null }] }] };
      })];
      await route.fulfill({ response, json: answer });
    });

    for (const host of ['host-2', 'host-1']) {
      bad = host;
      await openCategory(page, 'web', 'pages');
      const state = page.locator('#plKindModules li[data-pl-module="web"] [data-pl-kind="pages"] [data-pl-kind-state]');
      await expect(state).toHaveAttribute('data-pl-kind-state', 'problem');
      await expect(state).toHaveText('1');
      await expect(state).toHaveAttribute('title', `1/2 hosts ok. ${host}: pages: not applied (disk full)`);
    }

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('Logs of a type: an every-host folder set aside by a named host\'s is not listed as read', async ({ adminPage: page }) => {
    // Two reports of web: one for every host, one from host-1. The server reads host-1's and sets the other aside.
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === productId, async route => {
      const response = await route.fetch();
      const answer = await response.json();
      const reported = { module: 'web', origin: 'collector', kinds: [], declaredKinds: [] };
      answer.modules = [...answer.modules.filter((m: { module: string }) => m.module !== 'web'),
        { ...reported, folder: '/srv/old/web', host: null, state: 'notSent', detail: 'Set aside: this module reports per host, so each host reads the folder it reported.' },
        { ...reported, folder: '/srv/new/web', host: 'host-1', state: 'waiting', detail: null }];
      await route.fulfill({ response, json: answer });
    });

    await openCategory(page, 'web', 'pages');
    const on = page.locator('#plKindFilesOn');
    await expect(on.locator('[data-pl-path]')).toHaveCount(1);
    await expect(on.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', '/srv/new/web/pages/*.log');
    await expect(on).toContainText('reported from host-1');
    await expect(on).not.toContainText('/srv/old/web');
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });
});
