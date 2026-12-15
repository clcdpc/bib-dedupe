const { before, after, test } = require('node:test');
const assert = require('node:assert/strict');
const { chromium, firefox } = require('playwright');
const engine = process.env.BROWSER === 'firefox' ? firefox : chromium;
const baseURL = 'http://127.0.0.1:5180';
const countUrl = '/library/Decisions/PendingCount';
const signOutUrl = '/library/Account/SignOut';
let browser;
before(async () => { browser = await engine.launch(); });
after(async () => { await browser.close(); });

async function setup(t, path = '/library/review/1/2') {
  const headers = { 'X-Test-Reviewer': crypto.randomUUID() + '@example.test',
    'X-Test-Holdings-1': 'empty', 'X-Test-Holdings-2': 'empty' };
  const context = await browser.newContext({ baseURL, extraHTTPHeaders: headers });
  context.setDefaultTimeout(6000);
  const errors = [];
  const posts = [];
  context.on('request', r => {
    if (r.url().endsWith(signOutUrl) && r.method() === 'POST') posts.push(r);
  });
  context.on('page', page => {
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
    page.on('dialog', async dialog => {
      if (!page.expectedDialog) errors.push('Unexpected ' + dialog.type() + ' at ' + page.url());
      else page.expectedDialog.push(dialog.type());
      if (page.traversing) await dialog.accept();
      else await dialog.dismiss();
    });
  });
  t.after(async () => {
    await context.close();
    assert.deepEqual(errors, []);
  });
  const page = await context.newPage();
  await page.goto(path);
  return { page, context, headers, posts, errors };
}

const signOut = page => page.getByRole('button', { name: 'Sign out', exact: true });
const dialog = page => page.getByRole('dialog', { name: /sign out/i });
const review = page => dialog(page).getByRole('link', { name: 'Review decisions' });
const anyway = page => dialog(page).getByRole('button', { name: 'Sign out anyway' });
const menu = (page, name) => page.locator('.menu').getByRole('link', { name });
const navigate = (page, action) => Promise.all([page.waitForEvent('load'), action()]);
const click = (page, link) => navigate(page, () => link.click());
const save = (page, action = 'NotDuplicate') => click(page, page.locator('.controls [data-action="' + action + '"]'));

async function flag(page, id) {
  await page.getByRole('button', { name: 'Flag for deletion review for Bib ' + id }).click();
  await page.getByText('Flagged for deletion review', { exact: true }).nth(id - 1).waitFor();
}

// Reload exercises the browser's own confirmation. Never dispatch a synthetic unload.
async function native(page, expected = true) {
  await page.keyboard.press('a');
  const url = page.url();
  const seen = page.expectedDialog = [];
  try {
    if (expected) {
      await Promise.all([page.waitForEvent('dialog'), page.evaluate(() => location.reload())]);
    } else {
      await page.reload();
    }
  } finally {
    delete page.expectedDialog;
  }
  assert.deepEqual(seen, expected ? ['beforeunload'] : [], url);
  await page.waitForLoadState();
  assert.equal(page.url(), url);
}

test('pending count requires a reviewer, is private and never cached', async t => {
  const { context } = await setup(t);
  const response = await context.request.get(countUrl + '?email=other');
  assert.deepEqual(await response.json(), { count: 0 });
  assert.match(response.headers()['cache-control'], /no-store/);
  for (const [email, status] of [['anonymous', 401], ['denied', 403]]) {
    assert.equal((await context.request.get(countUrl, { headers: { 'X-Test-Reviewer': email } })).status(), status);
  }
  assert.equal((await context.request.post(signOutUrl)).status(), 400);
  assert.equal((await context.request.get(signOutUrl)).status(), 405);
});

