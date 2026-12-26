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
    // #2118, mockup v4 (owner, 2026-12-17): two tabs, Products first, and nothing else.
    await expect(page.locator('#productLogsPage [role="tablist"] .nav-link')).toHaveCount(2);
    await expect(page.locator('#plTabProducts')).toHaveClass(/active/);
    await expect(page.locator('#plProducts')).toBeVisible();
    await expect(page.locator('#plTemplates')).toBeHidden();

    await page.locator('#plTabTemplates').click();
    await expect(page.locator('#plTabTemplates')).toHaveClass(/active/);
    await expect(page.locator('#plTemplates')).toBeVisible();
    await expect(page.locator('#plProducts')).toBeHidden();
  });

  for (const tab of ['store', 'deletion', 'names', 'modules']) {
    test(`The address of the old ${tab} tab opens the page on Products`, async ({ adminPage: page }) => {
      await page.goto(`/ProductLogs?tab=${tab}`);

      await expect(page.locator('#plTabProducts')).toHaveClass(/active/);
      await expect(page.locator('#plProducts')).toBeVisible();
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

    const read = await page.request.get('/ProductLogs/Grid');
    expect(read.status()).toBe(401);
  });
});
