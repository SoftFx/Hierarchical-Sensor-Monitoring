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
    await expect(web.locator(`[data-pl-reported-host="${host1}"] [data-pl-declared-kind="timings"] [data-pl-path]`))
      .toHaveAttribute('data-pl-path', '/var/log/shop/web/timings-*.csv');
    await expect(web.locator('[data-pl-declared-kind]')).toHaveCount(1);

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

  test('Change opens the reported path for editing, for the hosts that report it; Reset before Save brings the reported one back', async ({ adminPage: page }) => {
    await openProduct(page);

    await rootFolder(page, 'api').locator('button[data-pl-change-folder]').click();
    const api = rootFolder(page, 'api');
    await expect(api).toHaveAttribute('data-pl-root-folder', 'product');
    await expect(api.getByLabel('Root folder of api')).toHaveValue('/var/log/shop/api');
    await expect(api.getByLabel('Root folder of api')).toBeFocused();
    await expect(api.locator('.pl-src')).toHaveText('Entered here');
    await expect(api.locator('[data-pl-read-on]')).toHaveText(`Read on ${host1}, which reports this module`);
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
    const timingsPath = rootFolder(page, 'web').locator('[data-pl-declared-kind="timings"]');
    await rootFolder(page, 'web').getByLabel('Root folder of web').fill('/srv/shop/web');
    // The declared category follows the folder as it is typed.
    await expect(timingsPath.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', '/srv/shop/web/timings-*.csv');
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
    // The folder entered here is read through the type's categories and the one the module declared, on its host alone. A
    // local server has no log store, so nothing is sent: the line does not say that the host reads it.
    await expect(web.locator('.pl-where-reads').first().locator('[data-pl-path]')).toHaveCount(2);
    await expect(timingsPath.locator('[data-pl-path]')).toHaveAttribute('data-pl-path', '/srv/shop/web/timings-*.csv');
    await expect(timingsPath).toContainText(`not sent to ${host1}`);
    await expect(timingsPath).not.toContainText('read on');
    // Once, under Root folder; the Module column holds the name only.
    await expect(row(page, 'web').locator('[data-pl-declared-kind="timings"]')).toHaveCount(1);
    await expect(row(page, 'web').locator('td.pl-where-module')).toHaveText('web');
    const answer = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    // The hosts that report the module read it, each under the ids of its report: no file is read a second time.
    await expect(web.locator('[data-pl-read-on]')).toHaveText(`Read on ${host1}, ${host2}, which report this module`);
    const webRow = answer.modules.find((m: { module: string; origin: string }) => m.module === 'web' && m.origin === 'administrator');
    expect(webRow.readOnHosts).toEqual([host1, host2]);
    expect(webRow.kinds.map((k: { kind: string; origin: string; readOnHost: string | null; sourceId: string }) => [k.kind, k.origin, k.readOnHost, k.sourceId]))
      .toEqual([['pages', 'type', host1, `module:web@${host1}/pages`], ['pages', 'type', host2, `module:web@${host2}/pages`], ['timings', 'application', host1, `module:web@${host1}/timings`]]);

    expect((await folders(page)).filter(f => f[1] === 'reported')).toEqual(reported);
    expect((await folders(page)).filter(f => f[1] === 'entered').map(f => [f[0], f[3]])).toEqual([['api', entered], ['web', '/srv/shop/web']]);

    // Reset asks nothing: the ids stay (a dialog would be dismissed here, and the folder would stay).
    for (const module of ['api', 'web']) {
      await rootFolder(page, module).locator('button[data-pl-reset-folder]').click();
      await expect(rootFolder(page, module)).toHaveAttribute('data-pl-root-folder', 'reported');
      await expect(row(page, module).locator('[data-pl-state-of="folder"]')).toContainText('Not saved');
    }

    body = await save(page);
    expect(body.modules).toEqual([]);
    expect(await folders(page)).toEqual(reported);
    await expect(rootFolder(page, 'api').locator('.pl-reported-path')).toHaveText('/var/log/shop/api');
  });

  // The answer of the server with the module web changed, as hosts with other states would give it.
  async function withWeb(page: Page, change: (rows: any[]) => any[]): Promise<void> {
    await page.route(url => url.pathname === '/ProductLogs/ProductModules' && url.searchParams.get('productId') === productId, async route => {
      const response = await route.fetch();
      const answer = await response.json();
      answer.modules = [...change(answer.modules.filter((m: { module: string }) => m.module === 'web')), ...answer.modules.filter((m: { module: string }) => m.module !== 'web')];
      await route.fulfill({ response, json: answer });
    });
  }

  const kindOf = (kind: string, origin: string, state: string, detail: string | null = null, readOnHost: string | null = null) =>
    ({ kind, origin, readOnHost, sourceId: `module:web/${kind}`, componentId: null, skipped: null, hosts: [], state, detail });
  const declaredAs = (name: string, more: object = {}) => ({ name, mask: `${name}-*.log`, startPattern: null, vrl: null, overriddenByType: false, switchedOffByType: false, ...more });

  test('A category says its own state only where it differs from the State cell, and why it is not read', async ({ adminPage: page }) => {
    const denied = `${host1}: timings: not applied ('/var/log/shop/web' is not under readRoots)`;
    const cut = (name: string) => `${name}: not sent, the product has more than 100 module sources (one per module folder and kind).`;

    await withWeb(page, rows => rows.map(r => r.host === host1
      ? { ...r, state: 'notAllowed', detail: denied,
        declaredKinds: [declaredAs('timings'), declaredAs('audit'), declaredAs('late'), declaredAs('pages', { overriddenByType: true }), declaredAs('debug', { switchedOffByType: true })],
        kinds: [kindOf('pages', 'type', 'read'), kindOf('timings', 'application', 'notAllowed', denied), kindOf('audit', 'application', 'read'), kindOf('late', 'application', 'notSent', cut('late'))] }
      // Two categories past the cap: the State cell gives the reason of the first one only.
      : { ...r, state: 'notSent', detail: cut('first'), declaredKinds: [declaredAs('first'), declaredAs('second')],
        kinds: [kindOf('pages', 'type', 'read'), kindOf('first', 'application', 'notSent', cut('first')), kindOf('second', 'application', 'notSent', cut('second'))] }));
    await openProduct(page);

    const one = rootFolder(page, 'web').locator(`[data-pl-reported-host="${host1}"]`);
    const kind = (name: string) => one.locator(`[data-pl-declared-kind="${name}"]`);
    // The row's own state, with its reason in the State cell: nothing on the line but the title.
    await expect(kind('timings').locator('[data-pl-own-state]')).toHaveCount(0);
    await expect(kind('timings')).toHaveAttribute('title', denied);
    await expect(row(page, 'web').locator('[data-pl-state-of="folder"]').filter({ hasText: host1 })).toContainText(denied);
    // Others: the state, and the reason where one is not read.
    await expect(kind('audit').locator('[data-pl-own-state]')).toHaveAttribute('data-pl-own-state', 'read');
    await expect(kind('late').locator('[data-pl-own-state="notSent"]')).toContainText(cut('late'));
    // The type's own category beside them, so that its silence is not taken for the row's state.
    await expect(one.locator('[data-pl-own-state="read"]')).toHaveCount(2);
    await expect(kind('pages')).toContainText("declared by the application, overridden by the type's kind");
    await expect(kind('debug')).toContainText('declared by the application, switched off on the type');

    const two = rootFolder(page, 'web').locator(`[data-pl-reported-host="${host2}"]`);
    await expect(two.locator('[data-pl-declared-kind="first"] [data-pl-own-state]')).toHaveCount(0);
    await expect(two.locator('[data-pl-declared-kind="second"] [data-pl-own-state="notSent"]')).toContainText(cut('second'));

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('Two categories with a problem: the second says its own reason, unless it is the same one', async ({ adminPage: page }) => {
    await withWeb(page, rows => rows.filter(r => r.host === host1).map(r => ({ ...r, state: 'problem', detail: `${host1}: pages: not applied (disk full)`,
      declaredKinds: [declaredAs('same'), declaredAs('other')],
      kinds: [kindOf('pages', 'type', 'problem', `${host1}: pages: not applied (disk full)`), kindOf('same', 'application', 'problem', `${host1}: same: not applied (disk full)`),
        kindOf('other', 'application', 'problem', `${host1}: other: not applied (bad start pattern)`)] })));
    await openProduct(page);

    const web = rootFolder(page, 'web');
    await expect(web.locator('[data-pl-declared-kind="other"] [data-pl-own-state="problem"]')).toContainText('bad start pattern');
    await expect(web.locator('[data-pl-own-state]')).toHaveCount(1);
    await expect(web.locator('[data-pl-declared-kind="same"]')).toHaveAttribute('title', /same: not applied/);

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('In an entered folder, the categories of a refused or set-aside report stay listed, with the reason', async ({ adminPage: page }) => {
    await withWeb(page, rows => {
      const report = { ...rows[0], kinds: [], state: 'notSent', detail: 'An administrator set this module\'s folder.' };

      return [
        { ...report, origin: 'administrator', host: null, folder: '/srv/shop/web', declaredKinds: [], state: 'waiting', detail: 'pages: no host reports it yet.',
          kinds: [kindOf('pages', 'type', 'waiting', 'pages: no host reports it yet.'), kindOf('timings', 'application', 'problem', `${host1}: timings: bad VRL`, host1)] },
        { ...report, host: host1, declaredKinds: [declaredAs('timings')] },
        { ...report, host: host2, declaredKinds: [declaredAs('audit')], folder: '/var/log/hsm', state: 'refused', detail: 'This folder is the conventional log folder.' },
        { ...report, host: null, declaredKinds: [declaredAs('old')] },
      ];
    });
    await openProduct(page);

    const web = rootFolder(page, 'web');
    const kind = (name: string) => web.locator(`[data-pl-declared-kind="${name}"]`);
    await expect(web).toHaveAttribute('data-pl-root-folder', 'product');
    await expect(kind('timings')).toContainText(`read on ${host1} only`);
    await expect(kind('timings').locator('[data-pl-own-state="problem"]')).toContainText('bad VRL');
    await expect(kind('audit')).toContainText(`declared by the application (${host2}), not read: its report is refused`);
    await expect(kind('audit').locator('.pl-declared-not-read')).toHaveAttribute('title', 'This folder is the conventional log folder.');
    await expect(kind('old')).toContainText('declared by the application (every host), not read: the module reports per host');

    // Another folder typed and not saved: no state is known for it, the reasons stay.
    await web.getByLabel('Root folder of web').fill('/srv/shop/web2');
    await expect(web.locator('[data-pl-own-state]')).toHaveCount(0);
    await expect(web.locator('.pl-declared-not-read')).toHaveCount(2);
    await web.getByLabel('Root folder of web').fill('/srv/shop/web');
    await expect(kind('timings').locator('[data-pl-own-state="problem"]')).toHaveCount(1);

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('In a folder several hosts read, a category is one line with its worst state and the host in the reason', async ({ adminPage: page }) => {
    let badHost = host2;
    await withWeb(page, rows => {
      const report = { ...rows[0], kinds: [], declaredKinds: [], state: 'notSent', detail: 'An administrator set this module\'s folder.' };
      const waiting = `pages (on ${badHost}): no host reports it yet.`;

      return [
        { ...report, origin: 'administrator', host: null, folder: '/srv/shop/web', readOnHosts: [host1, host2], state: 'problem', detail: `${host1}: timings: not applied (bad VRL)`,
          kinds: [kindOf('pages', 'type', badHost === host1 ? 'waiting' : 'read', badHost === host1 ? waiting : null, host1),
            kindOf('pages', 'type', badHost === host2 ? 'waiting' : 'read', badHost === host2 ? waiting : null, host2),
            kindOf('timings', 'application', 'problem', `${host1}: timings: not applied (bad VRL)`, host1)] },
        { ...report, host: host1, declaredKinds: [declaredAs('timings')] },
        { ...report, host: host2 },
      ];
    });

    // Whichever host it is, first or last.
    for (const host of [host2, host1]) {
      badHost = host;
      await openProduct(page);
      const reads = rootFolder(page, 'web').locator('.pl-where-reads').first();
      await expect(reads.locator('.pl-where-cat')).toHaveText(['pages', 'timings']);
      await expect(reads.locator('[data-pl-own-state="waiting"]')).toContainText(`pages (on ${host}): no host reports it yet.`);
    }

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // Server 3.46.21: hosts with refused reports only leave the entered folder to every host.
  test('Remove of the last report that is read says which hosts read the entered folder again', async ({ adminPage: page }) => {
    await withWeb(page, rows => {
      const report = { ...rows[0], kinds: [], declaredKinds: [] };

      return [{ ...report, origin: 'administrator', host: null, folder: '/srv/shop/web', readOnHosts: [host1, host2], state: 'read', detail: null },
        { ...report, host: host1, state: 'notSent' }, { ...report, host: host2, folder: '/var/log/hsm', state: 'refused' }];
    });
    await openProduct(page);

    // The refused one is not read: without it nothing changes.
    for (const [host, says] of [[host1, true], [host2, false]] as const) {
      let asked = '';
      page.once('dialog', dialog => { asked = dialog.message(); void dialog.dismiss(); });
      await rootFolder(page, 'web').locator(`[data-pl-reported-host="${host}"]`).getByRole('button', { name: 'Remove' }).click();
      expect(asked).toContain(`reported from host ${host}`);
      expect(asked.includes(`every host then reads the folder entered here, and ${host1}, ${host2} read the type's categories of it again`)).toBe(says);
    }

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('A folder read on every host: taking it away asks at Save when the module reports from named hosts now', async ({ adminPage: page }) => {
    // jobs reported nothing when its folder is entered: read on every host, as the page says before and after Save.
    await openProduct(page);
    const jobs = rootFolder(page, 'jobs');
    await jobs.locator('button[data-pl-change-folder]').click();
    await jobs.getByLabel('Root folder of jobs').fill('/srv/shop/jobs');
    await expect(jobs.locator('[data-pl-read-on]')).toHaveText('Applies to every host of the product');
    await save(page);
    await expect(jobs.locator('[data-pl-read-on]')).toHaveText('Applies to every host of the product');

    // It reports from a host later: the entered folder is still read on every host.
    await report('jobs', host1, '/var/log/shop/jobs');
    await openProduct(page);
    await expect(jobs.locator('[data-pl-read-on]')).toHaveText('Applies to every host of the product');

    // Reset, the module's Remove and an emptied input take the same folder away: Save asks, and a "no" writes nothing.
    const writes: string[] = [];
    page.on('request', r => { if (r.url().includes('/ProductLogs/SetProductModules')) writes.push(r.url()); });

    for (const takeAway of [
      () => jobs.locator('button[data-pl-reset-folder]').click(),
      () => row(page, 'jobs').locator('> td').last().getByRole('button', { name: 'Remove' }).click(),
      () => jobs.getByLabel('Root folder of jobs').fill(' '),
    ]) {
      await openProduct(page);
      await takeAway();
      let asked = '';
      page.once('dialog', dialog => { asked = dialog.message(); void dialog.dismiss(); });
      await page.locator('#plModSave').click();
      expect(asked).toContain('The folder of module jobs is read on every host now.');
      expect(asked).toContain(`each host that reported the module (${host1}) reads the type's categories of this module again from the start, so their lines are stored twice`);
      await expect(page.locator('#plModDirty')).toBeVisible();
    }

    expect(writes).toEqual([]);
    page.once('dialog', dialog => void dialog.accept());
    expect((await save(page)).modules).toEqual([]);
    await expect(jobs).toHaveAttribute('data-pl-root-folder', 'reported');

    // Entered again, it is the hosts' that report it; removing the last report says what it does to the entered folder.
    await jobs.locator('button[data-pl-change-folder]').click();
    await jobs.getByLabel('Root folder of jobs').fill('/srv/shop/jobs');
    await save(page);
    await expect(jobs.locator('[data-pl-read-on]')).toHaveText(`Read on ${host1}, which reports this module`);
    let said = '';
    page.once('dialog', dialog => { said = dialog.message(); void dialog.accept(); });
    await jobs.locator(`[data-pl-reported-host="${host1}"]`).getByRole('button', { name: 'Remove' }).click();
    await expect(jobs.locator('[data-pl-reported-host]')).toHaveCount(0);
    expect(said).toContain('every host then reads the folder entered here');
    await expect(jobs.locator('[data-pl-read-on]')).toHaveText('Applies to every host of the product');

    await jobs.locator('button[data-pl-reset-folder]').click();
    await save(page);
  });

  test('In the conventional folder entered by hand, a declared category says why it is not read', async ({ adminPage: page }) => {
    await openProduct(page);
    const web = rootFolder(page, 'web');
    await web.locator('button[data-pl-change-folder]').click();
    await web.getByLabel('Root folder of web').fill('/var/log/hsm/web');
    await save(page);

    const timings = web.locator('[data-pl-declared-kind="timings"]');
    await expect(timings.locator('[data-pl-own-state="notSent"]')).toContainText("Not read here: the conventional log folder holds other products' logs too");
    await expect(timings).toContainText(`declared by the application (${host1})`);
    await expect(timings).not.toContainText('only,');
    // The folder's own state is that of what is read there.
    await expect(row(page, 'web').locator('[data-pl-state-of="folder"]')).not.toContainText('conventional');
    const answer = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    const webRow = answer.modules.find((m: { module: string; origin: string }) => m.module === 'web' && m.origin === 'administrator');
    expect(webRow.kinds.map((k: { kind: string; state: string }) => [k.kind, k.state]).slice(-1)).toEqual([['timings', 'notSent']]);
    expect(webRow.state).not.toBe('problem');

    // "Logs of a type" says it too, and does not wait for a host.
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await page.locator('#plKindStateOf').selectOption(productId);
    await expect(page.locator('#plKindModules > li[data-pl-module="web"] [data-pl-application-kind="timings"] [data-pl-kind-state]')).toHaveAttribute('data-pl-kind-state', 'notSent');

    await openProduct(page);
    await web.locator('button[data-pl-reset-folder]').click();
    await save(page);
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