for (const withFlags of [false, true]) {
  test('empty executable queue exits directly, flags=' + withFlags, async t => {
    const { page, posts } = await setup(t);
    if (withFlags) await flag(page, 1);
    await native(page, false);
    await click(page, signOut(page));
    await page.getByText('Log in').waitFor();
    assert.equal(posts.length, 1);
  });
}

test('mixed queue, Escape, review and exactly one confirmed POST preserve saved decisions', async t => {
  const { page, context, headers, posts } = await setup(t);
  await flag(page, 1);
  await flag(page, 2);
  await save(page);
  await native(page);
  await native(page);
  await signOut(page).focus();
  await page.keyboard.press('Enter');
  await review(page).waitFor();
  assert.match(await dialog(page).innerText(), /1 decision waiting to be submitted/);
  assert.match(await dialog(page).innerText(), /remain saved.*sign back in/s);
  assert.ok(await review(page).evaluate(el => el === document.activeElement));
  await page.keyboard.press('Escape');
  await dialog(page).waitFor({ state: 'hidden' });
  assert.ok(await signOut(page).evaluate(el => el === document.activeElement));
  await native(page);
  await signOut(page).click();
  await click(page, review(page));
  assert.equal(new URL(page.url()).pathname, '/library/Decisions');
  assert.equal(await page.locator('#decision-table tbody tr').count(), 1);
  assert.equal(await page.locator('#deletion-review-flags li').count(), 2);
  assert.equal(posts.length, 0);
  await native(page);
  let checks = 0;
  await page.route('**/PendingCount', route => { checks++; return route.continue(); });
  await signOut(page).evaluate(button => { button.click(); button.click(); });
  await anyway(page).waitFor();
  assert.equal(checks, 1);
  await navigate(page, () => anyway(page).evaluate(b => { b.click(); b.click(); }));
  await page.getByText('Log in').waitFor();
  assert.equal(posts.length, 1);
  assert.match(posts[0].postData(), /__RequestVerificationToken=/);
  assert.equal((await context.request.get(countUrl)).status(), 401);
  await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Login': 'true' });
  await click(page, page.getByText('Log in'));
  await click(page, menu(page, 'Decisions'));
  assert.equal(await page.locator('#decision-table tbody tr').count(), 1);
  await native(page);
});

test('filters, rows, controls, re-review, flag removal and queue removal preserve exit protection', async t => {
  const { page } = await setup(t);
  await flag(page, 1);
  await save(page, 'Skip');
  await native(page);
  await click(page, menu(page, 'Pair List'));
  await native(page);
  await navigate(page, () => page.locator('#tom').selectOption({ index: 1 }));
  await native(page);
  await click(page, page.getByText('Clear filters'));
  await native(page);
  // The sample Pair List still includes the queued first row.
  await click(page, page.locator('.pairs-row').nth(1).locator('.work-title').first());
  assert.equal(new URL(page.url()).pathname, '/library/review/3/4');
  await native(page);
  await click(page, menu(page, 'Batch History'));
  await native(page);
  await click(page, menu(page, 'Current Pair'));
  await native(page);
  await save(page);
  await signOut(page).click();
  await dialog(page).waitFor();
  assert.match(await dialog(page).innerText(), /2 decisions waiting/);
  await dialog(page).getByRole('button', { name: 'Close' }).click();
  await native(page);
  await click(page, menu(page, 'Decisions'));
  await click(page, page.locator('.review-btn').first());
  await native(page);
  await save(page, 'Skip');
  await native(page);
  await click(page, page.locator('#deletion-review-flags button').first());
  await native(page);
  for (const left of [1, 0]) {
    await page.locator('.remove-form button').first().click();
    await page.waitForFunction(n => document.querySelectorAll('.remove-form').length === n, left);
    await native(page, left > 0);
  }
});

test('filters on bookmarked Pair List routes bypass only that navigation', async t => {
  const { page: editor, context } = await setup(t);
  await save(editor);
  const page = await context.newPage();
  await page.goto('/library/Pairs/Index#filters');
  await native(page);
  await navigate(page, () => page.locator('#tom').selectOption({ index: 1 }));
  await native(page);
});

