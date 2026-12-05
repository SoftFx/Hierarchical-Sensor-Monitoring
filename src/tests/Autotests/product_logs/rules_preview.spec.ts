import { test, expect } from '../fixtures.ts';
import { type Page } from '@playwright/test';

// #2043, step 8.5: the rules preview of the Product types tab. The draft on the page (saved or not) runs over pasted lines;
// the answer is the masked message, the fields and the class of each line, shown as text: a line is data from anywhere,
// so a line made of markup must arrive as text. The rules editor is locked while the preview is out, like a save.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: rules preview', () => {
  const typeName = `plprev-${Date.now().toString(36)}`;
  const markup = `<img src=x onerror=alert(1)>user=eve-${Date.now().toString(36)}`;

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function openRules(page: Page): Promise<void> {
    await page.goto(`/ProductLogs?tab=types&type=${encodeURIComponent(typeName)}&section=rules`);
    await expect(page.locator('#plTypeName')).toHaveText(typeName);
  }

  function alerts(page: Page): string[] {
    const seen: string[] = [];
    page.on('dialog', async dialog => {
      seen.push(`${dialog.type()}: ${dialog.message()}`);
      await dialog.dismiss();
    });
    return seen;
  }

  test('A draft is previewed against pasted lines, and a line made of markup shows as text', async ({ adminPage: page }) => {
    const seen = alerts(page);

    await page.goto('/ProductLogs?tab=types');
    const created = await page.request.post('/ProductLogs/CreateProductType', {
      headers: { RequestVerificationToken: await token(page) },
      data: { name: typeName, description: 'Preview spec' },
    });
    expect(created.status()).toBe(200);

    await openRules(page);
    const revision = await page.locator('#plTypeRevision').textContent();

    // A draft rule, not saved: the preview runs it all the same.
    await page.locator('#plAddRule').click();
    await page.locator('#plRule0_s0_pattern').fill('user=(?P<user>[a-z]+)');

    await page.locator('#plPreviewApplication').fill('gateway');
    await page.locator('#plPreviewLog').fill('main');
    await page.locator('#plPreviewLines').fill(`user=bob {"token":"hunter2-secret-value"}\n${markup}`);

    const answered = page.waitForResponse(r => r.url().includes('/ProductLogs/PreviewProductTypeRules'));
    await page.locator('#plPreviewRun').click();
    expect((await answered).status()).toBe(200);

    const results = page.locator('#plPreviewResults');
    await expect(results.locator('[data-pl-preview-line]')).toHaveCount(2);
    await expect(page.locator('#plPreviewSummary')).toContainText('2 lines previewed');
    await expect(page.locator('#plPreviewSummary')).toContainText('approximation');

    const first = results.locator('[data-pl-preview-line="0"]');
    await expect(first.locator('[data-pl-preview-fields]')).toContainText('"user": "bob"');
    await expect(first).toContainText('gateway / main');
    await expect(first).toContainText('parsing');
    // The credential no rule masks is redacted in the answer, and said so.
    await expect(first).toContainText('redacted by the preview');
    await expect(results).not.toContainText('hunter2-secret-value');

    // The markup line is text: its message is shown as typed, no element is made of it, no script ran.
    const second = results.locator('[data-pl-preview-line="1"]');
    await expect(second.locator('[data-pl-preview-message]')).toHaveText(markup);
    await expect(second.locator('[data-pl-preview-fields]')).toContainText(`"user": "eve"`);
    await expect(results.locator('img')).toHaveCount(0);
    expect(seen).toEqual([]);

    // Nothing was saved: the draft is still dirty at the same revision.
    await expect(page.locator('[data-pl-rules-dirty]').first()).toBeVisible();
    await expect(page.locator('#plTypeRevision')).toHaveText(revision ?? '');
    await page.screenshot({ path: test.info().outputPath('rules-preview.png'), fullPage: true });
  });

  test('The rules editor is locked while the preview is out', async ({ adminPage: page }) => {
    await openRules(page);
    await page.locator('#plPreviewLines').fill('user=bob');

    let release: () => void = () => {};
    const held = new Promise<void>(resolve => { release = resolve; });

    await page.route('**/ProductLogs/PreviewProductTypeRules**', async route => {
      await held;
      await route.continue();
    });

    await page.locator('#plPreviewRun').click();

    await expect(page.locator('#plSectionRules')).toHaveAttribute('aria-busy', 'true');
    await expect(page.locator('#plPreviewRun')).toBeDisabled();
    await expect(page.locator('#plPreviewLines')).toBeDisabled();
    await expect(page.locator('#plRulesSave')).toBeDisabled();
    await expect(page.locator('#plAddRule')).toBeDisabled();

    release();

    await expect(page.locator('#plPreviewResults [data-pl-preview-line]')).toHaveCount(1);
    await expect(page.locator('#plSectionRules')).not.toHaveAttribute('aria-busy', 'true');
    await expect(page.locator('#plPreviewRun')).toBeEnabled();
    await expect(page.locator('#plPreviewLines')).toBeEnabled();
    await page.unroute('**/ProductLogs/PreviewProductTypeRules**');
  });

  test('More than 50 lines are refused on the page, and an over-long line is the server\'s error on the lines', async ({ adminPage: page }) => {
    await openRules(page);

    let sent = false;
    page.on('request', request => { if (request.url().includes('/ProductLogs/PreviewProductTypeRules')) sent = true; });

    await page.locator('#plPreviewLines').fill(Array.from({ length: 51 }, (_, i) => `line ${i}`).join('\n'));
    await page.locator('#plPreviewRun').click();
    await expect(page.locator('#plTypeSummary')).toContainText('At most 50 lines');
    expect(sent).toBe(false);

    await page.locator('#plPreviewLines').fill('x'.repeat(32 * 1024 + 1));
    await page.locator('#plPreviewRun').click();
    await expect(page.locator('#plTypeSummary')).toContainText('lines[0].message');
    await expect(page.locator('#plPreviewResults [data-pl-preview-line]')).toHaveCount(0);
  });

  test('The type is deleted', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=types');
    const deleted = await page.request.post(`/ProductLogs/DeleteProductType?name=${encodeURIComponent(typeName)}`, {
      headers: { RequestVerificationToken: await token(page) },
    });
    expect(deleted.status()).toBe(200);
  });
});
