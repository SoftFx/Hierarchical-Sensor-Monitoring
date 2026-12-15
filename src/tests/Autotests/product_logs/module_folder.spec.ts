import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { request as playwrightRequest, type Page } from '@playwright/test';

const baseURL = process.env.PLAYWRIGHT_TEST_BASE_URL || 'https://localhost:443';

// #2118 (owner, 2026-12-15): a module sets its root folder itself, through its collector, and an administrator may change
// it. "Logs of a product" shows the reported folder read-only with Change; after it, an input "Entered here" with Reset
// back to the module's folder; with neither, "The module has not reported its folder yet" with Change. One row per module.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: the root folder a module reports, Change and Reset', () => {
  const productName = uniqueName('ShopFolder');
  const typeName = `shop-folder-${Date.now().toString(36)}`;
  const host1 = `host-1-${Date.now().toString(36)}`;
  const host2 = `host-2-${Date.now().toString(36)}`;
  const entered = '/srv/shop/api';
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

  // What a collector with this computer name sends at its start.
  async function report(module: string, host: string, folder: string, kinds?: unknown[]): Promise<void> {
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: module, Folder: folder, ...(kinds ? { Kinds: kinds } : {}), Path: `${host}/${module}` }],
      });
      expect(response.status(), await response.text()).toBe(200);
      expect(await response.json()).toEqual({});
    } finally {
      await api.dispose();
    }
  }

  // The stored folder rows: the administrator's (no host) and the reported ones.
  async function folders(page: Page): Promise<[string, string, string | null, string][]> {
    const answer = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    return answer.modules.map((m: { module: string; origin: string; host: string | null; folder: string }) =>
      [m.module, m.origin === 'collector' ? 'reported' : 'entered', m.host, m.folder]);
  }

  async function openProduct(page: Page): Promise<void> {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);
  }

  async function save(page: Page): Promise<any> {
    const sent = page.waitForRequest(r => r.url().includes('/ProductLogs/SetProductModules'));
    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductModules'));
    await page.locator('#plModSave').click();
    const body = (await sent).postDataJSON();
    expect((await answered).status()).toBe(200);
    await expect(page.locator('#plModDirty')).toBeHidden();
    return body;
  }

  const row = (page: Page, module: string) => page.locator(`#plModRows tr[data-pl-module-row="${module}"]`);
  const rootFolder = (page: Page, module: string) => row(page, module).locator('[data-pl-root-folder]');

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

  test('A product whose modules report their folders', async ({ adminPage: page }) => {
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

    const type = await write(page, 'CreateProductType', '', { name: typeName, description: 'Root folders' });
    await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
      modules: [
        { name: 'api', kinds: [{ name: 'requests', mask: 'requests-*.log', parsing: null }, { name: 'app', mask: null, parsing: null, readsFrom: 'container' }],
          defaultContainer: { name: 'shop-api' } },
        { name: 'web', kinds: [{ name: 'pages', mask: 'pages-*.log', parsing: null }] },
        { name: 'jobs', kinds: [{ name: 'runs', mask: 'runs-*.log', parsing: null }] },
      ],
      parsings: [],
      expectedRevision: type.revision,
    });
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });

    await report('api', host1, '/var/log/shop/api');
    await report('web', host1, '/var/log/shop/web', [{ Name: 'timings', Mask: 'timings-*.csv' }]);
    await report('web', host2, '/data/logs/web');
    // A module the type does not name.
    await report('mailer', host1, '/var/log/shop/mailer');
  });

  test('One row per module: the reported folder, read-only with its host and Change, beside the containers', async ({ adminPage: page }) => {
    await openProduct(page);

    await expect(page.locator('#plModRows tr')).toHaveCount(4);
    await expect(row(page, 'api')).toHaveCount(1);
    const api = rootFolder(page, 'api');
    await expect(api).toHaveAttribute('data-pl-root-folder', 'reported');
    await expect(api.locator('.pl-src')).toHaveText('Reported by the module');
    await expect(api.locator('.pl-reported-host')).toHaveText(host1);
    await expect(api.locator('.pl-reported-path')).toHaveText('/var/log/shop/api');
    await expect(api.locator('input')).toHaveCount(0);
    await expect(api.locator('button[data-pl-change-folder]')).toHaveText('Change');
    await expect(api.locator('button[data-pl-reset-folder]')).toHaveCount(0);
    await expect(api.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', '/var/log/shop/api/requests-*.log');
    // The same row holds its containers, and one state cell says both.
    await expect(row(page, 'api').locator('[data-pl-containers] input')).toHaveValue('shop-api');
    await expect(row(page, 'api').locator('[data-pl-state-of="folder"]')).toHaveCount(1);
    await expect(row(page, 'api').locator('[data-pl-state-of="containers"]')).toHaveCount(1);

    // web: each host's own path, state and Remove.
    const web = rootFolder(page, 'web');
    await expect(web.locator('[data-pl-reported-host]')).toHaveCount(2);
    for (const [host, folder] of [[host1, '/var/log/shop/web'], [host2, '/data/logs/web']]) {
      const one = web.locator(`[data-pl-reported-host="${host}"]`);
      await expect(one.locator('.pl-reported-path')).toHaveText(folder);
      await expect(one.locator('[data-pl-path]').first()).toHaveAttribute('data-pl-path', `${folder}/pages-*.log`);
      await expect(one.getByRole('button', { name: 'Remove' })).toBeEnabled();
      await expect(row(page, 'web').locator('[data-pl-state-of="folder"]').filter({ hasText: host })).toHaveCount(1);
    }
    // The category web declared from the first host is read there alone.
    await expect(web.locator(`[data-pl-reported-host="${host1}"] [data-pl-declared-read="timings"] [data-pl-path]`))
      .toHaveAttribute('data-pl-path', '/var/log/shop/web/timings-*.csv');
    await expect(web.locator('[data-pl-declared-read]')).toHaveCount(1);

    // jobs: nothing reported, nothing entered: no empty input.
    const jobs = rootFolder(page, 'jobs');
    await expect(jobs).toHaveAttribute('data-pl-root-folder', 'none');
    await expect(jobs).toContainText('The module has not reported its folder yet');
    await expect(jobs.locator('input')).toHaveCount(0);
    await expect(jobs.locator('button[data-pl-change-folder]')).toBeVisible();

    // mailer: only its collector names it; its name is not typed here.
    await expect(row(page, 'mailer').getByLabel('Module', { exact: true })).toHaveCount(0);
    await expect(rootFolder(page, 'mailer')).toHaveAttribute('data-pl-root-folder', 'reported');
    await expect(page.locator('#plModDirty')).toBeHidden();
  });

  test('Change opens the reported path for editing, for every host; Reset before Save brings the reported one back', async ({ adminPage: page }) => {
    await openProduct(page);

    await rootFolder(page, 'api').locator('button[data-pl-change-folder]').click();
    const api = rootFolder(page, 'api');
    await expect(api).toHaveAttribute('data-pl-root-folder', 'product');
    await expect(api.getByLabel('Root folder of api')).toHaveValue('/var/log/shop/api');
    await expect(api.getByLabel('Root folder of api')).toBeFocused();
    await expect(api.locator('.pl-src')).toHaveText('Entered here');
    await expect(api).toContainText('Applies to every host of the product');
    await expect(row(page, 'api').locator('[data-pl-state-of="folder"]')).toContainText('Not saved');
    await expect(page.locator('#plModDirty')).toBeVisible();

    await api.locator('button[data-pl-reset-folder]').click();
    await expect(api).toHaveAttribute('data-pl-root-folder', 'reported');
    await expect(api.locator('.pl-reported-path')).toHaveText('/var/log/shop/api');
    await expect(row(page, 'api').locator('[data-pl-state-of="folder"]')).not.toContainText('Not saved');

    // Nothing is written for a module whose folder was reset.
    const body = await save(page);
    expect(body.modules).toEqual([]);
  });

  test('Save writes the entered folder beside the reported ones; Reset and Save remove it and read the reported ones again', async ({ adminPage: page }) => {
    await openProduct(page);
    const reported = await folders(page);
    expect(reported).toHaveLength(4);

    await rootFolder(page, 'api').locator('button[data-pl-change-folder]').click();
    await rootFolder(page, 'api').getByLabel('Root folder of api').fill(entered);
    // web reports from two hosts: one entered folder replaces both.
    await rootFolder(page, 'web').locator('button[data-pl-change-folder]').click();
    const timings = row(page, 'web').locator('[data-pl-declared-kind="timings"]');
    const timingsPath = rootFolder(page, 'web').locator('[data-pl-declared-read="timings"]');
    await rootFolder(page, 'web').getByLabel('Root folder of web').fill('/srv/shop/web');
    // The declared category follows the folder as it is typed; its state is not known before Save.
    await expect(timingsPath.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', '/srv/shop/web/timings-*.csv');
    await expect(timings.locator('.pl-state')).toHaveCount(0);
    let body = await save(page);
    expect(body.modules).toEqual([{ module: 'api', folder: entered }, { module: 'web', folder: '/srv/shop/web' }]);

    // Read again: entered here; the reported folders stay stored and shown, each with its Remove.
    await expect(page.locator('#plModRows tr')).toHaveCount(4);
    const api = rootFolder(page, 'api');
    await expect(api).toHaveAttribute('data-pl-root-folder', 'product');
    await expect(api.getByLabel('Root folder of api')).toHaveValue(entered);
    await expect(api.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', `${entered}/requests-*.log`);
    await expect(api.locator('[data-pl-reported-unused]')).toContainText('/var/log/shop/api');
    const web = rootFolder(page, 'web');
    await expect(web.locator('[data-pl-reported-unused] [data-pl-reported-host]')).toHaveCount(2);
    await expect(web.locator('[data-pl-reported-unused]').getByRole('button', { name: 'Remove' })).toHaveCount(2);
    // The folder entered here is read through the type's categories and the one the module declared, on its host alone.
    await expect(web.locator('.pl-where-reads').first().locator('[data-pl-path]')).toHaveCount(2);
    await expect(timingsPath.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', '/srv/shop/web/timings-*.csv');
    await expect(timingsPath).toContainText(`read on ${host1} only`);
    await expect(timings.locator('.pl-state')).toHaveCount(1);
    await expect(timings).not.toContainText('not read');
    const answer = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    const webRow = answer.modules.find((m: { module: string; origin: string }) => m.module === 'web' && m.origin === 'administrator');
    expect(webRow.kinds.map((k: { kind: string; origin: string; declaredFrom: string | null; sourceId: string }) => [k.kind, k.origin, k.declaredFrom, k.sourceId]))
      .toEqual([['pages', 'type', null, 'module:web/pages'], ['timings', 'application', host1, `module:web@${host1}/timings`]]);

    // Typed again and not saved: no state; the saved folder typed back: its state again.
    await web.getByLabel('Root folder of web').fill('/srv/shop/web2');
    await expect(timings.locator('.pl-state')).toHaveCount(0);
    await web.getByLabel('Root folder of web').fill('/srv/shop/web');
    await expect(timings.locator('.pl-state')).toHaveCount(1);
    expect((await folders(page)).filter(f => f[1] === 'reported')).toEqual(reported);
    expect((await folders(page)).filter(f => f[1] === 'entered').map(f => [f[0], f[3]])).toEqual([['api', entered], ['web', '/srv/shop/web']]);

    for (const module of ['api', 'web']) {
      await rootFolder(page, module).locator('button[data-pl-reset-folder]').click();
      await expect(rootFolder(page, module)).toHaveAttribute('data-pl-root-folder', 'reported');
      await expect(row(page, module).locator('[data-pl-state-of="folder"]')).toContainText('Not saved');
    }

    body = await save(page);
    expect(body.modules).toEqual([]);
    expect(await folders(page)).toEqual(reported);
    await expect(rootFolder(page, 'api').locator('.pl-reported-path')).toHaveText('/var/log/shop/api');
    await expect(row(page, 'web').locator('[data-pl-declared-kind="timings"] .pl-state')).toHaveCount(1);
  });

  test('Logs of a type: "State of" shows a declared category read in a folder entered on the product', async ({ adminPage: page }) => {
    const product = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    await page.goto('/ProductLogs?tab=modules');
    await write(page, 'SetProductModules', `productId=${productId}`, { modules: [{ module: 'web', folder: '/srv/shop/web' }], expectedRevision: product.revision });

    // The hosts report on the entered folder's row: one reads the declared category, so the tree counts it.
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === productId, async route => {
      const response = await route.fetch();
      const answer = await response.json();
      const kind = answer.modules.find((m: { module: string; origin: string }) => m.module === 'web' && m.origin === 'administrator')
        .kinds.find((k: { kind: string }) => k.kind === 'timings');
      kind.state = 'read';
      kind.hosts = [{ host: host1, state: 'ok', detail: null }];
      await route.fulfill({ response, json: answer });
    });
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    // Chosen twice in a row: the two reads of the product must not add up (one host, not two).
    await expect(page.locator(`#plKindStateOf option[value="${productId}"]`)).toHaveCount(1);
    await page.locator('#plKindStateOf').evaluate((select: HTMLSelectElement, id) => {
      select.value = id;
      select.dispatchEvent(new Event('change'));
      select.dispatchEvent(new Event('change'));
    }, productId);
    await page.waitForLoadState('networkidle');
    const inTree = page.locator('#plKindModules > li[data-pl-module="web"]').getByRole('button', { name: 'timings', exact: true });
    await expect(inTree).toBeVisible();
    await inTree.click();
    await expect(page.locator('[data-pl-declared-card="timings"] [data-pl-declared-where]')).toContainText(`${productName} (${host1})`);
    await expect(page.locator('[data-pl-declared-card="timings"] [data-pl-declared-hosts]')).toHaveText('1/1 hosts ok');
    await page.unrouteAll({ behavior: 'ignoreErrors' });

    await openProduct(page);
    await rootFolder(page, 'web').locator('button[data-pl-reset-folder]').click();
    await save(page);
  });

  test('Remove takes one host\'s reported folder away and keeps an unsaved table', async ({ adminPage: page }) => {
    await openProduct(page);

    await rootFolder(page, 'jobs').locator('button[data-pl-change-folder]').click();
    await rootFolder(page, 'jobs').getByLabel('Root folder of jobs').fill('/srv/shop/jobs');

    page.once('dialog', dialog => void dialog.accept());
    const removed = page.waitForResponse(r => r.url().includes('/ProductLogs/RemoveReportedModuleFolder'));
    await rootFolder(page, 'web').locator(`[data-pl-reported-host="${host2}"]`).getByRole('button', { name: 'Remove' }).click();
    expect((await removed).status()).toBe(200);
    await expect(rootFolder(page, 'web').locator('[data-pl-reported-host]')).toHaveCount(1);
    await expect(rootFolder(page, 'web').locator('.pl-reported-host')).toHaveText(host1);

    // The last report of a module only its collector names: its row goes with it.
    page.once('dialog', dialog => void dialog.accept());
    await rootFolder(page, 'mailer').getByRole('button', { name: 'Remove' }).click();
    await expect(row(page, 'mailer')).toHaveCount(0);

    // The unsaved folder is still there, and is saved.
    await expect(rootFolder(page, 'jobs').getByLabel('Root folder of jobs')).toHaveValue('/srv/shop/jobs');
    const body = await save(page);
    expect(body.modules).toEqual([{ module: 'jobs', folder: '/srv/shop/jobs' }]);

    // jobs reported nothing: Reset says so again.
    await rootFolder(page, 'jobs').locator('button[data-pl-reset-folder]').click();
    await expect(rootFolder(page, 'jobs')).toContainText('The module has not reported its folder yet');
    await save(page);
    expect((await folders(page)).map(f => [f[0], f[1]])).toEqual([['api', 'reported'], ['web', 'reported']]);
  });
});