test('another tab follows save, remove and submit, and a different reviewer remains empty', async t => {
  const { page, context } = await setup(t);
  const other = await context.newPage();
  await other.goto('/library/Pairs');
  const different = await context.newPage();
  await different.setExtraHTTPHeaders({ 'X-Test-Reviewer': 'different@example.test' });
  await different.goto('/library/Decisions');
  async function change(action, count) {
    const [response] = await Promise.all([other.waitForResponse('**/PendingCount'), action()]);
    assert.deepEqual(await response.json(), { count });
    await native(other, count > 0);
  }
  await change(() => save(page), 1);
  await native(different, false);
  await signOut(other).click();
  await review(other).waitFor();
  assert.match(await dialog(other).innerText(), /1 decision waiting/);
  await other.keyboard.press('Escape');
  await click(page, menu(page, 'Decisions'));
  await change(() => page.locator('.remove-form button').click(), 0);
  await click(page, menu(page, 'Pair List'));
  await click(page, page.locator('.review-btn').first());
  await change(() => save(page), 1);
  await click(page, menu(page, 'Decisions'));
  await page.locator('#submit-decisions').click();
  await change(() => click(page, page.locator('#confirm-submit')), 0);
  await native(page, false);
});

test('new tabs, modified clicks and cancelled or external navigation never consume protection', async t => {
  const { page, context } = await setup(t);
  await flag(page, 1);
  await save(page);
  async function popup(link, options = {}) {
    const [opened] = await Promise.all([context.waitForEvent('page'), link.first().click(options)]);
    await opened.waitForLoadState();
    await opened.close();
    await native(page);
  }
  await popup(page.locator('#leftDiv a'));
  await popup(page.locator('#leftDiv .sf a'), { modifiers: ['Control'] });
  await popup(menu(page, 'Batch History'), { button: 'middle' });
  await popup(menu(page, 'Decisions'), { modifiers: ['Control'] });
  await click(page, menu(page, 'Pair List'));
  await popup(page.locator('.bib-id-link'));
  await menu(page, 'Batch History').evaluate(link => link.onclick = e => e.preventDefault());
  await menu(page, 'Batch History').click();
  await native(page);
  await click(page, menu(page, 'Decisions'));
  await popup(page.locator('#decision-table .bib-id-link'));
  await popup(page.locator('#deletion-review-flags .bib-id-link'));
  const external = page.locator('#decision-table .bib-id-link').first();
  await external.evaluate(el => el.removeAttribute('target'));
  const seen = page.expectedDialog = [];
  await external.click();
  assert.deepEqual(seen, ['beforeunload']);
  delete page.expectedDialog;
  await native(page);
});

test('Review again and a cancelled tab close preserve the original decision', async t => {
  const { page, context } = await setup(t);
  await save(page);
  await click(page, page.getByRole('button', { name: 'Review again' }));
  assert.equal(await page.locator('.page').getAttribute('data-re-review'), 'true');
  await page.keyboard.press('a');
  const seen = page.expectedDialog = [];
  await Promise.all([page.waitForEvent('dialog'), page.close({ runBeforeUnload: true })]);
  delete page.expectedDialog;
  assert.deepEqual(seen, ['beforeunload']);
  assert.deepEqual(await (await context.request.get(countUrl)).json(), { count: 1 });
  await native(page);
});

test('a queue emptied in another tab closes the pending dialog without signing out', async t => {
  const { page, context, posts } = await setup(t);
  await save(page);
  const other = await context.newPage();
  await other.goto('/library/Decisions');
  await signOut(page).click();
  await review(page).waitFor();
  await other.locator('.remove-form button').click();
  await dialog(page).waitFor({ state: 'hidden' });
  assert.equal(posts.length, 0);
  assert.ok(await signOut(page).evaluate(b => b === document.activeElement));
  await native(page, false);
});

