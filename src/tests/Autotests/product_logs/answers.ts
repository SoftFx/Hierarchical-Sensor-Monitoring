import { expect, type Page } from '@playwright/test';

// The answers of the product logs page's actions, played back slow, failed or changed, for any action of the page.

const isOf = (action: string, query: Record<string, string>) => (url: URL) =>
  url.pathname === `/ProductLogs/${action}` && Object.entries(query).every(([key, value]) => url.searchParams.get(key) === value);

export interface HeldAnswer {
  // The page asked: its request is held until one of the two below.
  asked: Promise<void>;
  release: () => void;
  fail: (message: string) => void;
}

// Holds the next answer of the action; the ones after it come as the server gives them.
export async function holdAnswer(page: Page, action: string, query: Record<string, string> = {}): Promise<HeldAnswer> {
  let arrived!: () => void;
  let answer!: (failure: string | null) => void;
  const asked = new Promise<void>(resolve => { arrived = resolve; });
  const answered = new Promise<string | null>(resolve => { answer = resolve; });

  await page.route(isOf(action, query), async route => {
    arrived();
    const failure = await answered;
    await (failure === null ? route.fallback() : route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ message: failure }) }));
  }, { times: 1 });

  return { asked, release: () => answer(null), fail: message => answer(message) };
}

export async function failAnswers(page: Page, action: string, message: string, query: Record<string, string> = {}): Promise<void> {
  await page.route(isOf(action, query), route => route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ message }) }));
}

// The server's answer, changed as another server or other hosts would give it.
export async function changeAnswers(page: Page, action: string, change: (answer: any) => void, query: Record<string, string> = {}): Promise<void> {
  await page.route(isOf(action, query), async route => {
    const response = await route.fetch();
    const answer = await response.json();
    change(answer);
    await route.fulfill({ response, json: answer });
  });
}

// `act` makes the page ask for `action`. Until the answer comes, nothing of the tab can be edited or chosen, and it says it
// works; then, answered or failed, it is usable again.
export async function expectLockedWhile(page: Page, tab: string, action: string, act: () => Promise<void>, failure?: string): Promise<void> {
  const fieldset = page.locator(tab);
  await expect(fieldset).toBeEnabled();
  const answer = await holdAnswer(page, action);
  await act();
  await answer.asked;

  await expect(fieldset, `${action} is on its way`).toHaveAttribute('aria-busy', 'true');
  await expect(fieldset.locator('.pl-busy')).toBeVisible();
  expect(await fieldset.locator('button:enabled, input:enabled, select:enabled, textarea:enabled').count(), `${action}: controls that can be used`).toBe(0);

  if (failure === undefined)
    answer.release();
  else
    answer.fail(failure);

  await expect(fieldset).toBeEnabled();
  await expect(fieldset.locator('.pl-busy')).toBeHidden();
}
