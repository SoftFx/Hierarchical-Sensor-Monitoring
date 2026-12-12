import { test, expect, uniqueName, cleanup } from '../fixtures.ts';
import { testConfig } from '../config.ts';
import { login } from '../login.ts';
import { type Page } from '@playwright/test';

// #2043: the Products and Names tabs of the product logs page. Log names come from outside (any holder of a write login
// can write any name to the store), so a name made of markup must arrive as text; the sources are a whole-list write
// whose 422 keys land on their fields and whose 409 keeps the draft.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: names and sources', () => {
  const productName = uniqueName('PlProduct');
  const otherName = uniqueName('PlOther');
  const deletedName = uniqueName('PlDeleted');
  const markupName = `<img src=x onerror=alert(1)>${Date.now().toString(36)}`;
  let productId = '';

  async function productIdOf(page: Page, name: string): Promise<string> {
    const response = await page.request.get('/ProductLogs/Products');
    expect(response.status()).toBe(200);

    const products = await response.json() as { productId: string; productName: string }[];
    const product = products.find(p => p.productName === name);
    expect(product).toBeTruthy();

    return product!.productId;
  }

  async function openProduct(page: Page): Promise<void> {
    await page.goto(`/ProductLogs?tab=products&product=${encodeURIComponent(productId)}`);
    await expect(page.locator('#plProductName')).toHaveText(productName);
  }

  test.afterAll(async ({ browser }) => {
    const page = await browser.newPage();
    try {
      await login(page, testConfig.admin_user, testConfig.admin_user_password, testConfig.apiUrl);
      await cleanup.product(page, productName);
      await cleanup.product(page, otherName);
      await cleanup.product(page, deletedName);
    } finally {
      await page.close();
    }
  });

  test('The product page links an administrator to the product on the page', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(productName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: productName, exact: true })).toBeVisible();

    productId = await productIdOf(page, productName);

    // The product's page in the tree, opened by its own address; the link sits next to the vmui links.
    await page.goto(`/Home/${productId}`);
    await page.locator('#jstree[aria-busy="false"]').waitFor({ timeout: 15000 });
    await page.locator(`a[id^="administerLogs_"]`).first().click();

    await expect(page).toHaveURL(new RegExp(`/ProductLogs(/Index)?\\?tab=products&product=${productId}`));
    await expect(page.locator('#plProductName')).toHaveText(productName);
    await expect(page.locator('#plProductSelect')).toHaveValue(productId);
  });

  test('A log name made of markup is shown as text, and is removed again', async ({ adminPage: page }) => {
    const dialogs: string[] = [];
    page.on('dialog', async dialog => {
      dialogs.push(`${dialog.type()}: ${dialog.message()}`);
      // The page asks before it removes a name; an alert would be the injected script.
      if (dialog.type() === 'confirm') await dialog.accept(); else await dialog.dismiss();
    });

    await openProduct(page);

    await page.locator('#plNewName').fill(markupName);
    await page.locator('#plAddName').click();

    const row = page.locator('#plNames tr').filter({ hasText: markupName });
    await expect(row).toHaveCount(1);
    await expect(row.locator('td').first()).toHaveText(markupName);
    await expect(page.locator('#plNames img')).toHaveCount(0);

    // The Names tab shows it as text too (hidden in the first version, #2118: opened by its address).
    await page.goto('/ProductLogs?tab=names');
    await expect(page).toHaveURL(/tab=names/);
    const listed = page.locator('#plAllNames tr').filter({ hasText: markupName });
    await expect(listed).toHaveCount(1);
    await expect(page.locator('#pl-pane-names img')).toHaveCount(0);

    // Its product link opens the product on the Products tab.
    await listed.getByRole('link', { name: productName }).click();
    await expect(page.locator('#pl-tab-products')).toHaveClass(/active/);
    await expect(page.locator('#plProductName')).toHaveText(productName);

    await page.locator('#plNames tr').filter({ hasText: markupName }).getByRole('button', { name: 'Remove' }).click();
    await expect(page.locator('#plNames tr').filter({ hasText: markupName })).toHaveCount(0);

    expect(dialogs.filter(d => d.startsWith('alert'))).toEqual([]);
  });

  test('A refused source shows the error on its field; a fixed one is saved and read by the hosts', async ({ adminPage: page }) => {
    await openProduct(page);

    await page.locator('#plNewSourceKind').selectOption('folder');
    await page.locator('#plAddSource').click();
    await page.locator('#plSource0_module').fill('plapp');
    await page.locator('#plSource0_logKind').fill('main');
    await page.locator('#plSource0_path').fill('/var/log/plapp');
    await expect(page.locator('#plSourcesDirty')).toBeVisible();

    // No file mask: the 422 key sources[0].include lands on its field.
    await page.locator('#plSourcesSave').click();
    await expect(page.locator('#plSource0_include')).toHaveClass(/is-invalid/);

    await page.locator('#plSource0_include').fill('*.log');
    await page.locator('#plSourcesSave').click();

    await expect(page.locator('#plSourcesDirty')).toBeHidden();
    await expect(page.locator('#plSource0_include')).not.toHaveClass(/is-invalid/);
    await expect(page.locator('#plEffective')).toContainText('/var/log/plapp');
  });

  test('A draft saved after someone else changed the sources is refused with 409, and the draft is kept', async ({ adminPage: page }) => {
    await openProduct(page);

    await page.locator('#plSource0_logKind').fill('changed-here');

    // Someone else saves the product's sources meanwhile (an empty list), with the page's own antiforgery token.
    const token = await page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
    const other = await page.request.post(`/ProductLogs/SetProductSources?productId=${encodeURIComponent(productId)}`, {
      headers: { RequestVerificationToken: token },
      data: { sources: [] },
    });
    expect(other.status()).toBe(200);

    await page.locator('#plSourcesSave').click();

    await expect(page.locator('#plSourcesConflict')).toBeVisible();
    await expect(page.locator('#plSourcesConflict')).toContainText('Changed by someone else');
    await expect(page.locator('#plSource0_logKind')).toHaveValue('changed-here');

    await page.locator('#plSourcesReload').click();
    await expect(page.locator('#plSourcesConflict')).toBeHidden();
    await expect(page.locator('#plSource0_logKind')).toHaveCount(0);
  });

  test('The conventional root is switched off from the kind select', async ({ adminPage: page }) => {
    await openProduct(page);

    await page.locator('#plNewSourceKind').selectOption('convention:root');
    await page.locator('#plAddSource').click();
    await expect(page.locator('#plSources')).toContainText('id convention:root');
    await expect(page.locator('#plSource0_path')).toHaveCount(0);

    await page.locator('#plSourcesSave').click();
    await expect(page.locator('#plSourcesDirty')).toBeHidden();

    const root = page.locator('#plEffective tr').filter({ hasText: 'convention:root' });
    await expect(root).toHaveCount(1);
    await expect(root.locator('td').last()).toHaveText('no');
  });

  test('A slow answer for the product picked before does not land on the one picked after', async ({ adminPage: page }) => {
    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(otherName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: otherName, exact: true })).toBeVisible();
    const otherId = await productIdOf(page, otherName);

    // The first product is answered with a type and a source of its own (changed in flight), so the page asks for the
    // type next; that request is held until the second product is on the page.
    await page.route(url => url.pathname === '/ProductLogs/Product' && url.searchParams.get('productId') === productId, async route => {
      const response = await route.fetch();
      const json = await response.json();
      json.productType = 'held-type';
      json.sources = [{ id: 'from-first', kind: 'folder', module: 'first', logKind: 'main', path: '/var/log/first', include: ['*.log'], enabled: true }];
      await route.fulfill({ response, json });
    });

    let release: () => void = () => {};
    const held = new Promise<void>(resolve => { release = resolve; });
    let asked: () => void = () => {};
    const typeAsked = new Promise<void>(resolve => { asked = resolve; });

    await page.route(url => url.pathname === '/ProductLogs/ProductType', async route => {
      asked();
      await held;
      await route.continue();
    });

    await page.goto(`/ProductLogs?tab=products&product=${encodeURIComponent(productId)}`);
    await typeAsked;

    await page.locator('#plProductSelect').selectOption(otherId);
    await expect(page.locator('#plProductName')).toHaveText(otherName);

    const typeAnswered = page.waitForResponse(r => new URL(r.url()).pathname === '/ProductLogs/ProductType');
    release();
    await typeAnswered;
    // The held answer is processed within a tick of its arrival; give it ample time to (wrongly) land.
    await page.waitForTimeout(500);

    await expect(page.locator('#plProductSelect')).toHaveValue(otherId);
    await expect(page.locator('#plProductName')).toHaveText(otherName);
    await expect(page.locator('#plSources')).not.toContainText('from-first');
    await expect(page.locator('#plBanner')).toBeHidden();

    // A save goes to the product on the page, with its own (empty) list.
    const save = page.waitForRequest(r => new URL(r.url()).pathname === '/ProductLogs/SetProductSources');
    await page.locator('#plSourcesSave').click();
    const request = await save;

    expect(new URL(request.url()).searchParams.get('productId')).toBe(otherId);
    expect(request.postDataJSON().sources).toEqual([]);
  });

  test('Releasing the names of a deleted product says what the next product of the name can read', async ({ adminPage: page }) => {
    const extraName = `${deletedName}-old`;

    await page.getByRole('link', { name: 'Products' }).click();
    await page.getByRole('link', { name: 'Add product' }).click();
    await page.getByRole('textbox', { name: 'New product name' }).fill(deletedName);
    await page.getByRole('button', { name: 'Add' }).click();
    await expect(page.getByRole('link', { name: deletedName, exact: true })).toBeVisible();
    const deletedId = await productIdOf(page, deletedName);

    // A name of its own puts the product's logs in use, so its names stay reserved after it is deleted.
    await page.goto(`/ProductLogs?tab=products&product=${encodeURIComponent(deletedId)}`);
    await expect(page.locator('#plProductName')).toHaveText(deletedName);
    await page.locator('#plNewName').fill(extraName);
    await page.locator('#plAddName').click();
    await expect(page.locator('#plNames tr').filter({ hasText: extraName })).toHaveCount(1);

    await cleanup.product(page, deletedName);

    const question = `Release 2 name(s) of the deleted product '${deletedName}'?\n\n` +
      "The next product that takes a released name can read the old product's log lines until their retention ends.";
    const row = page.locator('#plOrphanedNames tr').filter({ hasText: extraName });

    const dialogs: string[] = [];
    let accept = false;
    page.on('dialog', async dialog => {
      dialogs.push(dialog.message());
      if (accept) await dialog.accept(); else await dialog.dismiss();
    });

    let releases = 0;
    page.on('request', request => {
      if (new URL(request.url()).pathname === '/ProductLogs/ReleaseOrphanedNames') releases++;
    });

    // The store's setup is played back: no store runs beside the server. The longest retention is named only when every
    // class's is known (an existing store's may not be), and never as a date.
    const classOf = (name: string, retentionDays: number | null) => ({ name, retentionDays, maxDisk: null, nameField: 'product', tenants: [] });
    const cases = [
      { mode: 'bundled', classes: [classOf('short', 60), classOf('long', 365)], says: ' The log store is set to keep lines for up to 365 days.' },
      { mode: 'existing', classes: [classOf('main', 0.5)], says: ' The log store is set to keep lines for up to 1 day.' },
      { mode: 'existing', classes: [classOf('main', 60), classOf('audit', null)], says: '' },
      { mode: 'existing', classes: [classOf('main', null)], says: '' },
      { mode: 'off', classes: [], says: '' },
      { mode: null, classes: [], says: '' }, // the setup could not be read
    ];

    for (const { mode, classes, says } of cases) {
      await page.unroute('**/ProductLogs/Store');
      await page.route('**/ProductLogs/Store', route => mode === null
        ? route.fulfill({ status: 503, contentType: 'application/json', body: '{}' })
        : route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ mode, readPath: 'none', defaultClass: classes[0]?.name ?? null, classes }) }));

      await page.goto('/ProductLogs?tab=names');
      await expect(row).toHaveCount(1);
      await row.getByRole('button', { name: 'Release' }).click();

      expect(dialogs.pop()).toBe(question + says);
      await expect(page.locator('#plNamesBanner')).toBeHidden();
    }

    // Cancelled each time: nothing was sent and the names are still reserved. Confirmed: they are released at once.
    expect(releases).toBe(0);
    await expect(row).toHaveCount(1);

    accept = true;
    await row.getByRole('button', { name: 'Release' }).click();
    await expect(row).toHaveCount(0);
    expect(releases).toBe(1);
  });
});
