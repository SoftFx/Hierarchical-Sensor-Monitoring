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
  async function report(kinds?: unknown[], module = 'Api'): Promise<void> {
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: module, Folder: module === 'Api' ? folder : `${folder}-${module.toLowerCase()}`, ...(kinds ? { Kinds: kinds } : {}), Path: `${host}/${module}` }],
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
    await expect(row).toContainText('Reported by the module');
    await expect(row.locator('[data-pl-reported-host]')).toContainText(host);

    // Remove is a working control now; Open logs, in the product's header, is still a placeholder.
    const remove = row.locator('button:not([data-pl-not-yet])', { hasText: 'Remove' });
    await expect(remove).toBeEnabled();
    await expect(remove).not.toHaveAttribute('aria-disabled', 'true');
    await expect(row.locator('button.pl-not-yet', { hasText: 'Remove' })).toHaveCount(0);
    await expect(page.locator('#plModOpenLogs button.pl-not-yet', { hasText: 'Open logs' })).toBeDisabled();
    // While a module reported its folder, the page does not say that one can.
    await expect(page.locator('#plModNoneReported')).toBeHidden();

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

    // The table is read again: the row is gone, and the page says how one comes.
    await expect(reportedRow(page)).toHaveCount(0);
    await expect(page.locator('#plModNoneReported')).toBeVisible();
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

    // Once, among the categories under the root folder: the Module column holds the name only.
    await expect(row.locator('td.pl-where-module')).toHaveText('Api');
    const declared = row.locator('.pl-where-reads');
    await expect(declared).toContainText('declared by the application');
    // Read now: no "not read yet" mark.
    await expect(declared.locator('.pl-not-yet-mark')).toHaveCount(0);
    await expect(declared).not.toContainText('not read yet', { ignoreCase: true });

    await expect(declared.locator('[data-pl-declared-kind]')).toHaveCount(2);
    const event = declared.locator('[data-pl-declared-kind="event"]');
    await expect(event).toContainText('*.log');
    await expect(declared.locator('[data-pl-declared-kind="counters"]')).toContainText('*.csv');

    // The type has a kind "event" in the module: it wins, and the declared one says so. "counters" is read.
    await expect(event.locator('.pl-declared-overridden')).toHaveText("overridden by the type's kind");
    // Its state is the row's: the State cell says it.
    await expect(declared.locator('[data-pl-declared-kind="counters"] .pl-state')).toHaveCount(0);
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

    // On the type's tab, the declared kinds show under their module, quietly marked "app"; the card of the one chosen shows
    // it read-only: "counters" with its Override (working since part 5d) and Switch off (working since part 5e), "event"
    // overridden by the kind set here, its Override and Switch off disabled, each saying why.
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();
    const api = page.locator('#plKindModules > li[data-pl-module="Api"]');
    const card = page.locator('#plKindDeclared');
    const counters = api.locator('[data-pl-application-kind="counters"]');
    await expect(counters.locator('.pl-app-marker')).toHaveText('app');
    await counters.getByRole('button', { name: 'counters', exact: true }).click();
    await expect(counters).toHaveClass(/pl-selected/);
    await expect(card).toBeVisible();
    await expect(card).toContainText('*.csv');
    await expect(card).toContainText(`Declared by the application: ${productName} (${host})`);
    await expect(card.locator('button[data-pl-override]')).toBeEnabled();
    await expect(card.locator('button.pl-not-yet', { hasText: 'Override' })).toHaveCount(0);
    await expect(card.locator('button[data-pl-switch-off]')).toBeEnabled();
    await expect(card.locator('button.pl-not-yet', { hasText: 'Switch off' })).toHaveCount(0);
    const eventHere = api.locator('[data-pl-application-kind="event"]');
    await expect(eventHere).toContainText('overridden');
    await eventHere.getByRole('button', { name: 'event', exact: true }).click();
    await expect(card.locator('.pl-declared-overridden')).toHaveText('overridden: set here wins');
    await expect(card.locator('button[data-pl-override]')).toBeDisabled();
    await expect(card.locator('button[data-pl-override]')).toHaveAttribute('title', /has a kind of this name in the module already/);
    await expect(card.locator('button[data-pl-switch-off]')).toBeDisabled();
    await expect(card.locator('button[data-pl-switch-off]')).toHaveAttribute('title', /switching the declared one off changes nothing/);
    await expect(page.locator('#plKindDirty')).toBeHidden();

    // With the product chosen in "State of", the same kinds, with their hosts' state.
    await page.locator('#plKindStateOf').selectOption(productId);
    await counters.getByRole('button', { name: 'counters', exact: true }).click();
    // A local server sends it to no host (it has no log store): the card says so and why, not "0/0 hosts ok".
    await expect(card.locator('[data-pl-declared-hosts]')).toHaveText(/^Not sent: ./);
    await expect(card).not.toContainText('null');

    // A report without kinds leaves the row none.
    await report();
    await openTab(page);
    await expect(reportedRow(page)).toHaveCount(1);
    await expect(reportedRow(page).locator('[data-pl-declared-kind]')).toHaveCount(0);
  });

  // #2118 part 5d: Override copies a declared kind into the type's draft as a kind set here (the declared mask, its start
  // pattern and VRL as a parsing "<module>-<kind>"), adding the module when the tree has none; Save writes the tree, and the
  // declared kind is then overridden: the kind set here is read for the product.
  test('Override puts a declared kind into the type draft; after Save the declared kind is overridden', async ({ adminPage: page }) => {
    await report([
      { Name: 'event', Mask: '*.log' },
      { Name: 'counters', Mask: '*.csv', StartPattern: '^\\[', Vrl: '.kind = "counters"' },
    ]);
    await report([{ Name: 'audit', Mask: 'audit*.log' }], 'Billing');

    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();

    const moduleHere = (name: string) => page.locator(`#plKindModules > li[data-pl-module="${name}"]`);
    const card = page.locator('#plKindDeclared');
    const counters = moduleHere('Api').locator('[data-pl-application-kind="counters"]');
    await counters.getByRole('button', { name: 'counters', exact: true }).click();
    await expect(card.locator('button[data-pl-override]')).toBeEnabled();
    await expect(page.locator('#plKindModules > li[data-pl-application-module="Billing"]')).toHaveCount(1);

    // Override changes the draft only: nothing is sent until Save.
    const sent: string[] = [];
    const listener = (request: { url(): string }) => { if (request.url().includes('/ProductLogs/SetProductTypeModules')) sent.push(request.url()); };
    page.on('request', listener);

    await card.locator('button[data-pl-override]').click();
    await expect(page.locator('#plKindDirty')).toBeVisible();
    await expect(page.locator('#plKindName')).toHaveValue('counters');
    await expect(page.locator('#plKindMask')).toHaveValue('*.csv');
    await expect(page.locator('#plKindParsing')).toHaveValue('Api-counters');
    await expect(page.locator('#plKindStart')).toHaveValue('^\\[');
    await expect(page.locator('#plKindVrl')).toHaveValue('.kind = "counters"');
    await expect(moduleHere('Api').locator('[data-pl-kind="counters"]')).toHaveClass(/pl-selected/);
    await expect(counters).toContainText('overridden');
    await counters.getByRole('button', { name: 'counters', exact: true }).click();
    await expect(card.locator('.pl-declared-overridden')).toHaveText('overridden: set here wins');
    await expect(card.locator('button[data-pl-override]')).toBeDisabled();

    // A module only the application declares: Override adds the module too, the kind without a parsing.
    await page.locator('#plKindModules > li[data-pl-application-module="Billing"] [data-pl-application-kind="audit"]').getByRole('button', { name: 'audit', exact: true }).click();
    await card.locator('button[data-pl-override]').click();
    await expect(page.locator('#plKindModules > li[data-pl-application-module="Billing"]')).toHaveCount(0);
    await expect(moduleHere('Billing').locator('[data-pl-kind="audit"]')).toBeVisible();
    await expect(page.locator('#plKindMask')).toHaveValue('audit*.log');
    await expect(page.locator('#plKindParsing')).toHaveValue('');

    await page.waitForTimeout(300);
    page.off('request', listener);
    expect(sent).toEqual([]);

    // Save, as for any tree edit.
    const saved = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    await page.locator('#plKindSave').click();
    expect((await saved).status()).toBe(200);
    await expect(page.locator('#plKindDirty')).toBeHidden();
    await expect(moduleHere('Api').locator('[data-pl-application-kind="counters"]')).toContainText('overridden');
    await moduleHere('Api').locator('[data-pl-application-kind="counters"]').getByRole('button', { name: 'counters', exact: true }).click();
    await expect(card.locator('button[data-pl-override]')).toBeDisabled();
    await expect(moduleHere('Billing').locator('[data-pl-application-kind="audit"]')).toContainText('overridden');

    // The type's kinds are read now, the declarations marked overridden.
    const modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    const api = modules.modules.find((m: { module: string }) => m.module === 'Api');
    const billing = modules.modules.find((m: { module: string }) => m.module === 'Billing');
    expect(api.kinds.map((k: { kind: string; origin: string }) => [k.kind, k.origin])).toEqual([['event', 'type'], ['counters', 'type']]);
    expect(api.declaredKinds.map((k: { name: string; overriddenByType: boolean }) => [k.name, k.overriddenByType])).toEqual([['event', true], ['counters', true]]);
    expect(billing.kinds.map((k: { kind: string; origin: string }) => [k.kind, k.origin])).toEqual([['audit', 'type']]);

    // On the product's tab, the declared kind says the type's kind wins.
    await openTab(page);
    const apiRow = page.locator('#plModRows tr[data-pl-reported]').filter({ hasText: folder }).filter({ hasNotText: `${folder}-billing` });
    await expect(apiRow.locator('[data-pl-declared-kind="counters"] .pl-declared-overridden')).toHaveText("overridden by the type's kind");
  });

  // #2118 part 5e: Switch off on a declared kind puts it on the type's draft list of switched-off kinds; Save writes it with
  // the tree, and the kind is then read on no product of the type: the product's tab says "switched off on the type". The
  // type tab shows it greyed with Switch on, which reads it again after Save. A pair no product declares now is listed apart.
  test('Switch off a declared kind, Save, see it switched off on the product, then Switch on', async ({ adminPage: page }) => {
    await report([{ Name: 'event', Mask: '*.log' }, { Name: 'metrics', Mask: 'metrics*.csv' }]);

    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();

    const moduleHere = (name: string) => page.locator(`#plKindModules > li[data-pl-module="${name}"]`);
    const card = page.locator('#plKindDeclared');
    const metrics = () => moduleHere('Api').locator('[data-pl-application-kind="metrics"]');
    const openMetrics = () => metrics().getByRole('button', { name: 'metrics', exact: true }).click();
    // "event" has a kind set here: Switch off would change nothing, so it is disabled and says why.
    await moduleHere('Api').locator('[data-pl-application-kind="event"]').getByRole('button', { name: 'event', exact: true }).click();
    await expect(card.locator('button[data-pl-switch-off]')).toBeDisabled();
    await openMetrics();
    await expect(card.locator('button[data-pl-switch-off]')).toBeEnabled();

    // Switch off changes the draft only: nothing is sent until Save.
    const sent: string[] = [];
    const listener = (request: { url(): string }) => { if (request.url().includes('/ProductLogs/SetProductTypeModules')) sent.push(request.url()); };
    page.on('request', listener);
    await card.locator('button[data-pl-switch-off]').click();
    await expect(page.locator('#plKindDirty')).toBeVisible();
    await expect(metrics()).toHaveClass(/pl-switched-off/);
    await expect(metrics()).toContainText('off');
    await expect(card.locator('.pl-declared-switched-off')).toHaveText('switched off');
    await expect(card.locator('button[data-pl-override]')).toHaveCount(0);
    await expect(card.locator('button[data-pl-switch-on]')).toBeEnabled();
    await page.waitForTimeout(300);
    page.off('request', listener);
    expect(sent).toEqual([]);

    const saved = page.waitForRequest(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    await page.locator('#plKindSave').click();
    expect((await saved).postDataJSON().switchedOffKinds).toEqual([{ module: 'Api', kind: 'metrics' }]);
    expect((await answered).status()).toBe(200);
    await expect(page.locator('#plKindDirty')).toBeHidden();
    // Read again after Save: still shown, switched off, with Switch on.
    await expect(metrics()).toHaveClass(/pl-switched-off/);
    await openMetrics();
    await expect(card.locator('.pl-declared-switched-off')).toHaveText('switched off');
    await expect(card.locator('button[data-pl-switch-on]')).toBeEnabled();

    // On the product's tab: the declared kind is switched off on the type and not read.
    await openTab(page);
    const apiRow = page.locator('#plModRows tr[data-pl-reported]').filter({ hasText: folder }).filter({ hasNotText: `${folder}-billing` });
    await expect(apiRow.locator('[data-pl-declared-kind="metrics"] .pl-declared-switched-off')).toHaveText('switched off on the type');
    await expect(apiRow.locator('[data-pl-declared-kind="metrics"] .pl-state')).toHaveCount(0);
    let modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    let api = modules.modules.find((m: { module: string }) => m.module === 'Api');
    expect(api.declaredKinds.map((k: { name: string; switchedOffByType: boolean }) => [k.name, k.switchedOffByType])).toEqual([['event', false], ['metrics', true]]);
    expect(api.kinds.map((k: { kind: string }) => k.kind)).not.toContain('metrics');

    // A pair for a kind no product declares now is kept and listed apart, with its own Switch on.
    const type = await (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
    await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
      modules: type.modules,
      parsings: type.parsings,
      switchedOffKinds: [...type.switchedOffKinds, { module: 'Api', kind: 'gone' }],
      expectedRevision: type.revision,
    });

    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();
    const others = page.locator('#plKindModules [data-pl-switched-off-others]');
    await expect(others.locator('[data-pl-switched-off-kind]')).toHaveCount(1);
    await expect(others.locator('[data-pl-switched-off-kind="Api/gone"]')).toContainText('switched off');

    // Switch on both, Save: the kind is read again.
    await openMetrics();
    await card.locator('button[data-pl-switch-on]').click();
    await others.locator('[data-pl-switched-off-kind="Api/gone"] button[data-pl-switch-on]').click();
    await expect(metrics()).not.toHaveClass(/pl-switched-off/);
    await expect(card.locator('button[data-pl-switch-off]')).toBeEnabled();
    await expect(page.locator('#plKindModules [data-pl-switched-off-others]')).toHaveCount(0);

    const switchedOn = page.waitForRequest(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    await page.locator('#plKindSave').click();
    expect((await switchedOn).postDataJSON().switchedOffKinds).toEqual([]);
    await expect(page.locator('#plKindDirty')).toBeHidden();

    modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    api = modules.modules.find((m: { module: string }) => m.module === 'Api');
    expect(api.declaredKinds.map((k: { name: string; switchedOffByType: boolean }) => [k.name, k.switchedOffByType])).toEqual([['event', false], ['metrics', false]]);
    expect(api.kinds.find((k: { kind: string }) => k.kind === 'metrics').origin).toBe('application');

    await openTab(page);
    await expect(apiRow.locator('[data-pl-declared-kind="metrics"] .pl-declared-switched-off')).toHaveCount(0);
    await expect(apiRow.locator('[data-pl-declared-kind="metrics"]')).toHaveText(/declared by the application$/);
  });

  // #2118: the conventional log folder is no application's to report. The server refuses such a report, so no API stores the
  // row: one stored before the rule is played back here, the row of the report above with that folder, state and text.
  test('A report of the conventional log folder is refused; a row stored before shows as refused', async ({ adminPage: page }) => {
    const conventional = '/var/log/hsm/gateway/main';
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    let refusal = '';
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: 'Gateway', Folder: conventional, Path: `${host}/Gateway` }],
      });
      expect(response.status(), await response.text()).toBe(200);
      refusal = (await response.json())[`${host}/Gateway`];
    } finally {
      await api.dispose();
    }

    expect(refusal).toContain('The log folder report is refused: ');
    expect(refusal).toContain('no report is needed');
    expect(refusal).toContain('ask an administrator to add this one by hand');
    const detail = refusal.replace('The log folder report is refused: ', '');

    const modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    expect(modules.modules.map((m: { module: string }) => m.module)).not.toContain('Gateway');

    await page.route('**/ProductLogs/ProductModules?**', async route => {
      const answer = await (await route.fetch()).json();
      const row = answer.modules.find((m: { module: string }) => m.module === 'Api');
      answer.modules = [{ ...row, folder: conventional, state: 'refused', detail, kinds: [] }];
      await route.fulfill({ json: answer });
    });
    await openTab(page);

    const row = reportedRow(page);
    await expect(row).toHaveCount(1);
    await expect(row).toContainText(conventional);
    await expect(row.locator('.pl-state-refused', { hasText: 'Refused' })).toBeVisible();
    await expect(row).toContainText(detail);
    // It is removed as any reported row.
    await expect(row.locator('button:not([data-pl-not-yet])', { hasText: 'Remove' })).toBeEnabled();
    await page.unroute('**/ProductLogs/ProductModules?**');
  });
});
