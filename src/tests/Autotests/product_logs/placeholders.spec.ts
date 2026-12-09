import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Locator, type Page } from '@playwright/test';

// #2118: the two simple tabs draw the rest of the first version as placeholders. Each is disabled, carries the class
// pl-not-yet, aria-disabled="true", a title and a visible mark, and a click on it sends nothing to the server. Remove on
// a row a module reported is no placeholder any more: it works (reported_rows.spec.ts); only the example row's stays one.
// Override on a kind an application declares is no placeholder either since part 5d, nor its Switch off since part 5e
// (reported_rows.spec.ts).
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: placeholders of the first version', () => {
  const productName = uniqueName('PlHolder');
  const typeName = `plholder-${Date.now().toString(36)}`;
  let productId = '';

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function write(page: Page, action: string, query: string, data: unknown): Promise<any> {
    const response = await page.request.post(`/ProductLogs/${action}?${query}`, { headers: { RequestVerificationToken: await token(page) }, data });
    expect(response.status(), `${action}: ${await response.text()}`).toBe(200);
    return response.json();
  }

  // Every placeholder in scope is disabled, marked and titled; clicking it sends no request.
  async function expectInert(page: Page, placeholders: Locator): Promise<void> {
    const count = await placeholders.count();
    expect(count).toBeGreaterThan(0);

    const sent: string[] = [];
    const listener = (request: { url(): string }) => { if (request.url().includes('/ProductLogs/')) sent.push(request.url()); };
    page.on('request', listener);

    for (let i = 0; i < count; i++) {
      const placeholder = placeholders.nth(i);
      await expect(placeholder).toHaveAttribute('aria-disabled', 'true');
      await expect(placeholder).toHaveAttribute('title', /\S/);
      await expect(placeholder.locator('.pl-not-yet-mark').first()).toBeVisible();

      if (await placeholder.evaluate(node => node.tagName === 'BUTTON')) {
        await expect(placeholder).toBeDisabled();
        await placeholder.click({ force: true });
      }
    }

    await page.waitForTimeout(300);
    page.off('request', listener);
    expect(sent).toEqual([]);
  }

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await page.goto('/ProductLogs?tab=types');
      await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(typeName)}`, { headers: { RequestVerificationToken: await token(page) } });
      await cleanup.product(page, productName);
    } finally {
      await page.close();
    }
  });

  test('A product of a type with a module and a kind is set up', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    await page.goto('/ProductLogs?tab=types');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;

    const type = await write(page, 'CreateProductType', '', { name: typeName, description: 'Placeholders' });
    await write(page, 'SetProductTypeModules', `name=${encodeURIComponent(typeName)}`, {
      modules: [{ name: 'Worker', kinds: [{ name: 'event', mask: '*.log', parsing: null }] }],
      parsings: [],
      expectedRevision: type.revision,
    });
    await write(page, 'SetProductType', `productId=${productId}`, { productType: typeName });
    const modules = await (await page.request.get(`/ProductLogs/ProductModules?productId=${productId}`)).json();
    await write(page, 'SetProductModules', `productId=${productId}`, { modules: [{ module: 'Worker', folder: 'E:\\Work\\Logs' }], expectedRevision: modules.revision });
  });

  test('Logs of a product: a sample reported row and Open logs are drawn disabled; the working controls stay', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);

    // The administrator's row keeps its working Remove; Open logs next to it is a placeholder.
    const adminRow = page.locator('#plModRows tr').filter({ has: page.locator('input') });
    await expect(adminRow).toHaveCount(1);
    await expect(adminRow.locator('button:not([data-pl-not-yet])', { hasText: 'Remove' })).toBeEnabled();
    await expect(adminRow.locator('button.pl-not-yet', { hasText: 'Open logs' })).toBeDisabled();

    // No module reported its folder here: the example row shows one set by the application, with Remove and Open logs.
    // Its Remove is a placeholder because the example is not stored; a reported row's Remove is not one.
    await expect(page.locator('#plModRows tr[data-pl-reported]')).toHaveCount(0);
    const sample = page.locator('#plModRows tr.pl-not-yet');
    await expect(sample).toHaveCount(1);
    await expect(sample).toContainText('Application');
    await expect(sample).toContainText('not working yet');
    await expect(sample.locator('button.pl-not-yet', { hasText: 'Remove' })).toBeDisabled();
    await expect(sample.locator('button.pl-not-yet', { hasText: 'Open logs' })).toBeDisabled();

    await expectInert(page, page.locator('#pl-pane-modules [data-pl-not-yet]'));
    await expect(page.locator('#plModDirty')).toBeHidden();
    await expect(page.locator('#plModEmpty')).toBeHidden();
  });

  test('Logs of a type: origin marks, counters, product-only modules and Windows events', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();

    // What exists today is set on the type.
    const worker = page.locator('#plKindModules > li').filter({ hasText: 'Worker' });
    await expect(worker.locator('.pl-origin-here')).toHaveCount(2);
    await expect(worker.locator('.pl-not-yet-counters')).toContainText('lines today —');
    await expect(worker.locator('.pl-not-yet-counters')).toContainText('unparsed lines —');

    // The application's sample module is gone (#2118 part 5c): the kinds applications declare are real now
    // (reported_rows.spec.ts), and the rule that a kind set here wins is a hint on the tab.
    const notYet = page.locator('#plKindNotYet');
    await expect(notYet.locator('.pl-origin-application')).toHaveCount(0);
    await expect(page.locator('#plKindOverrideHint')).toContainText('A kind set here wins over a kind of the same name that an application declares for the same module');
    await expect(notYet).toContainText('Modules only on a product');
    const windowsEvents = notYet.locator('li', { hasText: 'Windows events' });
    await expect(windowsEvents).toContainText('not in the first version');
    // Its kind is a sample: marked as an example, with no origin label that could pass for a real one.
    await expect(windowsEvents.locator('li', { hasText: 'system' })).toContainText('example');
    await expect(windowsEvents.locator('.pl-origin')).toHaveCount(0);

    // The kind editor shows the counters of the open kind as placeholders too.
    await worker.getByRole('button', { name: 'event', exact: true }).click();
    await expect(page.locator('#plKindCounters .pl-not-yet-counters')).toBeVisible();

    // Override (part 5d) and Switch off (part 5e) are not drawn as placeholders anywhere on the tab.
    await expect(page.locator('#pl-pane-kinds [data-pl-not-yet]', { hasText: 'Override' })).toHaveCount(0);
    await expect(page.locator('#pl-pane-kinds [data-pl-not-yet]', { hasText: 'Switch off' })).toHaveCount(0);

    await expectInert(page, page.locator('#pl-pane-kinds [data-pl-not-yet]:visible'));
    await expect(page.locator('#plKindDirty')).toBeHidden();
  });
});
