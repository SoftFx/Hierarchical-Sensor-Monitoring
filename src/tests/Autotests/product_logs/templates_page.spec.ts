import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { request as playwrightRequest, type Page } from '@playwright/test';

const baseURL = process.env.PLAYWRIGHT_TEST_BASE_URL || 'https://localhost:443';

// #2118, mockup v4 (owner, 2026-12-17): the page has two tabs, Products and Templates. A product without a template
// gets "<product> template" on its first write; a refused first write makes nothing. A Folder module's folder is inside the
// one the module reports through its collector (owner decision 2026-12-18): nothing is read before the report.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: products and templates', () => {
  const productName = uniqueName('TplShop');
  const ownTemplate = `${productName} template`;
  const newTemplate = `Tpl ${Date.now().toString(36)}`;
  const host = `host-${Date.now().toString(36)}`;
  let productId = '';
  let key = '';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function gridRow(page: Page): Promise<{ template: string; templateNotMade: boolean }> {
    const grid = await (await page.request.get('/ProductLogs/Grid')).json();
    return grid.products.find((p: { productName: string }) => p.productName === productName);
  }

  // What a collector with this computer name sends at its start.
  async function report(module: string, folder: string): Promise<void> {
    const api = await playwrightRequest.newContext({ baseURL, ignoreHTTPSErrors: true });
    try {
      const response = await api.post('/api/Sensors/commands', {
        headers: { Key: key, ClientName: 'autotest-client' },
        data: [{ Type: 1, ComputerName: host, Module: module, Folder: folder, Path: `${host}/${module}` }],
      });
      expect(response.status(), await response.text()).toBe(200);
    } finally {
      await api.dispose();
    }
  }

  const productRow = (page: Page) => page.locator(`#plProductRows tr[data-pl-product="${productName}"]`);
  const detailsRow = (page: Page, module: string) => page.locator(`#plDetailsRows tr[data-pl-module="${module}"]`);

  async function openDetails(page: Page): Promise<void> {
    await page.goto('/ProductLogs');
    await productRow(page).getByRole('button', { name: 'Details' }).click();
    await expect(page.locator('#plDetailsTitle')).toHaveText(productName);
  }

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await page.goto('/ProductLogs');
      const headers = { RequestVerificationToken: await token(page) };
      if (productId)
        await page.request.post(`/ProductLogs/SetProductType?productId=${productId}`, { headers, data: { productType: '' } });
      for (const name of [ownTemplate, `${newTemplate} template`])
        await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(name)}`, { headers });
      await cleanup.product(page, productName);
    } finally {
      await page.close();
    }
  });

  test('A product without a template says so, and offers to create one', async ({ adminPage: page }) => {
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

    await page.goto('/ProductLogs');
    await expect(page.locator('#plTabProducts')).toHaveClass(/active/);
    await expect(productRow(page).getByRole('combobox', { name: `Template of ${productName}` })).toHaveValue('');
    await expect(productRow(page)).toContainText('Not set up');
    await expect(productRow(page).getByRole('button', { name: 'Create template' })).toBeVisible();

    const row = await gridRow(page);
    expect(row.templateNotMade).toBe(true);

    // Neither the row nor the Templates tab names a template that is not made.
    const grid = await (await page.request.get('/ProductLogs/Grid')).json() as { templates: string[] };
    expect(grid.templates).not.toContain(ownTemplate);
    await expect(productRow(page).locator('select option')).toHaveText(['No template', ...grid.templates]);
    await expect(page.locator('#plTemplate option')).toHaveText(grid.templates);
    productId = (await (await page.request.get('/ProductLogs/Grid')).json()).products.find((p: { productName: string }) => p.productName === productName).productId;

    await productRow(page).getByRole('button', { name: 'Details' }).click();
    await expect(page.locator('#plDetailsTemplate')).toHaveText('No template');
    await expect(page.locator('#plDetailsRows')).toHaveText('It has no template yet.');
    await expect(page.locator('#plDetailsEdit')).toHaveText('Create template');
  });

  test('A template that is only opened to be created leaves the list when another one is chosen', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs');
    await productRow(page).getByRole('button', { name: 'Create template' }).click();
    const chooser = page.locator('#plTemplate');
    await expect(chooser).toHaveValue(ownTemplate);
    await expect(page.locator('#plUsedBy')).toHaveText(`Used by: ${productName}`);

    await chooser.selectOption('HSM Agent template');
    await expect(chooser.locator(`option[value="${ownTemplate}"]`)).toHaveCount(0);
    await expect(chooser).toHaveValue('HSM Agent template');

    await page.locator('#plTabProducts').click();
    await expect(productRow(page).getByRole('combobox')).toHaveValue('');

    // Opened again, but the product is given another template: that one is shown, the one never made is gone.
    await productRow(page).getByRole('button', { name: 'Create template' }).click();
    await expect(chooser).toHaveValue(ownTemplate);
    await page.locator('#plTabProducts').click();
    await productRow(page).getByRole('combobox').selectOption('HSM Agent template');
    await expect(productRow(page).getByRole('button', { name: 'Edit template' })).toBeVisible();
    await page.locator('#plTabTemplates').click();
    await expect(chooser).toHaveValue('HSM Agent template');
    await expect(chooser.locator(`option[value="${ownTemplate}"]`)).toHaveCount(0);

    const headers = { RequestVerificationToken: await token(page) };
    await page.request.post(`/ProductLogs/SetProductType?productId=${productId}`, { headers, data: { productType: '' } });
    expect((await gridRow(page)).templateNotMade).toBe(true);
  });

  test('A Folder module: its folder is inside the reported one, and a refused first write makes no template', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs');
    await productRow(page).getByRole('button', { name: 'Create template' }).click();
    await expect(page.locator('#plTabTemplates')).toHaveClass(/active/);
    await expect(page.locator('#plTemplate')).toHaveValue(ownTemplate);

    await page.locator('#plAddModule').click();
    await page.getByRole('textbox', { name: 'Module name' }).fill('importer');
    await page.getByRole('combobox', { name: 'Docker, Folder or System log' }).selectOption('folder');
    await expect(page.locator('#plCard .prefix-chip').first()).toHaveText('<folder the module reports>/');
    await page.getByRole('textbox', { name: 'Folder' }).fill('/srv/shop/importer');
    await page.getByRole('textbox', { name: 'Name', exact: true }).fill('requests');
    await page.getByRole('textbox', { name: 'Files to read' }).fill('requests-*.log');
    await page.locator('#plCard').getByRole('button', { name: 'Save' }).click();

    await expect(page.locator('#plCard [data-pl-error="place"]')).toContainText('not an absolute path');
    expect((await gridRow(page)).templateNotMade).toBe(true);

    await page.getByRole('textbox', { name: 'Folder' }).fill('logs');
    await page.locator('#plCard').getByRole('button', { name: 'Save' }).click();
    await expect(page.locator('#plTree [data-pl-tree-source="importer/requests"]')).toBeVisible();

    const row = await gridRow(page);
    expect(row.templateNotMade).toBe(false);
    expect(row.template).toBe(ownTemplate);
    await expect(page.locator('#plTemplate')).toHaveValue(ownTemplate);
    await expect(page.locator(`#plTemplate option[value="${ownTemplate}"]`)).toHaveCount(1);
    await page.locator('#plTabProducts').click();
    await expect(productRow(page).getByRole('combobox')).toHaveValue(ownTemplate);
    await expect(productRow(page).locator('select option').filter({ hasText: 'No template' })).toHaveCount(0);
  });

  test('Details: the log key is made once, shown with its commands, and gone when Details close', async ({ adminPage: page }) => {
    await openDetails(page);
    await expect(page.locator('#plKey')).toBeHidden();
    await page.locator('#plDetailsKey').click();
    const key = page.locator('#plKeyValue');
    await expect(key).toHaveText(/^[0-9a-f-]{36}$/);
    const first = await key.textContent();
    await expect(page.locator('#plKey')).toContainText('sudo hsm-linux-probe-logs --add-product-key');
    await expect(page.locator('#plKey')).toContainText('hsm-agent.exe" --add-product-key');

    await page.locator('#plDetailsClose').click();
    await expect(key).toHaveText('');

    // The same key again, not another one.
    await openDetails(page);
    await expect(page.locator('#plKey')).toBeHidden();
    await page.locator('#plDetailsKey').click();
    await expect(key).toHaveText(first ?? '');

    // The keys page says what it is, and offers no Edit: the form knows none of its rights.
    await page.goto('/AccessKeys');
    const row = page.locator(`#row_${first}`);
    await expect(row).toContainText('Log settings only (for an agent)');
    await expect(page.locator(`#blockAccessKey_${first}`)).toHaveCount(1);
    await expect(page.locator(`#changeAccessKey_${first}`)).toHaveCount(0);
  });

  test('Details: a module that has not reported its folder waits, and is read inside it once it has', async ({ adminPage: page }) => {
    await openDetails(page);
    const importer = detailsRow(page, 'importer');
    await expect(importer).toContainText('Folder');
    await expect(importer).toContainText('<folder the module reports>/logs');
    await expect(importer.locator('.pl-tone-waiting')).toHaveText('Waiting: the module has not reported its folder');

    await report('importer', '/srv/shop/importer');

    await openDetails(page);
    await expect(importer).toContainText('/srv/shop/importer/logs');
    await expect(importer.locator('.reads')).toContainText('requests');
    await expect(importer.locator('.reads .path')).toHaveText('/srv/shop/importer/logs/requests-*.log');
    // The state is one short line; its full text is on hover.
    const state = importer.locator('td').last();
    expect((await state.textContent())?.length ?? 0).toBeLessThan(40);
  });

  test('Open logs: a row has the link only when the server gives an address', async ({ adminPage: page }) => {
    const address = '/logs/short/select/vmui/#/?query=test';
    let logsUrl: string | null = address;
    await page.route('**/ProductLogs/Grid', async route => {
      const response = await route.fetch();
      const grid = await response.json();
      for (const p of grid.products)
        p.logsUrl = p.productName === productName ? logsUrl : null;
      await route.fulfill({ response, json: grid });
    });

    await page.goto('/ProductLogs');
    const link = productRow(page).getByRole('link', { name: 'Open logs' });
    await expect(link).toHaveAttribute('href', address);
    await expect(link).toHaveAttribute('target', '_blank');
    await expect(link).toHaveAttribute('rel', 'noopener');
    await expect(page.locator('#plProductRows').getByRole('link', { name: 'Open logs' })).toHaveCount(1);

    // With the setting "VictoriaLogs address" the server gives an absolute address: the grid is drawn with it.
    logsUrl = `https://logs.example.com${address}`;
    await page.reload();
    await expect(link).toHaveAttribute('href', logsUrl);

    // No link without an address, nor for a scheme that is not http(s); the row stays either way.
    for (const none of [null, 'javascript:alert(1)']) {
      logsUrl = none;
      await page.reload();
      await expect(productRow(page)).toBeVisible();
      await expect(page.locator('#plProductRows').getByRole('link', { name: 'Open logs' })).toHaveCount(0);
    }
  });

  // The errors of the last 24 hours and the last lines (#2034): the page is shown first, then filled with what the store says.
  test('Errors and last lines: linked numbers, a plain zero, and a dash when the store does not answer', async ({ adminPage: page }) => {
    const address = '/logs/short/select/vmui/#/?query=errors';
    let available = true;
    let known = true;
    let release = () => {};
    const held = new Promise<void>(resolve => { release = resolve; });
    await page.route('**/ProductLogs/Grid', async route => {
      const response = await route.fetch();
      const grid = await response.json();
      for (const p of grid.products)
        p.logsInUse = p.productName === productName;
      await route.fulfill({ response, json: grid });
    });
    await page.route('**/ProductLogs/Activity*', async route => {
      await held;
      const asked = new URL(route.request().url()).searchParams.get('productId');
      await route.fulfill({ json: !available ? { available, products: [], modules: [] } : {
        available,
        products: [{ productId, errors: 1234, errorsUrl: address }],
        modules: asked ? [{ module: 'importer', errors: 0, errorsUrl: null, lastLine: known ? new Date(Date.now() - 5.5 * 60000).toISOString() : null, lastLineKnown: known }] : [],
      } });
    });

    await page.goto('/ProductLogs');
    const cell = productRow(page).locator('[data-pl-errors-of]');
    await expect(productRow(page)).toBeVisible();
    await expect(cell).toBeEmpty();
    release();

    const count = cell.getByRole('link');
    await expect(count).toHaveText('1,234');
    await expect(count).toHaveAttribute('href', address);
    await expect(count).toHaveAttribute('target', '_blank');
    await expect(page.locator('#plProductRows .pl-errors')).toHaveCount(1);

    await openDetails(page);
    const importer = detailsRow(page, 'importer');
    await expect(importer.locator('.pl-errors-cell')).toHaveText('0');
    await expect(importer.locator('.pl-errors-cell').getByRole('link')).toHaveCount(0);
    await expect(importer.locator('.pl-last-cell')).toHaveText('5 min ago');

    // The errors were counted, the last lines were not answered.
    known = false;
    await openDetails(page);
    await expect(importer.locator('.pl-last-cell')).toHaveText('\u2014');
    await expect(importer.locator('.pl-errors-cell')).toHaveText('0');

    available = false;
    await openDetails(page);
    await expect(cell).toHaveText('\u2014');
    await expect(importer.locator('.pl-errors-cell')).toHaveText('\u2014');
    await expect(importer.locator('.pl-last-cell')).toHaveText('\u2014');
  });

  test('A module whose lines are stored in another product has a dash, not a zero', async ({ adminPage: page }) => {
    await page.route('**/ProductLogs/Details*', async route => {
      const response = await route.fetch();
      const details = await response.json();
      details.modules[0].storedElsewhere = true;
      await route.fulfill({ response, json: details });
    });
    await page.route('**/ProductLogs/Activity*', route => route.fulfill({ json: { available: true, products: [],
      modules: [{ module: 'importer', errors: 0, errorsUrl: null, lastLine: null, lastLineKnown: true }] } }));

    await openDetails(page);
    for (const cell of ['.pl-errors-cell', '.pl-last-cell']) {
      await expect(detailsRow(page, 'importer').locator(cell)).toHaveText('\u2014');
      await expect(detailsRow(page, 'importer').locator(`${cell} span`)).toHaveAttribute('title', 'Its lines are stored in another product');
    }
  });

  // A saved template reads the grid again quietly; that answer may come after the one the Products tab asked for later.
  test('Errors stay when an older answer for the grid comes late', async ({ adminPage: page }) => {
    let hold = false;
    let release = () => {};
    const held = new Promise<void>(resolve => { release = resolve; });
    let late = 0;
    let asked = 0;
    await page.route('**/ProductLogs/Grid', async route => {
      const response = await route.fetch();
      const wait = hold;
      hold = false;
      if (wait)
        await held;
      await route.fulfill({ response });
      if (wait)
        late++;
    });
    await page.route('**/ProductLogs/Activity*', route => {
      asked++;
      return route.fulfill({ json: { available: true, modules: [], products: [{ productId, errors: 7, errorsUrl: '/logs/x' }] } });
    });

    await page.goto('/ProductLogs');
    await productRow(page).getByRole('button', { name: 'Edit template' }).click();
    await page.locator('#plTree [data-pl-tree-source="importer/requests"]').click();
    hold = true;
    await page.locator('#plCard').getByRole('button', { name: 'Save' }).click();
    await expect.poll(() => hold).toBe(false);

    const before = asked;
    await page.locator('#plTabProducts').click();
    await expect.poll(() => asked).toBe(before + 1); // the rows of the tab's own answer are drawn
    const count = productRow(page).locator('.pl-errors');
    await expect(count).toHaveText('7');
    await count.evaluate(node => node.setAttribute('data-first', 'yes'));

    release();
    await expect.poll(() => late).toBe(1);
    await page.waitForTimeout(300);
    await expect(count).toHaveAttribute('data-first', 'yes');
  });

  test('The products grid keeps the product name and the actions in a narrow window', async ({ adminPage: page }) => {
    await page.setViewportSize({ width: 790, height: 900 });
    await page.goto('/ProductLogs');
    const row = productRow(page);
    await expect(row).toBeVisible();

    // A fixed-layout column without room is a few pixels wide and its text lies over the next one.
    const name = await row.locator('td').first().evaluate(td => ({ width: td.clientWidth, text: td.scrollWidth }));
    expect(name.width).toBeGreaterThan(90);
    expect(name.text).toBeLessThanOrEqual(name.width);

    const card = (await page.locator('.pl-products').boundingBox())!;
    const edit = (await row.getByRole('button', { name: 'Edit template' }).boundingBox())!;
    expect(edit.x + edit.width).toBeLessThanOrEqual(card.x + card.width);
  });

  test('Delete module is in the menu of the card, not in the list', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs');
    await productRow(page).getByRole('button', { name: 'Edit template' }).click();
    const card = page.locator('#plCard');
    const more = card.getByRole('button', { name: /^More actions/ });

    // A module not saved yet has no menu.
    await page.locator('#plAddModule').click();
    await expect(card.getByRole('textbox', { name: 'Module name' })).toBeVisible();
    await expect(more).toHaveCount(0);

    await card.getByRole('textbox', { name: 'Module name' }).fill('billing');
    await card.getByRole('textbox', { name: 'Container name' }).fill('shop-billing');
    await card.getByRole('button', { name: 'Save' }).click();

    const docker = page.locator('#plTree [data-pl-tree-module="billing"]');
    const folder = page.locator('#plTree [data-pl-tree-module="importer"]');
    await expect(docker).toBeVisible();
    await expect(docker.getByRole('button')).toHaveCount(0);
    await expect(folder.getByRole('button')).toHaveText(['+ source']);

    let removals = 0;
    page.on('request', request => {
      if (request.url().includes('/ProductLogs/RemoveTemplateModule'))
        removals++;
    });

    // A refused question deletes nothing: no request is sent.
    const remove = card.getByRole('button', { name: 'Delete module' });
    await expect(remove).toBeHidden();
    await more.click();
    page.once('dialog', dialog => dialog.dismiss());
    await remove.click();
    await more.click();
    await expect(remove).toBeVisible();
    expect(removals).toBe(0);
    await expect(docker).toBeVisible();

    page.once('dialog', dialog => {
      expect(dialog.message()).toContain('Remove the module billing');
      return dialog.accept();
    });
    await remove.click();
    await expect(docker).toHaveCount(0);
    expect(removals).toBe(1);

    // A Folder module has the same menu.
    await page.locator('#plTree [data-pl-tree-source="importer/requests"]').click();
    await more.click();
    await expect(remove).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(remove).toBeHidden();
    await expect(folder).toBeVisible();
  });

  test('New template: the name gets the fixed suffix', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs');
    await page.locator('#plTabTemplates').click();
    await page.locator('#plNew').click();
    await page.getByRole('textbox', { name: 'Template name' }).fill(newTemplate);
    await page.locator('#plNameOk').click();

    await expect(page.locator('#plTemplate')).toHaveValue(`${newTemplate} template`);
    await expect(page.locator('#plUsedBy')).toHaveText('Used by: no product');
  });

  // #2034: the computer's own log is a third place, without a path. A module that reads elsewhere loses its sources when
  // it reads the system log instead, so the page asks first, as Remove does; No keeps the module as it was.
  test('System log: no path field, and a Folder module asks before it loses its sources', async ({ adminPage: page }) => {
    const template = `${newTemplate} template`;
    await page.goto('/ProductLogs');
    await page.locator('#plTabTemplates').click();
    await page.locator('#plTemplate').selectOption(template);

    await page.locator('#plAddModule').click();
    await page.getByRole('textbox', { name: 'Module name' }).fill('importer');
    const kind = page.getByRole('combobox', { name: 'Docker, Folder or System log' });
    await kind.selectOption('folder');
    await page.getByRole('textbox', { name: 'Folder' }).fill('logs');
    await page.getByRole('textbox', { name: 'Name', exact: true }).fill('requests');
    await page.getByRole('textbox', { name: 'Files to read' }).fill('requests-*.log');
    await page.locator('#plCard').getByRole('button', { name: 'Save' }).click();
    const source = page.locator('#plTree [data-pl-tree-source="importer/requests"]');
    await expect(source).toBeVisible();

    await source.click();
    await kind.selectOption('system');
    await expect(page.locator('#plCard')).toContainText("The computer's own log. Linux: the system journal. Windows: Event Log, System and Application.");
    await expect(page.getByRole('textbox', { name: 'Folder' })).toHaveCount(0);

    const asked: string[] = [];
    let accept = false;
    page.on('dialog', dialog => { asked.push(dialog.message()); void (accept ? dialog.accept() : dialog.dismiss()); });

    await page.locator('#plCard').getByRole('button', { name: 'Save' }).click();
    await expect.poll(() => asked.length).toBe(1);
    expect(asked[0]).toBe('Read the system log instead? The module importer loses its source requests.');
    await page.reload();
    await page.locator('#plTabTemplates').click();
    await page.locator('#plTemplate').selectOption(template);
    await expect(source).toBeVisible();

    await source.click();
    await kind.selectOption('system');
    accept = true;
    await page.locator('#plCard').getByRole('button', { name: 'Save' }).click();
    await expect(source).toHaveCount(0);
    await expect(page.locator('#plTree [data-pl-tree-module="importer"]')).toBeVisible();
    expect(asked).toHaveLength(2);
  });
});
