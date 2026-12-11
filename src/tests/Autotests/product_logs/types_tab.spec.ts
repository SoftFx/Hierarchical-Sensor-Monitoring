import { test, expect } from '../fixtures.ts';
import { type Page } from '@playwright/test';

// #2043, step 8.4: the Product types tab of the product logs page. Every section is a whole-list write with the revision it
// was read at: a 422 key lands on its field, a stale revision shows "Changed by someone else" and keeps the draft. Rule
// values come from administrators and MCP clients, so markup must arrive as text.
test.describe.configure({ mode: 'serial' });

test.describe('Product logs page: product types', () => {
  const typeName = `pltype-${Date.now().toString(36)}`;
  const markup = `<img src=x onerror=alert(1)>${Date.now().toString(36)}`;

  async function token(page: Page): Promise<string> {
    return page.locator('#productLogsPage input[name="__RequestVerificationToken"]').inputValue();
  }

  async function openType(page: Page, section: string): Promise<void> {
    await page.goto(`/ProductLogs?tab=types&type=${encodeURIComponent(typeName)}&section=${section}`);
    await expect(page.locator('#plTypeName')).toHaveText(typeName);
    await expect(page.locator(`#plTypeSections [data-pl-section="${section}"]`)).toHaveClass(/active/);
  }

  function alerts(page: Page): string[] {
    const seen: string[] = [];
    page.on('dialog', async dialog => {
      seen.push(`${dialog.type()}: ${dialog.message()}`);
      // The page asks before it deletes; an alert would be the injected script.
      if (dialog.type() === 'confirm') await dialog.accept(); else await dialog.dismiss();
    });
    return seen;
  }

  test('A type is created, and a parse rule refused on its pattern is saved once fixed', async ({ adminPage: page }) => {
    await page.goto('/ProductLogs?tab=types');
    await page.locator('#plNewTypeName').fill(typeName);
    await page.locator('#plNewTypeDescription').fill('Gateway logs');
    await page.locator('#plCreateType').click();

    await expect(page.locator('#plTypeName')).toHaveText(typeName);
    await expect(page).toHaveURL(new RegExp(`tab=types&type=${typeName}&section=rules`));
    await expect(page.locator('#plTypeSelect')).toHaveValue(typeName);
    const revision = Number(await page.locator('#plTypeRevision').textContent());

    await page.locator('#plAddRule').click();
    await expect(page.locator('[data-pl-rules-dirty]').first()).toBeVisible();
    await page.locator('#plRule0_module').fill('gateway');
    await page.locator('#plRule0_s0_pattern').fill('no named group');

    // The 422 key parsingRules[0].steps[0].pattern lands on the field; nothing is saved.
    await page.locator('#plRulesSave').click();
    await expect(page.locator('#plRule0_s0_pattern')).toHaveClass(/is-invalid/);
    await expect(page.locator('#plSectionRules')).toContainText('named group');
    await expect(page.locator('#plTypeRevision')).toHaveText(String(revision));

    await page.locator('#plRule0_s0_pattern').fill('(?P<level>[A-Z]+) (?P<text>.*)');
    await page.locator('#plRulesSave').click();

    await expect(page.locator('[data-pl-rules-dirty]').first()).toBeHidden();
    await expect(page.locator('#plRule0_s0_pattern')).not.toHaveClass(/is-invalid/);
    await expect(page.locator('#plTypeRevision')).toHaveText(String(revision + 1));

    // Read back from the server: the rule is there with the id the server gave it.
    await openType(page, 'rules');
    await expect(page.locator('#plRule0_module')).toHaveValue('gateway');
    await expect(page.locator('#plRule0_id')).not.toHaveValue('');
  });

  test('A number field refuses what is not a whole number and keeps the draft', async ({ adminPage: page }) => {
    await openType(page, 'sources');

    await page.locator('#plNewTypeSourceKind').selectOption('folder');
    await page.locator('#plAddTypeSource').click();
    await page.locator('#plTSrc0_fingerprintLines').fill('1.5');
    await expect(page.locator('#plTSrc0_fingerprintLines')).toHaveClass(/is-invalid/);

    // The save refuses to send while a field holds what is not in the draft.
    let sent = false;
    page.on('request', request => { if (request.url().includes('/ProductLogs/SetProductTypeSources')) sent = true; });
    await page.locator('#plTypeSourcesSave').click();
    await expect(page.locator('#plTypeSourcesSummary')).toContainText('Correct the marked fields');
    expect(sent).toBe(false);

    await page.locator('#plTSrc0_fingerprintLines').fill('3');
    await expect(page.locator('#plTSrc0_fingerprintLines')).not.toHaveClass(/is-invalid/);
    await page.locator('#plTSrc0_module').fill('gateway');
    await page.locator('#plTSrc0_logKind').fill('main');
    await page.locator('#plTSrc0_path').fill('/var/log/gateway');
    await page.locator('#plTSrc0_include').fill('*.log');
    await page.locator('#plTypeSourcesSave').click();
    await expect(page.locator('#plTypeSourcesDirty')).toBeHidden();

    await openType(page, 'sources');
    await expect(page.locator('#plTSrc0_fingerprintLines')).toHaveValue('3');
  });

  test('Rules saved after someone else changed them show the conflict and keep the draft', async ({ adminPage: page }) => {
    await openType(page, 'rules');
    await page.locator('#plRule0_module').fill('changed-here');

    // Someone else saves the type's rules meanwhile, at the revision they read.
    const read = await (await page.request.get(`/ProductLogs/ProductType?name=${encodeURIComponent(typeName)}`)).json();
    const other = await page.request.post(`/ProductLogs/SetProductTypeRules?name=${encodeURIComponent(typeName)}`, {
      headers: { RequestVerificationToken: await token(page) },
      data: { parsingRules: read.parsingRules, maskingRules: [], classRoutes: [], defaultClass: 'long', expectedRevision: read.revision },
    });
    expect(other.status()).toBe(200);

    await page.locator('#plRulesSave').click();

    await expect(page.locator('#plRulesConflict')).toBeVisible();
    await expect(page.locator('#plRulesConflict')).toContainText('Changed by someone else');
    await expect(page.locator('#plRule0_module')).toHaveValue('changed-here');

    await page.locator('#plRulesReload').click();
    await expect(page.locator('#plRulesConflict')).toBeHidden();
    await expect(page.locator('#plRule0_module')).toHaveValue('gateway');
    await expect(page.locator('#plDefaultClass')).toHaveValue('long');
  });

  test('An editor is locked while its save is in flight, so the answer replaces nothing typed meanwhile', async ({ adminPage: page }) => {
    await openType(page, 'sources');

    // The save is held until the test releases it; the answer then replaces the draft with what the server saved.
    let release: () => void = () => {};
    const released = new Promise<void>(resolve => { release = resolve; });
    const sourcesSave = (url: URL) => url.pathname === '/ProductLogs/SetProductTypeSources';
    await page.route(sourcesSave, async route => { await released; await route.continue(); });

    await page.locator('#plTSrc0_path').fill('/var/log/sent-with-the-save');
    await page.locator('#plTypeSourcesSave').click();

    await expect(page.locator('#plTSrc0_path')).toBeDisabled();
    await expect(page.locator('#plTSrc0_module')).toBeDisabled();
    await expect(page.locator('#plTypeSourcesSave')).toBeDisabled();
    await expect(page.locator('#plAddTypeSource')).toBeDisabled();
    await expect(page.locator('#plTypeSourcesCard')).toHaveAttribute('aria-busy', 'true');

    release();
    await expect(page.locator('#plTypeSourcesDirty')).toBeHidden();
    await page.unroute(sourcesSave);

    // Unlocked again, holding what was sent and nothing else: no edit was taken while the request was out.
    await expect(page.locator('#plTSrc0_path')).toBeEnabled();
    await expect(page.locator('#plTSrc0_path')).toHaveValue('/var/log/sent-with-the-save');
    await expect(page.locator('#plTypeSourcesSave')).toBeEnabled();
    await expect(page.locator('#plTypeSourcesCard')).not.toHaveAttribute('aria-busy', 'true');

    // What is typed after the answer stays in the draft.
    await page.locator('#plTSrc0_path').fill('/var/log/typed-after-the-answer');
    await expect(page.locator('#plTypeSourcesDirty')).toBeVisible();
    await expect(page.locator('#plTSrc0_path')).toHaveValue('/var/log/typed-after-the-answer');
  });

  test('Markup in a rule value is shown as text, and the sensors of a type are gone from the page', async ({ adminPage: page }) => {
    const seen = alerts(page);

    await openType(page, 'rules');
    await page.locator('#plDropField').fill('host');
    await page.locator('#plDropValues').fill(markup);
    await page.locator('#plAddDrop').click();
    await page.locator('#plRulesSave').click();
    await expect(page.locator('[data-pl-rules-dirty]').first()).toBeHidden();

    // Read back: the value is text in its field; no element was made of it.
    await openType(page, 'rules');
    const drop = page.locator('#plDrops tr').filter({ hasText: 'host' });
    await expect(drop).toHaveCount(1);
    await expect(drop.locator('textarea')).toHaveValue(markup);
    await expect(page.locator('#pl-pane-types img')).toHaveCount(0);

    // A link saved before the sensors of a type left the page (#2034) opens the rules.
    await page.goto(`/ProductLogs?tab=types&type=${encodeURIComponent(typeName)}&section=sensors`);
    await expect(page.locator('#plTypeName')).toHaveText(typeName);
    await expect(page.locator('#plTypeSections [data-pl-section]')).toHaveText(['Rules', 'Sources', 'Masking']);
    await expect(page.locator('#plTypeSections [data-pl-section="rules"]')).toHaveClass(/active/);

    expect(seen.filter(d => d.startsWith('alert'))).toEqual([]);
  });

  test('The type is deleted after a confirmation', async ({ adminPage: page }) => {
    const seen = alerts(page);

    await openType(page, 'rules');
    await page.locator('#plTypeDelete').click();

    await expect(page.locator('#plTypeEmpty')).toBeVisible();
    await expect(page.locator(`#plTypeSelect option[value="${typeName}"]`)).toHaveCount(0);
    expect(seen.some(d => d.startsWith('confirm') && d.includes(typeName))).toBe(true);
  });
});