test('sign-out checks the actual queue even when another tab cannot broadcast', async t => {
  const { page, context, posts } = await setup(t);
  const other = await context.newPage();
  await other.addInitScript(() => { delete window.BroadcastChannel; });
  await other.goto('/library/Pairs');
  await save(page);
  assert.equal(await other.locator('.menu .badge').textContent(), '0');
  await signOut(other).click();
  await review(other).waitFor();
  assert.match(await dialog(other).innerText(), /1 decision waiting/);
  await other.keyboard.press('Escape');
  await click(page, menu(page, 'Decisions'));
  await page.locator('.remove-form button').click();
  await page.locator('.remove-form').waitFor({ state: 'detached' });
  await click(other, signOut(other));
  await other.getByText('Log in').waitFor();
  assert.equal(posts.length, 1);
});

test('failed count checks explain uncertainty without trapping a reviewer', async t => {
  const { page, posts } = await setup(t);
  await save(page);
  await page.route('**/PendingCount', r => r.fulfill({ json: {} }));
  await signOut(page).click();
  await dialog(page).waitFor();
  assert.match(await dialog(page).innerText(), /could not confirm/i);
  assert.match(await dialog(page).innerText(), /1 decision/);
  await page.keyboard.press('Escape');
  await native(page);
  await signOut(page).click();
  await click(page, anyway(page));
  assert.equal(posts.length, 1);
});

test('late refresh cannot overwrite a newer count and sign-out rechecks stale zero', async t => {
  const { page } = await setup(t);
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  let requests = 0;
  await page.route('**/PendingCount', async route => {
    const first = ++requests === 1;
    if (first) await gate;
    await route.fulfill({ json: { count: first ? 0 : 3 } });
  });
  await Promise.all([page.waitForRequest('**/PendingCount'), page.evaluate(() => window.dispatchEvent(new Event('focus')))]);
  await signOut(page).click();
  await review(page).waitFor();
  const late = page.waitForResponse('**/PendingCount');
  release();
  await (await late).finished();
  assert.match(await dialog(page).innerText(), /3 decisions waiting/);
  await page.keyboard.press('Escape');
  await native(page);
});

test('a slow sign-out cannot send a second POST or reopen the confirmation', async t => {
  const { page, posts } = await setup(t);
  await save(page);
  await signOut(page).click();
  // Hold the real request past the previous five-second unlock.
  await page.route('**/Account/SignOut', async route => {
    await new Promise(resolve => setTimeout(resolve, 7000));
    await route.continue();
  }, { times: 1 });
  await anyway(page).evaluate(button => {
    button.click();
    setTimeout(() => document.querySelector('.signout').click(), 5300);
    setTimeout(() => {
      if (button.getClientRects().length) button.click();
    }, 6000);
  });
  await page.getByText('Log in').waitFor({ timeout: 12000 });
  assert.equal(posts.length, 1);
});

test('cancelled and interrupted sign-out leave the next exit protected', async t => {
  const { page, posts } = await setup(t);
  await save(page);
  await signOut(page).click();
  await anyway(page).waitFor();
  await page.evaluate(() => window.addEventListener('submit', e => e.preventDefault(), { once: true }));
  await anyway(page).click();
  await native(page);
  assert.equal(posts.length, 0);
  await page.route('**/Account/SignOut', route => route.fulfill({ status: 204 }), { times: 2 });
  for (const attempt of [1, 2]) {
    await signOut(page).click();
    const [response] = await Promise.all([page.waitForResponse('**/Account/SignOut'), anyway(page).click()]);
    assert.equal(response.status(), 204);
    await page.getByText('Could not confirm sign-out.', { exact: false }).waitFor();
    assert.equal(posts.length, attempt);
    await native(page);
  }
  await signOut(page).click();
  await click(page, anyway(page));
  await page.getByText('Log in').waitFor();
  assert.equal(posts.length, 3);
});

