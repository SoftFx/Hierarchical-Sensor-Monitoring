import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { request as playwrightRequest, type Page } from '@playwright/test';
import { changeAnswers, expectLockedWhile, failAnswers, holdAnswer } from './answers.ts';

const baseURL = process.env.PLAYWRIGHT_TEST_BASE_URL || 'https://localhost:443';

// #2118, server 3.46.21: each of the two tabs does one thing at a time. While it reads a selection or writes, all of it is
// disabled until the answer is shown, so no answer meets a newer selection or a newer edit; a failed write keeps the draft,
// a failed read leaves nothing of the selection before it but the error and Retry. Only the states of "State of" are read
// beside a usable tab, and what acts on them waits for them. The tests do not depend on each other.
test.describe('Product logs page: one thing at a time', () => {
  const productName = uniqueName('ShopOne');
  const otherName = uniqueName('ShopTwo');
  const plainName = uniqueName('ShopPlain');
  const stamp = Date.now().toString(36);
  const typeName = `one-${stamp}`;
  const otherType = `two-${stamp}`;
  const madeType = `made-${stamp}`;
  const createdType = `created-${stamp}`;
  const ids: Record<string, string> = {};

  const modulesTab = '#plModTab';
  const kindsTab = '#plKindTab';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function write(page: Page, action: string, query: string, data: unknown): Promise<any> {
    const response = await page.request.post(`/ProductLogs/${action}?${query}`, { headers: { RequestVerificationToken: await token(page) }, data });
    expect(response.status(), `${action}: ${await response.text()}`).toBe(200);
    return response.json();
  }

  const read = async (page: Page, action: string, query: string): Promise<any> => (await page.request.get(`/ProductLogs/${action}?${query}`)).json();

  // What a collector with this computer name sends at its start.
  async function report(key: string, module: string, host: string, folder: string, kinds: unknown[] = []): Promise<void> {
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: module, Folder: folder, ...(kinds.length > 0 ? { Kinds: kinds } : {}), Path: `${host}/${module}` }],
      });
      expect(response.status(), await response.text()).toBe(200);
      expect(await response.json()).toEqual({});
    } finally {
      await api.dispose();
    }
  }

  async function openProduct(page: Page, name = productName): Promise<void> {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(ids[name]);
    await expect(page.locator('#plModProductName')).toHaveText(name);
    await expect(page.locator(modulesTab)).toBeEnabled();
  }

  // The type with the product in "State of", and the states read.
  async function openType(page: Page): Promise<void> {
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(typeName)}`);
    await expect(page.locator(`#plKindStateOf option[value="${ids[productName]}"]`)).toHaveCount(1);
    await page.locator('#plKindStateOf').selectOption(ids[productName]);
    await expect(declared(page, 'timings')).toBeVisible();
  }

  const row = (page: Page, module: string) => page.locator(`#plModRows tr[data-pl-module-row="${module}"]`);
  const folderOf = (page: Page, module: string) => row(page, module).getByLabel(`Root folder of ${module}`);
  const openKind = (page: Page, module: string, name: string) =>
    page.locator(`#plKindModules > li[data-pl-module="${module}"] [data-pl-kind="${name}"]`).getByRole('button', { name, exact: true }).click();
  const declared = (page: Page, name: string) => page.locator(`#plKindModules [data-pl-application-kind="${name}"]`);

  test.beforeAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);

      for (const name of [productName, otherName, plainName]) {
        await page.getByRole('link', { name: 'Products' }).click();
        await page.getByRole('link', { name: 'Add product' }).click();
        await page.getByRole('textbox', { name: 'New product name' }).fill(name);
        await page.getByRole('button', { name: 'Add' }).click();
        await expect(page.getByRole('link', { name, exact: true })).toBeVisible();
      }

      const keys: Record<string, string> = {};
      await page.goto('/AccessKeys');

      for (const name of [productName, otherName])
        keys[name] = ((await page.getByRole('row').filter({ hasText: name }).first().getAttribute('id')) ?? '').replace('row_', '');

      await page.goto('/ProductLogs?tab=kinds');

      for (const product of await read(page, 'Products', '') as { productId: string; productName: string }[])
        ids[product.productName] = product.productId;

      const type = await write(page, 'CreateProductType', '', { name: typeName, description: 'One at a time' });
      await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
        modules: [{ name: 'api', kinds: [{ name: 'requests', mask: 'requests-*.log', parsing: null }, { name: 'errors', mask: 'errors-*.log', parsing: null }] }],
        parsings: [],
        expectedRevision: type.revision,
      });
      await write(page, 'CreateProductType', '', { name: otherType, description: 'Another one' });

      for (const name of [productName, otherName])
        await write(page, 'SetProductType', `productId=${ids[name]}`, { productType: typeName });

      // Both products' module api declares "timings", each with a mask of its own.
      await report(keys[productName], 'api', 'host-1', '/var/log/shop/api', [{ Name: 'timings', Mask: 'one-*.csv' }]);
      await report(keys[productName], 'api', 'host-2', '/data/shop/api');
      await report(keys[otherName], 'api', 'host-1', '/var/log/shop/api', [{ Name: 'timings', Mask: 'two-*.csv' }]);

      const plain = await read(page, 'Product', `productId=${ids[plainName]}`);
      await write(page, 'SetProductSources', `productId=${ids[plainName]}`, {
        sources: [{ kind: 'journal', module: 'journal', logKind: 'system', units: ['cron.service'], enabled: true }],
        disabledTypeSourceIds: [],
        expectedRevision: plain.revision,
      });
    } finally {
      await page.close();
    }
  });

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await page.goto('/ProductLogs?tab=kinds');
      const headers = { RequestVerificationToken: await token(page) };

      for (const id of [ids[productName], ids[otherName], ids[plainName]].filter(Boolean))
        await page.request.post(`/ProductLogs/SetProductType?productId=${id}`, { headers, data: { productType: '' } });

      for (const name of [typeName, otherType, madeType, createdType])
        await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(name)}`, { headers });

      for (const name of [productName, otherName, plainName])
        await cleanup.product(page, name);
    } finally {
      await page.close();
    }
  });

  // === Every request of the two tabs, slow ===

  test('Logs of a product: nothing of the tab can be used until the answer of any of its requests is shown', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    await expectLockedWhile(page, modulesTab, 'ProductModules', async () => { await page.locator('#plModProductSelect').selectOption(ids[productName]); });
    await expect(page.locator('#plModProductName')).toHaveText(productName);
    // The type and the hosts card are of the same selection.
    await expectLockedWhile(page, modulesTab, 'ProductType', async () => { await page.locator('#plModProductSelect').selectOption(ids[otherName]); });
    await expectLockedWhile(page, modulesTab, 'Hosts', async () => { await page.locator('#plModProductSelect').selectOption(ids[productName]); });

    await row(page, 'api').locator('button[data-pl-change-folder]').click();
    await folderOf(page, 'api').fill('/srv/shop/api');
    await expectLockedWhile(page, modulesTab, 'SetProductModules', () => page.locator('#plModSave').click());
    await expect(page.locator('#plModDirty')).toBeHidden();
    await expect(folderOf(page, 'api')).toHaveValue('/srv/shop/api');
    await row(page, 'api').locator('button[data-pl-reset-folder]').click();
    await page.locator('#plModSave').click();
    await expect(row(page, 'api').locator('[data-pl-root-folder="reported"]')).toBeVisible();
    await expect(page.locator('#plModDirty')).toBeHidden();

    page.once('dialog', dialog => void dialog.accept());
    await expectLockedWhile(page, modulesTab, 'RemoveReportedModuleFolder',
      () => row(page, 'api').locator('[data-pl-reported-host="host-2"]').getByRole('button', { name: 'Remove' }).click(), 'the report cannot be removed');
    await expect(page.locator('#plModSummary')).toContainText('the report cannot be removed');
    await expect(row(page, 'api').locator('[data-pl-reported-host="host-2"]')).toHaveCount(1);

    await page.locator('#plModTypeChange').click();
    await page.locator('#plModTypeSelect').selectOption(otherType);
    await expectLockedWhile(page, modulesTab, 'SetProductType', () => page.locator('#plModTypeSet').click());
    await expect(page.locator('#plModProductType')).toHaveText(otherType);
    await write(page, 'SetProductType', `productId=${ids[productName]}`, { productType: typeName });
  });

  test('Logs of a type: nothing of the tab can be used until the answer of any of its requests is shown', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await expectLockedWhile(page, kindsTab, 'ProductType', async () => { await page.locator('#plKindTypeSelect').selectOption(typeName); });
    await openKind(page, 'api', 'errors');
    await page.locator('#plKindMask').fill('err-*.log');
    await expectLockedWhile(page, kindsTab, 'SetProductTypeModules', () => page.locator('#plKindSave').click());
    await expect(page.locator('#plKindDirty')).toBeHidden();

    await page.locator('#plKindNewTypeToggle').click();
    await page.locator('#plKindNewTypeName').fill(createdType);
    await expectLockedWhile(page, kindsTab, 'CreateProductType', () => page.locator('#plKindCreateType').click());
    await expect(page.locator('#plKindTypeSelect')).toHaveValue(createdType);

    // A product without a type.
    await expectLockedWhile(page, kindsTab, 'Product', async () => { await page.locator('#plKindTypeSelect').selectOption(`product:${ids[plainName]}`); });
    await page.locator('#plKindModules [data-pl-own-kind="system"]').getByRole('button', { name: 'system', exact: true }).click();
    await page.locator('#plKindOwn').getByLabel('Journal units').fill('cron.service, anacron.service');
    await expectLockedWhile(page, kindsTab, 'SetProductSources', () => page.locator('#plKindSave').click());
    await expect(page.locator('#plKindDirty')).toBeHidden();

    await page.locator('#plKindMakeTypeToggle').click();
    await page.locator('#plKindMakeTypeName').fill(madeType);
    await expectLockedWhile(page, kindsTab, 'MakeProductType', () => page.locator('#plKindMakeType').click(), 'the type cannot be made');
    await expect(page.locator('#plKindMakeTypeName')).toHaveValue(madeType);
    await expect(page.locator('#plKindSummary')).toContainText('the type cannot be made');
  });

  // === Failed answers ===

  test('A failed Save keeps the draft', async ({ adminPage: page }) => {
    await openProduct(page);
    await row(page, 'api').locator('button[data-pl-change-folder]').click();
    await folderOf(page, 'api').fill('/srv/shop/draft');
    await expectLockedWhile(page, modulesTab, 'SetProductModules', () => page.locator('#plModSave').click(), 'the row cannot be written');
    await expect(page.locator('#plModSummary')).toContainText('the row cannot be written');
    await expect(folderOf(page, 'api')).toHaveValue('/srv/shop/draft');
    await expect(page.locator('#plModDirty')).toBeVisible();

    await openType(page);
    await openKind(page, 'api', 'requests');
    await page.locator('#plKindMask').fill('draft-*.log');
    await expectLockedWhile(page, kindsTab, 'SetProductTypeModules', () => page.locator('#plKindSave').click(), 'the type cannot be written');
    await expect(page.locator('#plKindSummary')).toContainText('the type cannot be written');
    await expect(page.locator('#plKindMask')).toHaveValue('draft-*.log');
    await expect(page.locator('#plKindDirty')).toBeVisible();
  });

  test('After a failed read nothing of the selection before stays: the error, and Retry', async ({ adminPage: page }) => {
    await openProduct(page);
    const product = await holdAnswer(page, 'ProductModules', { productId: ids[otherName] });
    await page.locator('#plModProductSelect').selectOption(ids[otherName]);
    product.fail('the row cannot be read');
    await expect(page.locator('#plModFailed')).toContainText('The product could not be read: the row cannot be read');
    await expect(page.locator('#plMod')).toBeHidden();
    await expect(page.locator('#plModTypeBox')).toBeHidden();
    await page.locator('#plModFailed').getByRole('button', { name: 'Retry' }).click();
    await expect(page.locator('#plModProductName')).toHaveText(otherName);
    await expect(page.locator('#plModFailed')).toBeHidden();

    await openType(page);
    const type = await holdAnswer(page, 'ProductType', { name: otherType });
    await page.locator('#plKindTypeSelect').selectOption(otherType);
    type.fail('the type cannot be read');
    await expect(page.locator('#plKindFailed')).toContainText(`The product type ${otherType} could not be read: the type cannot be read`);
    await expect(page.locator('#plKindLayout')).toBeHidden();
    await expect(page.locator('#plKindStateBox')).toBeHidden();
    await page.locator('#plKindFailed').getByRole('button', { name: 'Retry' }).click();
    await expect(page.locator('#plKindLayout')).toBeVisible();
    await expect(page.locator('#plKindModules')).toContainText('No module yet.');
    await expect(page.locator('#plKindFailed')).toBeHidden();
  });

  test('A reported folder removed, and the product not read again: the draft waits for Retry', async ({ adminPage: page }) => {
    await openProduct(page);
    await row(page, 'api').locator('button[data-pl-change-folder]').click();
    await folderOf(page, 'api').fill('/srv/shop/draft');

    // The removal is only played back, so the other tests keep the report.
    const product = await read(page, 'Product', `productId=${ids[productName]}`);
    await page.route(url => url.pathname === '/ProductLogs/RemoveReportedModuleFolder', route => route.fulfill({ json: product }));
    const again = await holdAnswer(page, 'ProductModules');
    page.once('dialog', dialog => void dialog.accept());
    await row(page, 'api').locator('[data-pl-reported-host="host-2"]').getByRole('button', { name: 'Remove' }).click();
    again.fail('the row cannot be read');

    const failed = page.locator('#plModFailed');
    await expect(failed).toContainText('The reported folder is removed, but the product could not be read again: the row cannot be read');
    await expect(failed).toContainText('The unsaved changes are kept');
    await expect(page.locator('#plModSave')).toBeHidden();
    await failed.getByRole('button', { name: 'Retry' }).click();
    await expect(folderOf(page, 'api')).toHaveValue('/srv/shop/draft');
    await expect(page.locator('#plModSave')).toBeVisible();
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // === The states of "State of" ===

  test('Slow states do not lock the tab, and nothing acts on the states of the product before', async ({ adminPage: page }) => {
    await openType(page);
    await declared(page, 'timings').getByRole('button', { name: 'timings', exact: true }).click();
    await expect(page.locator('#plKindDeclared')).toContainText('one-*.csv');

    const other = await holdAnswer(page, 'ProductModules', { productId: ids[otherName] });
    await page.locator('#plKindStateOf').selectOption(ids[otherName]);
    await other.asked;
    await expect(page.locator(kindsTab)).toBeEnabled();
    await expect(page.locator('button[data-pl-override]:visible')).toHaveCount(0);
    await expect(page.locator('#plKindDeclared')).toBeHidden();

    // Edited meanwhile: the states leave what is typed as it is.
    await openKind(page, 'api', 'requests');
    await expect(page.locator('#plKindFilesOn')).toContainText('Reading what it is');
    await page.locator('#plKindMask').fill('typed-*.log');
    other.release();
    await expect(page.locator('#plKindFilesOn [data-pl-path]')).toHaveAttribute('data-pl-path', '/var/log/shop/api/typed-*.log');
    await expect(page.locator('#plKindMask')).toHaveValue('typed-*.log');
    await expect(page.locator('#plKindMask')).toBeFocused();

    // Override copies what the product shown declares.
    await declared(page, 'timings').getByRole('button', { name: 'timings', exact: true }).click();
    await page.locator('button[data-pl-override]').click();
    await expect(page.locator('#plKindMask')).toHaveValue('two-*.csv');
  });

  test('States that could not be read are said so, with Retry', async ({ adminPage: page }) => {
    await openType(page);
    await openKind(page, 'api', 'requests');
    const other = await holdAnswer(page, 'ProductModules', { productId: ids[otherName] });
    await page.locator('#plKindStateOf').selectOption(ids[otherName]);
    other.fail('the row cannot be read');

    const failure = page.locator('[data-pl-states-failure]');
    await expect(failure).toContainText(`The state of ${otherName} could not be read: the row cannot be read`);
    await expect(page.locator('#plKindFilesOn')).toContainText('could not be read');
    await expect(page.locator('#plKindFilesOn')).not.toContainText('Choose a product');
    await failure.getByRole('button', { name: 'Retry' }).click();
    await expect(page.locator('#plKindFilesOn [data-pl-path]')).toBeVisible();
    await expect(failure).toHaveCount(0);

    // "Applied on" counts the products read, and says how many were not.
    await failAnswers(page, 'Hosts', 'no hosts', { productId: ids[otherName] });
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(typeName)}`);
    await openKind(page, 'api', 'requests');
    await expect(page.locator('#plKindApplied')).toHaveText('Applied on 0 of 2 products (1 could not be read)');
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('The worst host speaks for a declared category, also where no host reports it', async ({ adminPage: page }) => {
    const reason = 'timings: left out of the configuration';
    const reportedFrom = (host: string, state: string, detail: string | null, hosts: unknown[]) => ({
      module: 'api', origin: 'collector', folder: '/var/log/shop/api', host, state, detail,
      declaredKinds: [{ name: 'timings', mask: 'one-*.csv', startPattern: null, vrl: null, overriddenByType: false, switchedOffByType: false }],
      kinds: [{ kind: 'timings', origin: 'application', readOnHost: null, sourceId: `module:api@${host}/timings`, componentId: null, skipped: null, state, detail, hosts }],
    });
    let worst = 'notSent';
    await changeAnswers(page, 'ProductModules', answer => {
      answer.modules = [reportedFrom('host-1', 'read', null, [{ host: 'host-1', state: 'ok', detail: null }]), reportedFrom('host-2', worst, reason, [])];
    }, { productId: ids[productName] });

    for (const state of ['notSent', 'waiting']) {
      worst = state;
      await openType(page);
      const mark = declared(page, 'timings').locator('[data-pl-kind-state]');
      await expect(mark).toHaveAttribute('data-pl-kind-state', state);
      await expect(mark).not.toHaveText('ok');
      await expect(mark).toHaveAttribute('title', `1/2 hosts ok. ${reason}`);
      await declared(page, 'timings').getByRole('button', { name: 'timings', exact: true }).click();
      await expect(page.locator('[data-pl-declared-hosts]')).toHaveText(`1/2 hosts ok: ${reason}`);
    }

    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // === Move to the type ===

  test('"Move to the type" moves only into the type the notice names', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    const product = await read(page, 'Product', `productId=${ids[otherName]}`);
    await write(page, 'SetProductSources', `productId=${ids[otherName]}`, {
      sources: [{ kind: 'journal', module: 'backup', logKind: 'jobs', units: ['backup.service'], enabled: true }], disabledTypeSourceIds: [], expectedRevision: product.revision,
    });

    const openNotice = async () => {
      await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(typeName)}`);
      await expect(page.locator(`#plKindStateOf option[value="${ids[otherName]}"]`)).toHaveCount(1);
      await page.locator('#plKindStateOf').selectOption(ids[otherName]);
      await expect(notice).toContainText(`move them into the type ${typeName}`);
    };
    const notice = page.locator('#plKindMoveNotice');
    await openNotice();

    // Somebody gives the product another type meanwhile.
    await write(page, 'SetProductType', `productId=${ids[otherName]}`, { productType: otherType });
    const moves: string[] = [];
    page.on('request', r => { if (r.url().includes('/ProductLogs/MoveSourcesToType')) moves.push(r.url()); });
    await page.locator('#plKindMoveToType').click();
    await expect(page.locator('#plKindSummary')).toContainText(`${otherName} has the product type ${otherType} now: nothing was moved.`);
    await expect(notice).toBeHidden();
    expect(moves).toEqual([]);

    // Back in it, the tab is locked while they are moved.
    await write(page, 'SetProductType', `productId=${ids[otherName]}`, { productType: typeName });
    await openNotice();
    await expectLockedWhile(page, kindsTab, 'MoveSourcesToType', () => page.locator('#plKindMoveToType').click(), 'the sources cannot be moved');
    await expect(page.locator('#plKindSummary')).toContainText('the sources cannot be moved');

    const now = await read(page, 'Product', `productId=${ids[otherName]}`);
    await write(page, 'SetProductSources', `productId=${ids[otherName]}`, { sources: [], disabledTypeSourceIds: [], expectedRevision: now.revision });
  });

  // === What is asked, and what is written ===

  test('Leaving the page asks when either tab has unsaved changes', async ({ adminPage: page }) => {
    await openType(page);
    await openKind(page, 'api', 'requests');
    await page.locator('#plKindMask').fill('draft-*.log');
    await page.locator('#plTabs [data-pl-tab="modules"]').click();
    await page.locator('#plModProductSelect').selectOption(ids[productName]);
    await expect(page.locator('#plModProductName')).toHaveText(productName);

    let asked = '';
    page.once('dialog', dialog => { asked = dialog.type(); void dialog.dismiss(); });
    await page.locator('#plModAdvanced').click();
    await expect.poll(() => asked).toBe('beforeunload');
    await page.locator('#plTabs [data-pl-tab="kinds"]').click();
    await expect(page.locator('#plKindMask')).toHaveValue('draft-*.log');
  });

  test('Change takes a folder that is read, not one set aside', async ({ adminPage: page }) => {
    // Without a log store every report is "not sent": the state does not tell them apart.
    await changeAnswers(page, 'ProductModules', answer => {
      const report = answer.modules.find((m: { host: string }) => m.host === 'host-1');
      answer.modules = [{ ...report, host: null, folder: '/srv/set-aside', state: 'notSent' }, { ...report, state: 'notSent' }];
    }, { productId: ids[productName] });
    await openProduct(page);
    await row(page, 'api').locator('button[data-pl-change-folder]').click();
    await expect(folderOf(page, 'api')).toHaveValue('/var/log/shop/api');
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  // What the page's write sends, without writing it.
  async function sentBy(page: Page, action: string, act: () => Promise<void>): Promise<any> {
    const sent = page.waitForRequest(r => r.url().includes(`/ProductLogs/${action}`));
    const answer = await holdAnswer(page, action);
    await act();
    const body = (await sent).postDataJSON();
    answer.fail('only the request matters');
    return body;
  }

  test('Save sends what nobody edited as it is stored', async ({ adminPage: page }) => {
    await changeAnswers(page, 'ProductModules', answer => {
      answer.modules.push({ module: 'old', origin: 'administrator', folder: '/srv/logs ', host: null, state: 'waiting', detail: null, kinds: [], declaredKinds: [], readOnHosts: null });
    }, { productId: ids[productName] });
    await openProduct(page);
    await row(page, 'api').locator('button[data-pl-change-folder]').click();
    // What is typed is trimmed: a pasted path may end with a space.
    await folderOf(page, 'api').fill('/srv/shop/api ');
    const table = await sentBy(page, 'SetProductModules', () => page.locator('#plModSave').click());
    expect(table.modules).toEqual([{ module: 'api', folder: '/srv/shop/api' }, { module: 'old', folder: '/srv/logs ' }]);

    await changeAnswers(page, 'ProductType', answer => { answer.modules[0].kinds[0].mask = ' requests *.log'; }, { name: typeName });
    await openType(page);
    await openKind(page, 'api', 'errors');
    await page.locator('#plKindMask').fill('e-*.log ');
    const tree = await sentBy(page, 'SetProductTypeModules', () => page.locator('#plKindSave').click());
    expect(tree.modules[0].kinds.map((k: { mask: string }) => k.mask)).toEqual([' requests *.log', 'e-*.log']);

    // A container source may have no module and category: each line then says its own.
    const old = { id: 'old-containers', kind: 'containers', enabled: true, includeNames: ['web-'] };
    await changeAnswers(page, 'Product', answer => { answer.sources.push(old); }, { productId: ids[plainName] });
    await page.goto(`/ProductLogs?tab=kinds&type=${encodeURIComponent(`product:${ids[plainName]}`)}`);
    await page.locator('#plKindModules [data-pl-own-kind="system"]').getByRole('button', { name: 'system', exact: true }).click();
    await page.locator('#plKindOwn').getByLabel('Journal units').fill('ssh.service');
    const sources = await sentBy(page, 'SetProductSources', () => page.locator('#plKindSave').click());
    expect(sources.sources.find((s: { id: string }) => s.id === old.id)).toEqual(old);
    await page.unrouteAll({ behavior: 'ignoreErrors' });
  });

  test('The errors of a category go with it, and after a successful Save', async ({ adminPage: page }) => {
    await openType(page);
    await openKind(page, 'api', 'requests');
    const name = page.locator('#plKindName');
    await name.fill('bad name!');
    await page.locator('#plKindSave').click();
    await expect(name).toHaveClass(/is-invalid/);

    await openKind(page, 'api', 'errors');
    await expect(name).toHaveValue('errors');
    await expect(name).not.toHaveClass(/is-invalid/);
    await expect(page.locator('#plKind [data-error-generated]')).toHaveCount(0);

    await page.locator('#plKindModules').getByRole('button', { name: 'bad name!', exact: true }).click();
    await page.locator('#plKindSave').click();
    await expect(name).toHaveClass(/is-invalid/);
    await name.fill('requests');
    await page.locator('#plKindSave').click();
    await expect(page.locator('#plKindDirty')).toBeHidden();
    await openKind(page, 'api', 'requests');
    await expect(name).not.toHaveClass(/is-invalid/);
  });
});
