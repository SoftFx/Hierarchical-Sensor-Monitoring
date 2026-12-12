import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Page } from '@playwright/test';

// #2118, owner 2026-12-12: the first version shows the two simple tabs only. What the simple path needs from the hidden
// tabs has a small place on them: a product type is created on "Logs of a type" and given to a product on "Logs of a
// product", through the same actions the Product types and Products tabs call.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: the two simple tabs', () => {
  const productName = uniqueName('PlSimple');
  const typeName = `plsimple-${Date.now().toString(36)}`;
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

  test('A product type is created on "Logs of a type", and a refused name says why', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    await page.goto('/ProductLogs?tab=kinds');
    const products = await (await page.request.get('/ProductLogs/Products')).json() as { productId: string; productName: string }[];
    productId = products.find(p => p.productName === productName)!.productId;

    await expect(page.locator('#plKindNoType')).toBeVisible();
    await page.locator('#plKindNewTypeToggle').click();

    // A name the server refuses is marked on its field.
    await page.locator('#plKindNewTypeName').fill('Not A Name');
    await page.locator('#plKindCreateType').click();
    await expect(page.locator('#plKindNewTypeName')).toHaveClass(/is-invalid/);

    await page.locator('#plKindNewTypeName').fill(typeName);
    const created = page.waitForResponse(r => r.url().includes('/ProductLogs/CreateProductType'));
    await page.locator('#plKindCreateType').click();
    expect((await created).ok()).toBe(true);

    // The new type is open: its header, an empty tree, and no product yet.
    await expect(page.locator('#plKindTypeSelect')).toHaveValue(typeName);
    await expect(page.locator('#plKindTypeBadge')).toHaveText('Product type · 0 products');
    await expect(page.locator('#plKindTree')).toBeVisible();
    await expect(page.locator('#plKindApplied')).toHaveText('No product has this type yet');

    // A module and a category, saved. "+ Add module" opens the name in place.
    await page.locator('#plKindAddModuleToggle').click();
    await page.locator('#plKindNewModule').fill('Api');
    await page.locator('#plKindAddModule').click();
    await expect(page.locator('#plKindModules > li[data-pl-module="Api"]')).toContainText('No categories, not read');
    await page.locator('#plKindModules > li[data-pl-module="Api"]').getByRole('button', { name: '+ category' }).click();
    await page.locator('#plKindName').fill('event');
    await page.locator('#plKindMask').fill('*.log');
    await expect(page.locator('#plKindTitle')).toHaveText('Api / event');
    const saved = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductTypeModules'));
    await page.locator('#plKindSave').click();
    expect((await saved).ok()).toBe(true);
    await expect(page.locator('#plKindDirty')).toBeHidden();
    await expect(page.locator('#plKindModules [data-pl-kind="event"]')).toBeVisible();
  });

  test('The product gets its type on "Logs of a product", and a module folder', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await expect(page.locator('#plModProductName')).toHaveText(productName);
    await expect(page.locator('#plModProductType')).toHaveText('none');

    await page.locator('#plModTypeChange').click();
    await page.locator('#plModTypeSelect').selectOption(typeName);
    const set = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductType'));
    await page.locator('#plModTypeSet').click();
    expect((await set).ok()).toBe(true);
    await expect(page.locator('#plModProductType')).toHaveText(typeName);
    await expect(page.locator('#plModTypeEdit')).toBeHidden();

    // A folder entered here: a row of the card, saved.
    await page.locator('#plModAdd').click();
    const row = page.locator('#plModRows tr').filter({ has: page.locator('input') });
    await row.locator('input').nth(0).fill('Api');
    await row.locator('input').nth(1).fill('/var/log/pl-simple/api');
    const saved = page.waitForResponse(r => r.url().includes('/ProductLogs/SetProductModules'));
    await page.locator('#plModSave').click();
    expect((await saved).ok()).toBe(true);
    await expect(page.locator('#plModDirty')).toBeHidden();
    await expect(page.locator('#plModRows tr').filter({ has: page.locator('input') })).toContainText('Entered here');

    // The host details under the hosts card say what the server composes for each platform.
    await expect(page.locator('#plModHostDetails')).toBeVisible();
    await page.locator('#plModHostDetails summary').click();
    await expect(page.locator('#plModHostDetailsBody [data-pl-host-platform="linux"]')).toBeVisible();

    // The type's tab counts the product.
    await page.goto('/ProductLogs?tab=kinds');
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await expect(page.locator('#plKindTypeBadge')).toHaveText('Product type · 1 product');
    await expect(page.locator('#plKindApplied')).toHaveText('Applied on 0 of 1 product');
  });

  // Owner, 2026-12-12: one small "Advanced settings" link on each simple tab opens the hidden tab that has the rest.
  test('"Advanced settings" opens the hidden Product types and Products tabs at the chosen type and product', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=kinds');
    await expect(page.locator('#plKindAdvanced')).toBeHidden();
    await page.locator('#plKindTypeSelect').selectOption(typeName);
    await page.locator('#plKindAdvanced').click();
    await expect(page).toHaveURL(new RegExp(`tab=types&type=${typeName}`));
    await expect(page.locator('#pl-tab-types')).toBeVisible();
    await expect(page.locator('#pl-tab-products')).toBeHidden();

    await page.goto('/ProductLogs?tab=modules');
    await page.locator('#plModProductSelect').selectOption(productId);
    await page.locator('#plModAdvanced').click();
    await expect(page).toHaveURL(new RegExp(`tab=products&product=${productId}`));
    await expect(page.locator('#pl-tab-products')).toBeVisible();
    await expect(page.locator('#pl-tab-types')).toBeHidden();
  });
});