test('failed mutation and submission retain the queued decision and the warning', async t => {
  const { page, errors } = await setup(t);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  for (const action of ['Remove', 'Submit']) {
    await page.route('**/Decisions/' + action, r => r.fulfill({ status: 409, json: { error: 'Queue changed' } }));
  }
  await page.locator('.remove-form button').click();
  await page.getByText('Queue changed').waitFor();
  await native(page);
  await page.locator('#submit-decisions').click();
  await page.locator('#confirm-submit').click();
  await page.locator('#submitModal').getByText('Queue changed').waitFor();
  await page.keyboard.press('Escape');
  await native(page);
  assert.equal(await page.locator('.remove-form').count(), 1);
  assert.ok(errors.every(msg => /409/.test(msg)));
  errors.length = 0;
});

test('history restoration and Reload Review restore protection', async t => {
  const { page, errors } = await setup(t);
  await save(page);
  await click(page, menu(page, 'Pair List'));
  for (const direction of ['goBack', 'goForward']) {
    await page.keyboard.press('a');
    const seen = page.expectedDialog = [];
    page.traversing = true;
    await page[direction]();
    page.traversing = false;
    delete page.expectedDialog;
    assert.ok(seen.every(type => type === 'beforeunload'));
    await native(page);
  }
  await page.route('**/marc-comparison.js*', r => r.fulfill({ contentType: 'application/javascript', body: '' }), { times: 1 });
  await click(page, page.locator('.review-btn').first());
  await click(page, page.getByText('Reload Review'));
  await page.locator('.marc-table').first().waitFor();
  assert.match(errors.shift(), /MARC comparison initialization failed/);
  await native(page);
});

test('the last-action notification cannot cover sign-out controls', async t => {
  const { page } = await setup(t);
  await save(page);
  await page.setViewportSize({ width: 320, height: 230 });
  await page.locator('.action-toast.show').waitFor();
  await signOut(page).focus();
  await page.keyboard.press('Enter');
  await review(page).waitFor();
  assert.ok(await review(page).evaluate(link => {
    const box = link.getBoundingClientRect();
    return document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2) === link;
  }));
});

test('a successful save protects the original page if advancement and refresh both fail', async t => {
  const { page } = await setup(t);
  await page.route('**/review/3/4', route => route.fulfill({ status: 204 }));
  await page.route('**/PendingCount', route => route.fulfill({ json: {} }));
  await Promise.all([page.waitForRequest('**/review/3/4'), page.locator('.controls [data-action="NotDuplicate"]').click()]);
  await native(page);
});

for (const colorScheme of ['dark', 'light']) {
  test('keyboard and responsive sign-out in ' + colorScheme, async t => {
    const { page } = await setup(t);
    await page.emulateMedia({ colorScheme });
    await save(page);
    for (const width of [1440, 1024, 989, 768, 390, 320]) {
      await page.setViewportSize({ width, height: width === 320 ? 230 : 650 });
      assert.ok(await page.locator('.menu').evaluate(el => el.scrollWidth <= el.clientWidth));
      await signOut(page).focus();
      await page.keyboard.press('Enter');
      await review(page).waitFor();
      for (const target of [review(page), anyway(page)]) {
        assert.ok(await target.evaluate(el => {
          const style = getComputedStyle(el);
          const box = el.getBoundingClientRect();
          return document.activeElement === el && (style.outlineStyle !== 'none' || style.boxShadow !== 'none') &&
            box.left >= 0 && box.right <= innerWidth && box.bottom > 0 && box.top < innerHeight;
        }), width + 'px');
        await page.keyboard.press('Tab');
      }
      await page.keyboard.press('Escape');
      await dialog(page).waitFor({ state: 'hidden' });
      assert.ok(await signOut(page).evaluate(el => el === document.activeElement));
    }
  });
}
