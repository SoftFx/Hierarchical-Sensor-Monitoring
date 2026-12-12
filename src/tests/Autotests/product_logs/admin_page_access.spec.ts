import { test, expect } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';

// #2043: the product logs administration page is for administrators only, twice ([AuthorizeIsAdmin] on the controller
// and the service's cookie seam), and every action that is not a GET checks the antiforgery token.
test.describe('Product logs page: access', () => {
  test('An administrator opens the page from the Configuration menu', async ({ adminPage: page }) => {
    await page.locator('#optionsDropdown').click();
    await page.locator('#nav_link_ProductLogs').click();

    await expect(page).toHaveURL(/\/ProductLogs/);
    await expect(page.getByRole('heading', { name: 'Product logs' })).toBeVisible();
    // #2118: the page opens on "Logs of a product", and the tab strip holds the two simple tabs only (owner, 2026-12-12).
    await expect(page.locator('#pl-tab-modules')).toHaveClass(/active/);
    await expect(page.locator('#plModProductSelect')).toBeVisible();
    await expect(page.locator('#plTabs [data-pl-tab]:visible')).toHaveCount(2);
    await expect(page.locator('#plTabs [data-pl-tab]').nth(0)).toHaveAttribute('data-pl-tab', 'modules');
    await expect(page.locator('#plTabs [data-pl-tab]').nth(1)).toHaveAttribute('data-pl-tab', 'kinds');
    for (const hidden of ['products', 'names', 'types', 'hosts'])
      await expect(page.locator(`#pl-tab-${hidden}`), hidden).toBeHidden();

    // The hidden tabs are kept: each opens by its address, and is then in the strip.
    await page.goto('/ProductLogs?tab=products');
    await expect(page.locator('#pl-tab-products')).toBeVisible();
    await expect(page.locator('#pl-tab-products')).toHaveClass(/active/);
    await expect(page.locator('#plProductSelect')).toBeVisible();
    await expect(page).toHaveURL(/tab=products/);
    await expect(page.locator('#pl-tab-names')).toBeHidden();

    // The Store and Deletion tabs left the page (#2034).
    await expect(page.locator('#pl-tab-store')).toHaveCount(0);
    await expect(page.locator('#pl-tab-deletion')).toHaveCount(0);
  });

  test('?tab=names opens the Names tab', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=names');

    await expect(page.locator('#pl-tab-names')).toHaveClass(/active/);
    await expect(page.locator('#pl-pane-names')).toBeVisible();
    await expect(page.locator('#plAllNames tr').first()).toBeVisible();
  });

  for (const tab of ['store', 'deletion']) {
    test(`The address of the removed ${tab} tab opens the page as it opens itself`, async ({ adminPage: page }) => {
      await page.goto(`/ProductLogs?tab=${tab}`);

      await expect(page.locator('#pl-tab-modules')).toHaveClass(/active/);
      await expect(page.locator('#plModProductSelect')).toBeVisible();
    });
  }

  test('The actions of the removed tabs and sections are gone', async ({ adminPage: page }) => {
    for (const action of ['Volumes', 'Deletions', 'ProductTypeSensors']) {
      const response = await page.request.get(`/ProductLogs/${action}`);
      expect(response.status(), action).toBe(404);
    }
  });

  test('A write without the antiforgery token is refused', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs');

    const response = await page.request.post('/ProductLogs/SetFolderTenant?folderId=00000000-0000-0000-0000-000000000001', {
      data: { tenant: '3:7' },
    });

    expect(response.status()).toBe(400);
  });

  test('A viewer has no menu item and is refused the page and its actions', async ({ page }) => {
    await login(page, testConfig.userName1, testConfig.user1password, testConfig.apiUrl);
    await expect(page.getByRole('link', { name: 'Products' })).toBeVisible();

    await page.locator('#optionsDropdown').click();
    await expect(page.getByRole('link', { name: 'Access keys' })).toBeVisible();
    await expect(page.locator('#nav_link_ProductLogs')).toHaveCount(0);

    const response = await page.goto('/ProductLogs');
    expect(response?.status()).toBe(401);

    const read = await page.request.get('/ProductLogs/Products');
    expect(read.status()).toBe(401);
  });
});
