import { test, expect } from '../fixtures.ts';
import { type Page } from '@playwright/test';

// #2043, step 8.4: the Product types tab of the product logs page. Every section is a whole-list write with the revision it
// was read at: a 422 key lands on its field, a stale revision shows "Changed by someone else" and keeps the draft. Rule
// values, sensor and query names come from administrators and MCP clients, so markup must arrive as text; vmui links are
// relative /logs/ paths from the server's answer only.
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
    await page.locator('#plRule0_application').fill('gateway');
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
    await expect(page.locator('#plRule0_application')).toHaveValue('gateway');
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
    await page.locator('#plTSrc0_application').fill('gateway');
    await page.locator('#plTSrc0_log').fill('main');
    await page.locator('#plTSrc0_path').fill('/var/log/gateway');
    await page.locator('#plTSrc0_include').fill('*.log');
    await page.locator('#plTypeSourcesSave').click();
    await expect(page.locator('#plTypeSourcesDirty')).toBeHidden();

    await openType(page, 'sources');
    await expect(page.locator('#plTSrc0_fingerprintLines')).toHaveValue('3');
  });

  test('Rules saved after someone else changed them show the conflict and keep the draft', async ({ adminPage: page }) => {
    await openType(page, 'rules');
    await page.locator('#plRule0_application').fill('changed-here');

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
    await expect(page.locator('#plRule0_application')).toHaveValue('changed-here');

    await page.locator('#plRulesReload').click();
    await expect(page.locator('#plRulesConflict')).toBeHidden();
    await expect(page.locator('#plRule0_application')).toHaveValue('gateway');
    await expect(page.locator('#plDefaultClass')).toHaveValue('long');
  });

  test('A sensor the store refuses shows the refusal on its filter; a change of value kind is refused on its statistic', async ({ adminPage: page }) => {
    await openType(page, 'sensors');

    await page.locator('#plAddSensor').click();
    await page.locator('#plSensor0_name').fill('Errors');
    await page.locator('#plSensor0_filter').fill('level:ERROR');

    // No log store runs here: its dry-run refusal (a 422 under sensors[0].filter) is played back as the server words it.
    const sensorsSave = (url: URL) => url.pathname === '/ProductLogs/SetProductTypeSensors';
    await page.route(sensorsSave, route => route.fulfill({
      status: 422,
      json: {
        error: 'validation_failed',
        message: 'The request has invalid fields.',
        details: { 'sensors[0].filter': ['The log store refused the query of this sensor: cannot parse `query` arg: unexpected token'] },
      },
    }));
    await page.locator('#plSensorsSave').click();
    await expect(page.locator('#plSensor0_filter')).toHaveClass(/is-invalid/);
    await expect(page.locator('#plSensorsCard')).toContainText('The log store refused the query of this sensor');
    await expect(page.locator('#plSensorsDirty')).toBeVisible();
    await page.unroute(sensorsSave);

    // The server's own check of a filter: no pipe.
    await page.locator('#plSensor0_filter').fill('level:ERROR | stats count()');
    await page.locator('#plSensorsSave').click();
    await expect(page.locator('#plSensorsCard')).not.toContainText('The log store refused');
    await expect(page.locator('#plSensor0_filter')).toHaveClass(/is-invalid/);
    await expect(page.locator('#plSensorsCard')).toContainText('|');

    await page.locator('#plSensor0_filter').fill('level:ERROR');
    await page.locator('#plSensorsSave').click();
    await expect(page.locator('#plSensorsDirty')).toBeHidden();
    await expect(page.locator('#plSensorsResult')).toContainText('Saved');

    // A count saved under a name stays a count: an average under the same name is refused under the statistic.
    await page.locator('#plSensor0_stat').selectOption('avg');
    await page.locator('#plSensor0_field').fill('duration');
    await page.locator('#plSensorsSave').click();
    await expect(page.locator('#plSensor0_stat')).toHaveClass(/is-invalid/);
    await expect(page.locator('#plSensorsCard')).toContainText('Rename it');
  });

  test('A saved query is saved, and only a /logs/ path from the answer becomes a vmui link', async ({ adminPage: page }) => {
    await openType(page, 'queries');

    await page.locator('#plAddQuery').click();
    await page.locator('#plQuery0_name').fill('Errors by host');
    await page.locator('#plQuery0_query').fill('level:ERROR | stats by (host) count()');
    await page.locator('#plQueriesSave').click();

    await expect(page.locator('#plQueriesDirty')).toBeHidden();
    await expect(page.locator('#plQueriesResult')).toContainText('Saved');

    await openType(page, 'queries');
    await expect(page.locator('#plQuery0_name')).toHaveValue('Errors by host');
    await expect(page.locator('#plQuery0_id')).toHaveValue('query-1');

    // The links of a product of the type, as the server would answer with a bundled store: only the relative /logs/ path
    // is linked; a script or another origin is shown without a link.
    await page.locator('#plQueryLinksProduct').evaluate(select => {
      const option = document.createElement('option');
      option.value = '00000000-0000-0000-0000-000000000001';
      option.textContent = 'a product';
      select.appendChild(option);
      (select as HTMLSelectElement).value = option.value;
    });
    await page.route(url => url.pathname === '/ProductLogs/ProductQueryLinks', route => route.fulfill({
      json: {
        productId: '00000000-0000-0000-0000-000000000001',
        productType: typeName,
        queries: [{
          id: 'query-1', name: markup, links: [
            { class: 'short', tenant: '0:0', scope: 'product', query: 'product:="a" (level:ERROR)', path: '/logs/short/select/vmui/#/?query=x' },
            { class: 'long', tenant: '0:0', scope: 'type', query: 'level:ERROR', path: 'javascript:alert(1)' },
            { class: 'other', tenant: '7:3', scope: 'product', query: 'x', path: 'https://evil.example/logs/short/' },
          ],
        }],
      },
    }));
    await page.locator('#plQueryLinksShow').click();

    const rows = page.locator('#plQueryLinks tr');
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(0).getByRole('link', { name: 'Open in vmui' })).toHaveAttribute('href', '/logs/short/select/vmui/#/?query=x');
    await expect(rows.nth(1).getByRole('link')).toHaveCount(0);
    await expect(rows.nth(2).getByRole('link')).toHaveCount(0);
    await expect(rows.nth(1)).toContainText('type');
    await expect(rows.nth(0).locator('td').first()).toHaveText(markup);
    await expect(page.locator('#plQueryLinks img')).toHaveCount(0);
  });

  test('An editor is locked while its save is in flight, so the answer replaces nothing typed meanwhile', async ({ adminPage: page }) => {
    await openType(page, 'sensors');

    // The save is held until the test releases it; the answer then replaces the draft with what the server saved.
    let release: () => void = () => {};
    const released = new Promise<void>(resolve => { release = resolve; });
    const sensorsSave = (url: URL) => url.pathname === '/ProductLogs/SetProductTypeSensors';
    await page.route(sensorsSave, async route => { await released; await route.continue(); });

    await page.locator('#plSensor0_description').fill('Sent with the save');
    await page.locator('#plSensorsSave').click();

    await expect(page.locator('#plSensor0_description')).toBeDisabled();
    await expect(page.locator('#plSensor0_name')).toBeDisabled();
    await expect(page.locator('#plSensorsSave')).toBeDisabled();
    await expect(page.locator('#plAddSensor')).toBeDisabled();
    await expect(page.locator('#plSensorsCard')).toHaveAttribute('aria-busy', 'true');

    release();
    await expect(page.locator('#plSensorsResult')).toContainText('Saved');
    await page.unroute(sensorsSave);

    // Unlocked again, holding what was sent and nothing else: no edit was taken while the request was out.
    await expect(page.locator('#plSensor0_description')).toBeEnabled();
    await expect(page.locator('#plSensor0_description')).toHaveValue('Sent with the save');
    await expect(page.locator('#plSensorsSave')).toBeEnabled();
    await expect(page.locator('#plSensorsDirty')).toBeHidden();
    await expect(page.locator('#plSensorsCard')).not.toHaveAttribute('aria-busy', 'true');

    // What is typed after the answer stays in the draft.
    await page.locator('#plSensor0_description').fill('Typed after the answer');
    await expect(page.locator('#plSensorsDirty')).toBeVisible();
    await expect(page.locator('#plSensor0_description')).toHaveValue('Typed after the answer');
  });

  test('Markup in a rule value and a query name is shown as text', async ({ adminPage: page }) => {
    const seen = alerts(page);

    await openType(page, 'rules');
    await page.locator('#plDropField').fill('host');
    await page.locator('#plDropValues').fill(markup);
    await page.locator('#plAddDrop').click();
    await page.locator('#plRulesSave').click();
    await expect(page.locator('[data-pl-rules-dirty]').first()).toBeHidden();

    await openType(page, 'queries');
    await page.locator('#plQuery0_name').fill(markup);
    await page.locator('#plQueriesSave').click();
    await expect(page.locator('#plQueriesDirty')).toBeHidden();

    // Read back: the value and the name are text in their fields and headers; no element was made of them.
    await openType(page, 'rules');
    const drop = page.locator('#plDrops tr').filter({ hasText: 'host' });
    await expect(drop).toHaveCount(1);
    await expect(drop.locator('textarea')).toHaveValue(markup);
    await expect(page.locator('#pl-pane-types img')).toHaveCount(0);

    await page.locator('#plTypeSections [data-pl-section="queries"]').click();
    await expect(page).toHaveURL(/section=queries/);
    await expect(page.locator('#plQueries .fw-medium').first()).toHaveText(markup);
    await expect(page.locator('#pl-pane-types img')).toHaveCount(0);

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
