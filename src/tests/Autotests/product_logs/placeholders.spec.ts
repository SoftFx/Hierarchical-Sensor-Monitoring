import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Locator, type Page } from '@playwright/test';

// #2118: the two simple tabs draw the rest of the first version as placeholders, at the places of the owner's prototype
// (Open logs in the product's header, "lines today" in a category's card). Each is disabled, carries the class pl-not-yet,
// aria-disabled="true", a title and one small visible mark, and a click on it sends nothing to the server. Remove on
// a row a module reported is no placeholder: it works (reported_rows.spec.ts).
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

  test('Logs of a product: Open logs is drawn disabled in the header, the working controls stay, and no example row is drawn', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);
    await expect(page.locator('#plModProductType')).toHaveText(typeName);

    // Open logs is one placeholder in the product's header, as in the prototype; the rows have none.
    await expect(page.locator('#plModOpenLogs button.pl-not-yet', { hasText: 'Open logs' })).toBeDisabled();
    await expect(page.locator('#plModOpenLogs .pl-not-yet-mark')).toHaveText('not working yet');
    await expect(page.locator('#plModRows [data-pl-not-yet]')).toHaveCount(0);

    // The administrator's row keeps its working Remove, and its folder is an input of the row.
    const adminRow = page.locator('#plModRows tr').filter({ has: page.locator('input') });
    await expect(adminRow).toHaveCount(1);
    await expect(adminRow.locator('button:not([data-pl-not-yet])', { hasText: 'Remove' })).toBeEnabled();
    await expect(adminRow.locator('input.font-monospace')).toHaveValue('E:\\Work\\Logs');
    await expect(adminRow).toContainText('Entered here');

    // No module reported its folder here: one sentence says that an application can.
    await expect(page.locator('#plModRows tr')).toHaveCount(1);
    await expect(page.locator('#plModNoneReported')).toContainText('ReportLogFolder');

    await expectInert(page, page.locator('#pl-pane-modules [data-pl-not-yet]'));
    await expect(page.locator('#plModDirty')).toBeHidden();
    await expect(page.locator('#plModEmpty')).toBeHidden();
  });

  test('Logs of a type: "lines today" in the category card, and one "Computer logs" line under the tree', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTree')).toBeVisible();
    await expect(page.locator('#plKindTypeBadge')).toHaveText('Product type · 1 product');

    // The tree draws a category set here without an origin badge and without counters: one state at most.
    const worker = page.locator('#plKindModules > li[data-pl-module="Worker"]');
    await expect(worker.locator('[data-pl-kind="event"]')).toBeVisible();
    await expect(worker.locator('.badge, .pl-app-marker, [data-pl-not-yet]')).toHaveCount(0);

    // The kinds applications declare are real (reported_rows.spec.ts), and the rule that a kind set here wins is a hint
    // on the tree's card.
    await expect(page.locator('#plKindOverrideHint')).toContainText('A kind set here wins over a kind of the same name that an application declares for the same module');

    // Mockup v3: system logs belong to the computer, not to a type. One quiet line says so; no Windows events module, no
    // "Modules only on a product".
    const notYet = page.locator('#plKindNotYetBox');
    await expect(notYet.locator('[data-pl-not-yet]')).toHaveCount(1);
    const computer = page.locator('#plKindComputerLogs');
    await expect(computer).toBeVisible();
    await expect(computer).toHaveText(/^Computer logs\s*set on the computer, later$/);
    await expect(computer.locator('.pl-app-marker')).toHaveCount(0);
    await expect(page.locator('#plKindTree')).not.toContainText('Windows events');
    await expect(page.locator('#plKindTree')).not.toContainText('Modules only on a product');

    // The card of the open category shows "lines today" as a dash, a placeholder.
    await worker.getByRole('button', { name: 'event', exact: true }).click();
    await expect(page.locator('#plKindTitle')).toHaveText('Worker / event');
    await expect(page.locator('#plKindCounters .pl-not-yet-counters')).toBeVisible();
    await expect(page.locator('#plKindCounters .pl-not-yet-counters')).toContainText('— lines today');

    // Override (part 5d) and Switch off (part 5e) are not drawn as placeholders anywhere on the tab.
    await expect(page.locator('#pl-pane-kinds [data-pl-not-yet]', { hasText: 'Override' })).toHaveCount(0);
    await expect(page.locator('#pl-pane-kinds [data-pl-not-yet]', { hasText: 'Switch off' })).toHaveCount(0);

    await expectInert(page, page.locator('#pl-pane-kinds [data-pl-not-yet]:visible'));
    await expect(page.locator('#plKindDirty')).toBeHidden();
  });
});
