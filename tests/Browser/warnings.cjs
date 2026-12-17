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

async function setup(t, path = '/library/review/1/2', options = {}) {
  const headers = { 'X-Test-Reviewer': crypto.randomUUID() + '@example.test',
    'X-Test-Holdings-1': 'empty', 'X-Test-Holdings-2': 'empty' };
  const context = await browser.newContext({ baseURL, extraHTTPHeaders: headers });
  context.setDefaultTimeout(6000);
  const errors = [];
  const posts = [];
  context.on('request', r => {
    if (r.url().endsWith('/Account/SignOut') && r.method() === 'POST') posts.push(r);
  });
  context.on('page', page => {
    page.on('pageerror', error => {
      errors.push(error.message);
    });
    page.on('console', msg => {
      if (options.inline && /inline script/i.test(msg.text())) return;
      if ((options.block || options.blockQueue) && msg.location().url.includes('pending-decisions.js')) return;
      if (options.noSite && msg.location().url.includes('/js/site.js')) return;
      if (options.plainRemove && msg.location().url.includes('/js/decisions.js')) return;
      if (options.countTimeout && msg.location().url.endsWith('/PendingCount') && msg.text().includes('503')) return;
      if (msg.type() === 'error') errors.push(msg.text());
    });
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
  if (options.block) await page.route(warningScript, route => route.abort());
  if (options.inline) await page.route('**/library/Decisions', async route => {
    const response = await route.fetch();
    await route.fulfill({ response, headers: {
      ...response.headers(), 'Content-Security-Policy': "script-src 'self'"
    } });
  });
  if (options.noSite) await page.route('**/js/site.js*', route => route.abort());
  if (options.plainRemove) await page.route('**/js/decisions.js*', route => route.abort());
  if (options.partial) await page.addInitScript(() => {
    window.BroadcastChannel = class {
      constructor() { throw new Error('Interrupted warning initialization'); }
    };
  });
  if (options.delay) await page.route(warningScript, options.delay, { times: 1 });
  await page.goto(path, { waitUntil: options.delay ? 'domcontentloaded' : 'load' });
  return { page, context, headers, posts, errors };
}

const signOut = page => page.getByRole('button', { name: 'Sign out', exact: true });
const warningScript = '**/pending-decisions.js*';
const confirmation = page => page.getByRole('main').filter({ has: page.getByRole('heading', { name: /sign out/i }) });
const review = page => confirmation(page).getByRole('link', { name: 'Review decisions' });
const anyway = page => confirmation(page).getByRole('button', { name: 'Sign out anyway' });
const menu = (page, name) => page.locator('.menu').getByRole('link', { name });
const navigate = (page, action) => Promise.all([page.waitForEvent('load'), action()]);
const click = (page, link) => navigate(page, () => link.click());
const save = (page, action = 'NotDuplicate') => click(page, page.locator('.controls [data-action="' + action + '"]'));

// The async script's first fetch can finish after load. Let it complete before
// intercepting a specific refresh on this document.
async function waitForInitialCount(page) {
  await page.waitForFunction(() => performance.getEntriesByType('resource')
    .some(entry => entry.name.endsWith('/Decisions/PendingCount')));
}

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
  const check = '/library/Account/CheckSignOut';
  assert.equal((await context.request.post(check)).status(), 400);
  assert.equal((await context.request.get(check)).status(), 405);
});

for (const withFlags of [false, true]) {
  test('empty executable queue exits directly, flags=' + withFlags, async t => {
    const { page, posts, context } = await setup(t);
    if (withFlags) await flag(page, 1);
    await native(page, false);
    const checks = trackPosts(page, '/Account/CheckSignOut');
    await click(page, signOut(page));
    await page.getByText('Log in').waitFor();
    assert.equal(checks.length, 1);
    assert.equal(posts.length, 0);
    assert.equal((await context.request.get(countUrl)).status(), 401);
  });
}

test('mixed queue, review and one confirmed POST preserve saved decisions', async t => {
  const { page, context, headers, posts } = await setup(t);
  await flag(page, 1);
  await flag(page, 2);
  await save(page);
  await native(page);
  await native(page);
  const checks = trackPosts(page, '/Account/CheckSignOut');
  await signOut(page).focus();
  await navigate(page, () => page.keyboard.press('Enter'));
  assert.equal(new URL(page.url()).pathname, '/library/Account/CheckSignOut');
  assert.equal(checks.length, 1);
  assert.match(checks[0].postData(), /__RequestVerificationToken=/);
  assert.match(await confirmation(page).innerText(), /1 decision waiting to be submitted/);
  assert.match(await confirmation(page).innerText(), /remain saved.*sign back in/s);
  await checkClose(page, true);
  await click(page, review(page));
  assert.equal(new URL(page.url()).pathname, '/library/Decisions');
  assert.equal(await page.locator('#decision-table tbody tr').count(), 1);
  assert.equal(await page.locator('#deletion-review-flags li').count(), 2);
  assert.equal(posts.length, 0);
  await native(page);
  await click(page, signOut(page));
  assert.equal(checks.length, 2);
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
  await confirmation(page).waitFor();
  assert.match(await confirmation(page).innerText(), /2 decisions waiting/);
  await native(page);
  await click(page, review(page));
  await click(page, page.locator('.review-btn').first());
  await native(page);
  await save(page, 'Skip');
  await native(page);
  await click(page, page.locator('#deletion-review-flags button').first());
  await native(page);
  await waitForInitialCount(page);
  for (const left of [1, 0]) {
    const [response] = await Promise.all([page.waitForResponse('**/PendingCount'),
      page.locator('.remove-form button').first().click()]);
    assert.deepEqual(await response.json(), { count: left });
    await page.waitForFunction(n => document.querySelectorAll('.remove-form').length === n, left);
    await native(page, left > 0);
  }
});

for (const path of ['/library/Pairs/Index#filters', '/library/Pairs/Index/9#filters']) {
  test('filters bypass only internal navigation from ' + path, async t => {
    const { page: editor, context } = await setup(t);
    await save(editor);
    const page = await context.newPage();
    await page.goto(path);
    await native(page);
    const outcome = Promise.race(['dialog', 'load'].map(type => page.waitForEvent(type).then(() => type)));
    await page.locator('#tom').selectOption({ index: 1 });
    assert.equal(await outcome, 'load');
    await native(page);
  });
}

test('another tab follows save, remove and submit, and a different reviewer remains empty', async t => {
  const { page, context } = await setup(t);
  const other = await context.newPage();
  await other.goto('/library/Pairs');
  const different = await context.newPage();
  await different.setExtraHTTPHeaders({ 'X-Test-Reviewer': 'different@example.test' });
  await different.goto('/library/Decisions');
  async function change(action, count) {
    await waitForInitialCount(other);
    const [response] = await Promise.all([other.waitForResponse('**/PendingCount'), action()]);
    assert.deepEqual(await response.json(), { count });
    await native(other, count > 0);
  }
  await change(() => save(page), 1);
  await native(different, false);
  await signOut(other).click();
  await review(other).waitFor();
  assert.match(await confirmation(other).innerText(), /1 decision waiting/);
  await click(other, review(other));
  await waitForInitialCount(other);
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

test('emptying the queue elsewhere updates the confirmation without signing out', async t => {
  const { page, context, posts } = await setup(t);
  await save(page);
  const other = await context.newPage();
  await other.goto('/library/Decisions');
  await click(page, signOut(page));
  await waitForInitialCount(page);
  await other.locator('.remove-form button').click();
  await confirmation(page).getByText(/no decisions waiting/i).waitFor();
  assert.equal(posts.length, 0);
  await pending(context, 0);
  await checkClose(page, false);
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
  assert.match(await confirmation(other).innerText(), /1 decision waiting/);
  await click(other, review(other));
  await click(page, menu(page, 'Decisions'));
  await page.locator('.remove-form button').click();
  await page.locator('.remove-form').waitFor({ state: 'detached' });
  await click(other, signOut(other));
  await other.getByText('Log in').waitFor();
  assert.equal(posts.length, 0);
  assert.equal((await context.request.get(countUrl)).status(), 401);
});

const countTimeout = { 'X-Test-Count-Timeout': 'true' };

test('count timeout leaves Review advancement, filters, Decisions and Batch History usable', async t => {
  const { page, context } = await setup(t, undefined, { countTimeout: true });
  await page.setExtraHTTPHeaders(countTimeout);
  await save(page);
  await pending(context, 1);
  assert.equal(new URL(page.url()).pathname, '/library/review/3/4');
  assert.equal(await menu(page, 'Decisions').locator('.badge').textContent(), '1');
  assert.equal(await page.locator('#signout-form').getAttribute('data-pending-count'), 'unavailable');
  await waitForInitialCount(page);
  await native(page);
  await click(page, menu(page, 'Pair List'));
  await navigate(page, () => page.locator('#tom').selectOption({ index: 1 }));
  assert.ok(new URL(page.url()).searchParams.has('tom'));
  await click(page, menu(page, 'Decisions'));
  assert.equal(await page.locator('.remove-form').count(), 1);
  await click(page, menu(page, 'Batch History'));
  await page.getByRole('heading', { name: 'Batch History' }).waitFor();
  assert.equal(await menu(page, 'Decisions').locator('.badge').textContent(), '1');
  await native(page);
});

for (const block of [true, false]) {
  test('count timeout offers review and exactly one confirmed sign-out, script blocked=' + block, async t => {
    const { page, context, posts, headers } = await setup(t, undefined, { block, countTimeout: true });
    await save(page);
    await page.setExtraHTTPHeaders(countTimeout);
    async function confirm() {
      await click(page, signOut(page));
      assert.match(await confirmation(page).innerText(), /could not confirm your current queue.*remain saved/is);
      assert.equal(posts.length, 0);
      await pending(context, 1);
    }
    await confirm();
    await click(page, review(page));
    assert.equal(await page.locator('.remove-form').count(), 1);
    await confirm();
    assert.doesNotMatch(await confirmation(page).innerText(), /\d+ decisions?|last known count/i);
    await navigate(page, () => anyway(page).evaluate(button => { button.click(); button.click(); }));
    await page.getByText('Log in').waitFor();
    assert.equal(posts.length, 1);
    assert.equal((await context.request.get(countUrl)).status(), 401);
    await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Login': 'true' });
    await click(page, page.getByText('Log in'));
    await pending(context, 1);
  });
}

test('count timeout on initial render recovers on refresh and a later 401 clears protection', async t => {
  const { page, context, errors } = await setup(t, undefined, { countTimeout: true });
  await page.setExtraHTTPHeaders(countTimeout);
  await save(page);
  await waitForInitialCount(page);
  await signOut(page).click();
  await confirmation(page).getByText(/could not confirm your current queue/i).waitFor();
  await native(page);
  await page.setExtraHTTPHeaders({});
  const finish = await focusRead(page, 1);
  await finish();
  await confirmation(page).getByText(/1 decision waiting/).waitFor();
  await native(page);
  await page.setExtraHTTPHeaders({ 'X-Test-Reviewer': 'anonymous' });
  const [response] = await Promise.all([page.waitForResponse('**/PendingCount'),
    page.evaluate(() => window.dispatchEvent(new Event('focus')))]);
  assert.equal(response.status(), 401);
  await page.getByText(/signed out/i).waitFor();
  await pending(context, 1);
  await checkClose(page, false);
  assert.ok(errors.every(msg => /401/.test(msg)), errors.join('\n'));
  errors.length = 0;
});

test('sign-out elsewhere triggers reconciliation without focus despite an older positive response', { timeout: 20000 }, async t => {
  const { page, context, headers, posts, errors } = await setup(t);
  await save(page);
  const other = await context.newPage();
  await other.goto('/library/Decisions');
  await signOut(other).click();
  await review(other).waitFor();
  await waitForInitialCount(other);
  const gate = Promise.withResolvers();
  const ready = Promise.withResolvers();
  await other.route('**/PendingCount', async route => {
    const response = await route.fetch();
    ready.resolve(await response.json());
    await gate.promise;
    await route.fulfill({ response }).catch(() => {});
  }, { times: 1 });
  try {
    await other.evaluate(() => window.dispatchEvent(new Event('focus')));
    assert.deepEqual(await ready.promise, { count: 1 });
    await signOut(page).click();
    const recheck = await pauseRequest(other, '/PendingCount', () => click(page, anyway(page)));
    await page.getByText('Log in').waitFor();
    // The notification alone cannot retire the other tab's warning.
    await checkClose(other, true);
    const [challenge] = await Promise.all([other.waitForResponse('**/PendingCount'), recheck.continue()]);
    assert.equal(challenge.status(), 401);
    await other.getByText(/signed out/i).waitFor();
    const late = other.waitForResponse('**/PendingCount');
    gate.resolve();
    assert.deepEqual(await (await late).json(), { count: 1 });
    assert.equal(posts.length, 1);
    await checkClose(other, false);
  } finally {
    gate.resolve();
  }
  assert.ok(errors.every(msg => /401/.test(msg)), errors.join('\n'));
  errors.length = 0;
  await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Login': 'true' });
  await click(page, page.getByText('Log in'));
  await pending(context, 1);
  await native(page);
});

test('a surviving document restores protection for the reviewer who signs back in', async t => {
  const { page, context, headers, errors } = await setup(t);
  await save(page);
  const other = await context.newPage();
  await other.goto('/library/Decisions');
  await click(other, signOut(other));
  const [expired] = await Promise.all([page.waitForResponse('**/PendingCount'), click(other, anyway(other))]);
  assert.equal(expired.status(), 401);
  await checkClose(other, false);
  assert.equal((await context.request.get(countUrl)).status(), 401);
  await page.setExtraHTTPHeaders({ 'X-Test-Reviewer': 'another@example.test', 'X-Test-Login': 'true' });
  const empty = await focusRead(page, 0);
  await empty();
  await page.setExtraHTTPHeaders(headers);
  const original = await focusRead(page, 1);
  await original();
  await pending(context, 1);
  await checkClose(page, true);
  assert.ok(errors.every(msg => /401/.test(msg)));
  errors.length = 0;
});

test('an anonymous count refresh is uncached and does not start interactive login', async t => {
  const { context } = await setup(t);
  for (const base of ['', '/library']) {
    const response = await context.request.get(base + '/Decisions/PendingCount', {
      headers: { 'X-Test-Reviewer': 'anonymous', 'X-Requested-With': 'XMLHttpRequest' }, maxRedirects: 0
    });
    assert.equal(response.status(), 401);
    assert.match(response.headers()['cache-control'] || '', /no-store/);
  }
});

test('temporary count failures preserve protection until a successful retry', async t => {
  const { page, errors, context } = await setup(t);
  await save(page);
  await waitForInitialCount(page);
  for (const failure of [
    route => route.abort(),
    route => route.fulfill({ status: 503 }),
    route => route.fulfill({ contentType: 'text/html', body: '<p>Unavailable</p>' }),
    route => route.fulfill({ status: 302, headers: { location: '/library/' } }),
    route => route.fulfill({ json: { count: -1 } }),
    () => {} // Allow the real five-second abort to fire.
  ]) {
    const refresh = page.waitForEvent('request', request => request.url().endsWith('/PendingCount'));
    await page.route('**/PendingCount', failure, { times: 1 });
    await page.evaluate(() => window.dispatchEvent(new Event('focus')));
    // Failed reads can have no response or an unread body. Wait for headers or abort.
    await (await refresh).response();
    await checkClose(page, true);
  }
  await pending(context, 1);
  const retry = await focusRead(page, 1);
  await retry();
  await native(page);
  assert.ok(errors.every(msg => /503|ERR_FAILED/.test(msg)), errors.join('\n'));
  errors.length = 0;
});

test('a late zero cannot overwrite a more recent positive refresh', async t => {
  const { page, context } = await setup(t, '/library/Pairs');
  await waitForInitialCount(page);
  const release = await focusRead(page, 0);
  const editor = await context.newPage();
  await editor.goto('/library/review/1/2');
  await commitWithoutBroadcast(editor);
  const current = await focusRead(page, 1);
  await current();
  await release();
  await checkClose(page, true);
});

async function pauseRequest(page, path, action) {
  const held = Promise.withResolvers();
  // Removing the last route can release an intercepted request before fulfill().
  let captured = false;
  await page.route('**' + path, route => {
    if (captured) return route.fallback();
    captured = true;
    held.resolve(route);
  });
  await Promise.all([page.waitForRequest('**' + path), action()]);
  return held.promise;
}

async function deliver(page, route, result) {
  const completed = page.waitForResponse(r => r.request() === route.request());
  await route.fulfill(result);
  const delivered = await completed;
  if (delivered.ok()) await delivered.finished();
  await page.evaluate(() => new Promise(done =>
    requestAnimationFrame(() => requestAnimationFrame(() => done()))));
}

// Hold one read, leaving other refreshes and retries free to run.
async function holdCount(page, count, action) {
  const route = await pauseRequest(page, '/PendingCount', action);
  const response = await route.fetch();
  assert.deepEqual(await response.json(), { count });
  return (result = { response }) => deliver(page, route, result);
}

const focusRead = (page, count) => holdCount(page, count, () =>
  page.evaluate(() => window.dispatchEvent(new Event('focus'))));

async function disableRequestSubmit(page) {
  await page.evaluate(() => { HTMLFormElement.prototype.requestSubmit = undefined; });
}

for (const saved of [false, true]) {
  test('sign-out works without requestSubmit, pending=' + saved, async t => {
    const { page, context, headers, posts } = await setup(t);
    if (saved) await save(page);
    await disableRequestSubmit(page);
    const checks = trackPosts(page, '/Account/CheckSignOut');
    await signOut(page).click();
    if (saved) await anyway(page).click();
    await page.getByText('Log in', { exact: true }).waitFor();
    assert.equal(posts.length, saved ? 1 : 0);
    assert.equal(checks.length, 1);
    assert.match((saved ? posts : checks)[0].postData(), /__RequestVerificationToken=/);
    assert.equal((await context.request.get(countUrl)).status(), 401);
    await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Login': 'true' });
    await click(page, page.getByText('Log in'));
    await pending(context, saved ? 1 : 0);
  });
}

test('sign-out without requestSubmit respects validation before posting', async t => {
  const { page, context, posts } = await setup(t);
  await save(page);
  await disableRequestSubmit(page);
  await signOut(page).click();
  await anyway(page).waitFor();
  await page.evaluate(() => {
    const input = document.createElement('input');
    input.required = true;
    document.getElementById('signout-form').append(input);
  });
  await anyway(page).click();
  await page.waitForSelector('#signout-form input:invalid:focus');
  assert.equal(posts.length, 0);
  await pending(context, 1);
  await native(page);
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
      await click(page, review(page));
    }
  });
}

const resolveButton = '.controls [data-action="NotDuplicate"]';

async function pending(context, count, base = '/library') {
  const response = await context.request.get(base + '/Decisions/PendingCount');
  assert.equal(response.status(), 200);
  assert.deepEqual(await response.json(), { count });
}

function trackPosts(page, path) {
  const requests = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith(path)) requests.push(request);
  });
  return requests;
}

async function checkClose(page, warn) {
  await page.keyboard.press('a');
  const seen = page.expectedDialog = [];
  const outcome = Promise.race(['dialog', 'close'].map(type => page.waitForEvent(type).then(() => type)));
  await page.close({ runBeforeUnload: true });
  assert.equal(await outcome, warn ? 'dialog' : 'close');
  delete page.expectedDialog;
  assert.deepEqual(seen, warn ? ['beforeunload'] : []);
}

for (const path of ['/library/Decisions', '/library/review/3/4', '/library/Pairs', '/library/Decisions/Batches']) {
  test('pending snapshot protects close before synchronization on ' + path, async t => {
    const { page: editor, context } = await setup(t);
    await save(editor);
    const page = await context.newPage();
    await page.route(warningScript, () => {});
    await page.goto(path, { waitUntil: 'domcontentloaded' });
    await pending(context, 1);
    await checkClose(page, true);
  });
}

for (const count of [0, 1]) {
  for (const block of [false, true]) {
    test('inline script blocked, external blocked=' + block + ', pending=' + count, async t => {
      const { page, context, posts } = await setup(t, undefined, { inline: true, block });
      if (count) await save(page);
      await click(page, menu(page, 'Decisions'));
      await click(page, signOut(page));
      if (count) {
        await pending(context, 1);
        assert.match(await confirmation(page).innerText(), /1 decision waiting/);
        await click(page, anyway(page));
      }
      await page.getByText('Log in').waitFor();
      assert.equal(posts.length, count);
      assert.equal((await context.request.get(countUrl)).status(), 401);
    });
  }

  test('close before synchronization with pending=' + count, async t => {
    const { page: editor, context } = await setup(t);
    if (count) await save(editor);
    const page = await context.newPage();
    await page.route(warningScript, () => {});
    await page.goto('/library/Decisions', { waitUntil: 'domcontentloaded' });
    if (count) {
      await page.click('.remove-form button');
      await page.locator('.remove-form').waitFor({ state: 'detached' });
    }
    await pending(context, 0);
    await checkClose(page, false);
  });
}

for (const scenario of ['delayed response', 'overlapping zero', 'late initialization']) {
  test('first save protects close through ' + scenario, async t => {
    const script = Promise.withResolvers();
    const late = scenario === 'late initialization';
    const { page, context } = await setup(t, undefined, late ? { delay: route => script.resolve(route) } : {});
    if (!late) await waitForInitialCount(page);
    await pending(context, 0);
    const write = await pauseRequest(page, '/review/resolve', () => page.click(resolveButton));
    if (scenario === 'overlapping zero') {
      const finish = await focusRead(page, 0);
      await finish();
    }
    assert.equal(await page.locator('#signout-form').getAttribute('data-pending-count'), '0');
    assert.equal((await write.fetch()).status(), 200);
    await pending(context, 1);
    await checkClose(page, true);
    if (late) {
      await page.route('**/PendingCount', route => route.fulfill({ json: {} }));
      await (await script.promise).continue();
      await waitForInitialCount(page);
      await checkClose(page, true);
    }
  });
}

test('cancelled advancement keeps the first save protected before warning initialization', async t => {
  const { page, context } = await setup(t, undefined, { delay: () => {} });
  await page.evaluate(() => navigation.addEventListener('navigate', e => e.preventDefault(), { once: true }));
  await page.click(resolveButton);
  await page.waitForSelector('#signout-form button:enabled');
  await pending(context, 1);
  await checkClose(page, true);
  await click(page, menu(page, 'Decisions'));
  await page.locator('.remove-form').waitFor();
  await native(page);
});

for (const committed of [true, false]) {
  test('first save with failed reconciliation stays protected until a fresh count, committed=' + committed, async t => {
    const { page, context, errors } = await setup(t);
    await waitForInitialCount(page);
    const write = await pauseRequest(page, '/review/resolve', () => page.click(resolveButton));
    if (committed) assert.equal((await write.fetch()).status(), 200);
    const seen = page.expectedDialog = [];
    const refresh = await pauseRequest(page, '/PendingCount', () => committed ? write.abort() :
      write.fulfill({ status: 409, json: { error: 'Queue changed' } }));
    delete page.expectedDialog;
    assert.deepEqual(seen, committed ? [] : ['alert']);
    await deliver(page, refresh, { json: {} });
    await pending(context, committed ? 1 : 0);
    assert.ok(await signOut(page).isEnabled());
    assert.ok(errors.every(msg => /409|ERR_FAILED|Failed to fetch|NetworkError/.test(msg)), errors.join('\n'));
    errors.length = 0;
    await checkClose(page, true);
    const recover = await focusRead(page, committed ? 1 : 0);
    await recover();
    await checkClose(page, committed);
  });
}

test('sign-out waits for the current save to finish', async t => {
  const { page, context, posts } = await setup(t);
  await waitForInitialCount(page);
  const checks = trackPosts(page, '/Account/CheckSignOut');
  const saveRequest = await pauseRequest(page, '/review/resolve', () => page.click(resolveButton));
  // Attempt even a programmatic submit while the request has not reached the server.
  await page.evaluate(() => document.querySelector('#signout-form').requestSubmit());
  const response = await saveRequest.fetch();
  assert.equal(response.status(), 200);
  await pending(context, 1);
  assert.ok(await signOut(page).isDisabled());
  assert.equal(await confirmation(page).count(), 0);
  assert.equal(checks.length + posts.length, 0);
  await navigate(page, () => saveRequest.fulfill({ response }));
  assert.equal(page.url(), baseURL + '/library/review/3/4');
  await pending(context, 1);
  await native(page);
  assert.equal(await confirmation(page).count(), 0);
  assert.equal(checks.length + posts.length, 0);
  await signOut(page).click();
  await confirmation(page).getByText(/1 decision waiting/).waitFor();
  await click(page, anyway(page));
  assert.equal(posts.length, 1);
  assert.equal((await context.request.get(countUrl)).status(), 401);
});

for (const committed of [true, false]) {
  test('queue mutation requires a fresh check after a failed save response, committed=' + committed, async t => {
    const { page, context, posts, errors } = await setup(t);
    await waitForInitialCount(page);
    const checks = trackPosts(page, '/Account/CheckSignOut');
    const release = await focusRead(page, 0);
    const request = await pauseRequest(page, '/review/resolve', () => page.click(resolveButton));
    if (committed) assert.equal((await request.fetch()).status(), 200);
    const seen = page.expectedDialog = [];
    if (committed) await request.abort();
    else await request.fulfill({ status: 409, json: { error: 'Queue changed' } });
    await page.waitForSelector('#signout-form button:enabled');
    delete page.expectedDialog;
    assert.deepEqual(seen, committed ? [] : ['alert']);
    await release();
    await pending(context, committed ? 1 : 0);
    assert.equal(await confirmation(page).count(), 0);
    assert.equal(checks.length + posts.length, 0);
    if (committed) {
      await native(page);
      await signOut(page).click();
      await confirmation(page).getByText(/1 decision waiting/).waitFor();
      assert.equal(posts.length, 0);
    } else {
      await click(page, signOut(page));
      assert.equal(checks.length, 1);
      assert.equal((await context.request.get(countUrl)).status(), 401);
    }
    assert.ok(errors.every(msg => /409|ERR_FAILED|Failed to fetch|NetworkError/.test(msg)), errors.join('\n'));
    errors.length = 0;
  });
}

async function commitWithoutBroadcast(editor) {
  const save = await pauseRequest(editor, '/review/resolve', () => editor.click(resolveButton));
  assert.equal((await save.fetch()).status(), 200);
}

for (const result of ['empty', 'unannounced save', 'unavailable']) {
  test('failed count GET after zero defers sign-out to CheckSignOut: ' + result, async t => {
    const { page, context, posts } = await setup(t, '/library/Pairs', { countTimeout: true });
    await waitForInitialCount(page);
    await pending(context, 0);
    const checks = trackPosts(page, '/Account/CheckSignOut');
    await page.route('**/PendingCount', route => route.fulfill({ status: 503 }));
    if (result === 'unavailable') await page.setExtraHTTPHeaders(countTimeout);
    if (result === 'unannounced save') {
      const editor = await context.newPage();
      await editor.addInitScript(() => { delete window.BroadcastChannel; });
      await editor.goto('/library/review/1/2');
      await save(editor);
      await pending(context, 1);
    }
    const [get] = await Promise.all([page.waitForResponse('**/PendingCount'),
      page.evaluate(() => window.dispatchEvent(new Event('focus')))]);
    assert.equal(get.status(), 503);
    await click(page, signOut(page));
    assert.equal(checks.length, 1);
    assert.equal(posts.length, 0);
    if (result === 'empty') {
      assert.equal(await confirmation(page).count(), 0);
    } else {
      const message = await confirmation(page).innerText();
      assert.doesNotMatch(message, /0 decisions/);
      assert.match(message, result === 'unavailable' ? /could not confirm/i : /1 decision waiting to be submitted/);
      await pending(context, result === 'unavailable' ? 0 : 1);
      await native(page);
      await navigate(page, () => anyway(page).evaluate(button => { button.click(); button.click(); }));
      assert.equal(posts.length, 1);
    }
    await page.getByText('Log in').waitFor();
    assert.equal(checks.length, 1);
    assert.equal((await context.request.get(countUrl)).status(), 401);
  });
}

for (const base of ['/library', '']) {
  test('ordinary Remove exempts only a completed form navigation at ' + (base || '/'), async t => {
    const { page, context } = await setup(t, base + '/review/1/2', { plainRemove: true });
    await save(page);
    await save(page);
    await click(page, menu(page, 'Decisions'));
    await waitForInitialCount(page);
    const removes = trackPosts(page, '/Decisions/Remove');
    const remove = page.locator('.remove-form button').first();
    await page.evaluate(() => window.addEventListener('submit', e => e.preventDefault(), { once: true }));
    await remove.click();
    await native(page);
    assert.equal(removes.length, 0);
    for (const left of [1, 0]) {
      const outcome = Promise.race(['dialog', 'load'].map(type => page.waitForEvent(type).then(() => type)));
      await remove.click();
      assert.equal(await outcome, 'load');
      assert.equal(removes.length, 2 - left);
      assert.equal((await removes.at(-1).response()).status(), 302);
      assert.match(removes.at(-1).postData(), /__RequestVerificationToken=/);
      assert.equal(page.url(), baseURL + base + '/Decisions');
      await pending(context, left, base);
      await native(page, left > 0);
    }
  });
}

for (const left of [0, 1]) {
  test('authoritative removal count protects genuine close with refresh stalled, left=' + left, async t => {
    const { page, context } = await setup(t);
    await flag(page, 1);
    await save(page);
    if (left) await save(page);
    await click(page, menu(page, 'Decisions'));
    await waitForInitialCount(page);
    const old = await pauseRequest(page, '/PendingCount', () =>
      page.evaluate(() => window.dispatchEvent(new Event('focus'))));
    const earlier = await old.fetch();
    assert.deepEqual(await earlier.json(), { count: left + 1 });
    await page.route('**/PendingCount', () => {});
    const [removed] = await Promise.all([page.waitForResponse('**/Decisions/Remove'),
      page.locator('.remove-form button').first().click()]);
    const payload = await removed.text();
    await page.waitForFunction(n => document.querySelectorAll('.remove-form').length === n, left);
    await pending(context, left);
    assert.equal(await page.locator('#deletion-review-flags li').count(), 1);
    await old.fulfill({ response: earlier });
    await checkClose(page, left > 0);
    assert.deepEqual(JSON.parse(payload), { removed: true, leftBibId: 1, rightBibId: 2, pendingCount: left });
  });
}

test('authoritative removal count survives delayed warning initialization and a stalled first read', async t => {
  const { page: editor, context } = await setup(t);
  await save(editor);
  const page = await context.newPage();
  const gate = Promise.withResolvers();
  await page.route(warningScript, async route => {
    await gate.promise;
    await route.continue();
  }, { times: 1 });
  await page.route('**/PendingCount', () => {});
  try {
    await page.goto('/library/Decisions', { waitUntil: 'domcontentloaded' });
    await page.click('.remove-form button');
    await page.locator('.remove-form').waitFor({ state: 'detached' });
    await pending(context, 0);
  } finally {
    gate.resolve();
  }
  await page.waitForLoadState();
  await checkClose(page, false);
});

for (const order of ['ordered removal', 'delayed removal', 'delayed submission']) {
  test('focus sees a new decision after ' + order + ' commits', async t => {
    const { page: editor, context } = await setup(t);
    await save(editor);
    const page = await context.newPage();
    await page.goto('/library/Decisions');
    await waitForInitialCount(page);
    const submit = order === 'delayed submission';
    if (submit) {
      await page.click('#submit-decisions');
      // Keep the document alive after the automatic internal reload is cancelled.
      await page.evaluate(() => navigation.addEventListener('navigate', e => e.preventDefault(), { once: true }));
    }
    const write = await pauseRequest(page, submit ? '/Decisions/Submit' : '/Decisions/Remove',
      () => page.click(submit ? '#confirm-submit' : '.remove-form button'));
    const response = await write.fetch();
    assert.equal(response.status(), 200);
    if (!submit) assert.deepEqual(await response.json(), { removed: true, leftBibId: 1, rightBibId: 2, pendingCount: 0 });
    await pending(context, 0);
    if (order === 'ordered removal') {
      const [empty] = await Promise.all([page.waitForResponse('**/PendingCount'), write.fulfill({ response })]);
      assert.deepEqual(await empty.json(), { count: 0 });
    }
    await commitWithoutBroadcast(editor);
    const release = await focusRead(page, 1);
    await release();
    await page.route('**/PendingCount', () => {});
    if (order !== 'ordered removal') {
      await Promise.all([page.waitForRequest('**/PendingCount'), write.fulfill({ response })]);
    }
    if (submit) await page.waitForSelector('body:not(.modal-open)');
    else await page.locator('.remove-form').waitFor({ state: 'detached' });
    await pending(context, 1);
    await checkClose(page, true);
  });
}

test('authoritative removal count reconciles a save made after removal committed', async t => {
  const { page: editor, context } = await setup(t);
  await save(editor);
  const queue = await context.newPage();
  await queue.goto('/library/Decisions');
  await waitForInitialCount(queue);
  const request = await pauseRequest(queue, '/Decisions/Remove', () => queue.click('.remove-form button'));
  const removed = await request.fetch();
  await pending(context, 0);
  const [changed] = await Promise.all([queue.waitForResponse('**/PendingCount'), save(editor)]);
  assert.deepEqual(await changed.json(), { count: 1 });
  const reconcile = await pauseRequest(queue, '/PendingCount', () => request.fulfill({ response: removed }));
  await queue.locator('.remove-form').waitFor({ state: 'detached' });
  await checkClose(queue, true);
  await native(queue);
  const [fresh] = await Promise.all([queue.waitForResponse('**/PendingCount'), reconcile.continue()]);
  assert.deepEqual(await fresh.json(), { count: 1 });
  await native(queue);
  await pending(context, 1);
});

test('a delayed removal cannot restore a warning after a newer 401', async t => {
  const { page, context, errors } = await setup(t);
  await save(page);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await waitForInitialCount(page);
  const remove = await pauseRequest(page, '/Decisions/Remove', () => page.locator('.remove-form button').first().click());
  const response = await remove.fetch();
  assert.deepEqual(await response.json(), { removed: true, leftBibId: 1, rightBibId: 2, pendingCount: 1 });
  const other = await context.newPage();
  await other.goto('/library/Pairs');
  await signOut(other).click();
  await click(other, anyway(other));
  // The sign-out broadcast and focus can start overlapping reads. Wait for
  // the guard to receive the logout, since the first response can be stale.
  const [expired] = await Promise.all([page.waitForResponse('**/PendingCount'),
    page.evaluate(() => {
      window.addEventListener('pending-count', e => { window.loggedOut = e.detail === null; });
      window.dispatchEvent(new Event('focus'));
    })]);
  assert.equal(expired.status(), 401);
  await page.waitForFunction(() => window.loggedOut);
  await page.route('**/PendingCount', () => {});
  await remove.fulfill({ response });
  await page.waitForFunction(() => document.querySelectorAll('.remove-form').length === 1);
  await checkClose(page, false);
  assert.ok(errors.every(msg => /401/.test(msg)));
  errors.length = 0;
});

for (const [outcome, reply] of [
  ['rejected', { status: 409, json: { error: 'Queue changed' } }],
  ['redirect to HTML', { status: 302, headers: { location: '/library/Pairs' }, body: '' }],
  ['HTML', { contentType: 'text/html', body: '{"submitted":true}' }],
  ['malformed JSON', { contentType: 'application/json', body: '{' }],
  ['missing acknowledgment', { json: { startedAt: null } }],
  ['invalid acknowledgment', { json: { submitted: 'true' } }],
  ['lost acknowledgment after commit', null]
]) {
  test('unconfirmed submission never reports success or reloads: ' + outcome, async t => {
    const { page, context, errors } = await setup(t);
    await save(page);
    await click(page, menu(page, 'Decisions'));
    await waitForInitialCount(page);
    await page.click('#submit-decisions');
    await page.waitForSelector('#submitModal:focus');
    await page.evaluate(() => {
      window.changes = [];
      window.addEventListener('decision-change', e => changes.push(e.detail.pendingCount));
      window.addEventListener('submission-reload', () => changes.push('reload'));
      // Keep the original page open even if the app incorrectly attempts a reload.
      navigation.addEventListener('navigate', e => e.preventDefault(), { once: true });
    });
    const posts = trackPosts(page, '/Decisions/Submit');
    const submit = await pauseRequest(page, '/Decisions/Submit', () => page.click('#confirm-submit'));
    if (!reply) assert.equal((await submit.fetch()).status(), 200);
    const refresh = await pauseRequest(page, '/PendingCount', () => reply ? submit.fulfill(reply) : submit.abort());
    await deliver(page, refresh, { json: {} });
    await pending(context, reply ? 1 : 0);
    assert.ok(errors.every(msg => /409|ERR_FAILED|Failed to fetch|NetworkError/.test(msg)), errors.join('\n'));
    errors.length = 0;
    await checkClose(page, true);
    assert.deepEqual(await page.evaluate(() => window.changes), [null]);
    const rejected = outcome === 'rejected';
    assert.match(await page.locator('[data-confirm-error]').innerText(),
      rejected ? /Queue changed/ : /could not confirm.*refresh/i);
    assert.equal(await page.isEnabled('#confirm-submit'), rejected);
    const recover = await focusRead(page, reply ? 1 : 0);
    await recover();
    await checkClose(page, !!reply);
    assert.equal(posts.length, 1);
  });
}

for (const path of ['/Decisions', '/Decisions/Index', '/library/Decisions', '/library/Decisions/Index']) {
  test('submission reload after an overlapping positive refresh on ' + path, async t => {
    const base = path.startsWith('/library') ? '/library' : '';
    const { page: editor, context } = await setup(t, base + '/review/1/2');
    await save(editor);
    const page = await context.newPage();
    await page.goto(path);
    await waitForInitialCount(page);
    const posts = trackPosts(page, '/Decisions/Submit');
    await page.click('#submit-decisions');
    const submit = await pauseRequest(page, '/Decisions/Submit', () => page.click('#confirm-submit'));
    const finish = await focusRead(page, 1);
    await finish();
    const response = await submit.fetch();
    assert.equal(response.status(), 200);
    assert.equal((await response.json()).submitted, true);
    await pending(context, 0, base);
    const outcome = Promise.race(['dialog', 'load'].map(type => page.waitForEvent(type).then(() => type)));
    await submit.fulfill({ response });
    assert.equal(await outcome, 'load');
    assert.equal(posts.length, 1);
    assert.equal(new URL(page.url()).pathname, path);
    assert.equal(await page.locator('.remove-form').count(), 0);
    assert.equal(await page.locator('#summary-total').textContent(), 'Total: 0');
    assert.ok(await page.locator('#submit-decisions').isDisabled());
    await waitForInitialCount(page);
    await commitWithoutBroadcast(editor);
    const recover = await focusRead(page, 1);
    await recover();
    await checkClose(page, true);
  });
}

test('a cross-tab invalidation during submission cannot cause a prompt on reload', async t => {
  const { page, context } = await setup(t);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await waitForInitialCount(page);
  await page.click('#submit-decisions');
  const submit = await pauseRequest(page, '/Decisions/Submit', () => page.click('#confirm-submit'));
  const other = await context.newPage();
  await other.setExtraHTTPHeaders({ 'X-Test-Reviewer': crypto.randomUUID() + '@example.test' });
  await other.goto('/library/review/1/2');
  const [changed] = await Promise.all([page.waitForResponse('**/PendingCount'), save(other)]);
  assert.deepEqual(await changed.json(), { count: 1 });
  const outcome = Promise.race(['dialog', 'load'].map(type => page.waitForEvent(type).then(() => type)));
  await submit.continue();
  assert.equal(await outcome, 'load');
  await pending(context, 0);
});

test('a competing stale removal and stalled reads cannot discard a committed zero', async t => {
  const { page, context, errors } = await setup(t);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  const other = await context.newPage();
  await other.goto('/library/Decisions');
  await waitForInitialCount(page);
  const remove = await pauseRequest(page, '/Decisions/Remove', () => page.click('.remove-form button'));
  const response = await remove.fetch();
  assert.deepEqual(await response.json(), { removed: true, leftBibId: 1, rightBibId: 2, pendingCount: 0 });
  await page.route('**/PendingCount', () => {});
  const [conflict] = await Promise.all([other.waitForResponse('**/Decisions/Remove'),
    page.waitForRequest('**/PendingCount'), other.click('.remove-form button')]);
  assert.equal(conflict.status(), 409);
  await remove.fulfill({ response });
  await page.locator('.remove-form').waitFor({ state: 'detached' });
  await pending(context, 0);
  await checkClose(page, false);
  assert.ok(errors.every(msg => /409/.test(msg)));
  errors.length = 0;
});

test('authoritative removal count stays protected on stale version conflict', async t => {
  const { page, context, errors } = await setup(t);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await page.locator('.remove-form [name=queueVersion]').evaluate(el => { el.value = btoa('0123456789abcdef'); });
  const [response] = await Promise.all([page.waitForResponse('**/Decisions/Remove'), page.click('.remove-form button')]);
  assert.equal(response.status(), 409);
  await page.getByText(/queued decision changed/).waitFor();
  await pending(context, 1);
  await native(page);
  assert.ok(errors.every(msg => /409/.test(msg)));
  errors.length = 0;
});

test('Review again reports an unavailable pair without offering another decision', async t => {
  const { page, context, headers } = await setup(t);
  await save(page);
  await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Missing-Catalog': 'true' });
  await click(page, page.getByRole('button', { name: 'Review again' }));
  assert.equal(page.url(), baseURL + '/library/review/1/2');
  assert.match(await page.locator('body').innerText(), /pair.*(unavailable|no longer available)/i);
  assert.equal(await page.locator('.controls button').count(), 0);
  assert.equal(await menu(page, 'Current Pair').count(), 0);
  await click(page, page.getByRole('alert').getByRole('link', { name: /Decisions/ }));
  assert.equal(page.url(), baseURL + '/library/Decisions');
  await pending(context, 1);
});

for (const base of ['/library', '']) {
  test('Review again from generic Review keeps the saved pair after another tab changes filters at ' + (base || '/'), async t => {
    const { page, context } = await setup(t, base + '/review');
    const current = page.locator('[data-current-pair]');
    const original = base + '/review/1/2';
    assert.equal(await current.getAttribute('href'), original);
    await save(page);
    assert.equal(page.url(), baseURL + base + '/review/3/4');
    const other = await context.newPage();
    await other.goto(base + '/Pairs?tom=1');
    assert.equal(await other.locator('.review-btn').first().getAttribute('href'), base + '/review/5/6');

    const again = page.getByRole('button', { name: 'Review again' });
    await click(page, again);
    assert.equal(await current.getAttribute('href'), original);
    assert.equal(page.url(), baseURL + original);
    assert.equal(await page.locator('.page').getAttribute('data-re-review-action'), 'NotDuplicate');
    await save(page, 'Skip');
    assert.equal(page.url(), baseURL + base + '/Decisions');
    await pending(context, 1, base);
    await click(page, again);
    assert.equal(page.url(), baseURL + original);
    assert.equal(await page.locator('.page').getAttribute('data-re-review-action'), 'Skip');
    await native(page);
  });

  test('Review again preserves the bookmarked pair and fragment at ' + (base || '/'), async t => {
    const path = base + '/review/1/2#leftDiv';
    const { page, context } = await setup(t, path);
    await save(page);
    assert.equal(page.url(), baseURL + base + '/review/3/4');
    await click(page, page.getByRole('button', { name: 'Review again' }));
    assert.equal(page.url(), baseURL + path);
    assert.equal(await page.locator('.page').getAttribute('data-re-review'), 'true');
    await pending(context, 1, base);
    await native(page);
  });
}

test('sign-out while the script loads checks the queue before ending the session', async t => {
  const { page, context, posts } = await setup(t);
  await save(page);
  const gate = Promise.withResolvers();
  await page.route(warningScript, async route => {
    await gate.promise;
    await route.continue().catch(() => {}); // The POST replaces the loading page.
  }, { times: 1 });
  try {
    await Promise.all([page.waitForRequest(warningScript),
      menu(page, 'Decisions').click({ noWaitAfter: true })]);
    assert.equal(await page.locator('#signout-form').getAttribute('data-pending-count'), '1');
    await click(page, signOut(page));
    assert.equal(posts.length, 0);
    await pending(context, 1);
    assert.match(await confirmation(page).innerText(), /1 decision waiting.*remain saved/s);
  } finally {
    gate.resolve();
  }
  await click(page, review(page));
  assert.equal(await page.locator('.remove-form').count(), 1);
  await native(page);
  await signOut(page).click();
  await anyway(page).waitFor();
  assert.equal(posts.length, 0);
  await checkClose(page, true);
});

for (const mode of ['block', 'partial']) {
  test('server confirmation protects close, keyboard and ordinary submission with script failure: ' + mode, async t => {
    const { page, context, posts, headers } = await setup(t, undefined, { [mode]: true });
    await save(page);
    await checkClose(page, true);
    await signOut(page).focus();
    await navigate(page, () => page.keyboard.press('Enter'));
    await checkClose(page, true);
    await pending(context, 1);
    assert.equal(posts.length, 0);
    await click(page, review(page));
    await pending(context, 1);
    assert.equal(await page.locator('.remove-form').count(), 1);
    await navigate(page, () => page.locator('#signout-form').evaluate(form => form.submit()));
    assert.match(await confirmation(page).innerText(), /1 decision waiting.*remain saved/s);
    assert.equal(posts.length, 0);
    await navigate(page, () => anyway(page).evaluate(b => { b.click(); b.click(); }));
    await page.getByText('Log in').waitFor();
    assert.equal(posts.length, 1);
    assert.match(posts[0].postData(), /__RequestVerificationToken=/);
    assert.equal((await context.request.get(countUrl)).status(), 401);
    await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Login': 'true' });
    await click(page, page.getByText('Log in'));
    await pending(context, 1);
  });
}

for (const legacy of [false, true]) {
  for (const action of ['Remove', 'Submit', 'Save']) {
    test('interrupted sign-out permits ' + action + ' and retry, Navigation API hidden=' + legacy, async t => {
      const { page, context } = await setup(t, undefined, { block: true });
      if (legacy) await page.addInitScript(() => Object.defineProperty(window, 'navigation', { value: undefined }));
      await save(page);
      if (action !== 'Save') await click(page, menu(page, 'Decisions'));
      const path = '/Account/CheckSignOut';
      const checks = trackPosts(page, path);
      const stopped = page.waitForEvent('requestfailed', r => r.url().endsWith(path));
      const request = await pauseRequest(page, path, () => page.evaluate(() => {
        setTimeout(() => window.stop(), 400);
        document.querySelector('.signout').click();
      }));
      assert.match((await stopped).failure().errorText, /ABORT/i);
      await request.continue().catch(() => {}); // The browser already cancelled this POST.
      await pending(context, 1);

      const write = action === 'Save' ? '/review/resolve' : '/Decisions/' + action;
      const button = action === 'Save' ? resolveButton : action === 'Submit' ? '#confirm-submit' : '.remove-form button';
      if (action === 'Submit') await page.click('#submit-decisions');
      const mutation = await pauseRequest(page, write, () => page.click(button));
      await page.evaluate(() => document.getElementById('signout-form').requestSubmit());
      assert.equal(checks.length, 1);
      const response = await mutation.fetch();
      assert.equal(response.status(), 200);
      await pending(context, action === 'Save' ? 2 : 0);
      if (action === 'Remove') {
        await mutation.fulfill({ response });
        await page.locator('.remove-form').waitFor({ state: 'detached' });
      } else {
        await navigate(page, () => mutation.fulfill({ response }));
      }
      await click(page, signOut(page));
      assert.equal(checks.length, 2);
      if (action === 'Save') await confirmation(page).getByText(/2 decisions waiting/).waitFor();
      else assert.equal((await context.request.get(countUrl)).status(), 401);
    });
  }
}

for (const flags of [false, true]) {
  test('blocked script permits direct sign-out with zero pending, flags=' + flags, async t => {
    const { page, context } = await setup(t, undefined, { block: true });
    if (flags) await flag(page, 1);
    await pending(context, 0);
    const checks = trackPosts(page, '/Account/CheckSignOut');
    const box = await signOut(page).boundingBox();
    const gate = Promise.withResolvers();
    await page.route('**/Account/CheckSignOut', async route => {
      await gate.promise;
      await route.continue();
    });
    try {
      await Promise.all([page.waitForRequest('**/Account/CheckSignOut'),
        signOut(page).click({ noWaitAfter: true })]);
      await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
    } finally {
      gate.resolve();
    }
    await page.getByText('Log in').waitFor();
    assert.equal(checks.length, 1);
    assert.equal((await context.request.get(countUrl)).status(), 401);
  });
}

for (const mode of ['block', 'partial', 'throw', 'reject', 'delay', 'noSite']) {
  test('Review persists and advances once despite warning failure: ' + mode, async t => {
    const gate = Promise.withResolvers();
    const options = mode === 'delay' ? { delay: async route => {
      await gate.promise;
      await route.continue().catch(() => {});
    } } : { [mode]: true };
    try {
      const { page, context } = await setup(t, undefined, options);
      const requests = trackPosts(page, '/review/resolve');
      if (mode === 'throw' || mode === 'reject') await breakWarning(page, mode);
      const [response] = await Promise.all([page.waitForResponse('**/review/resolve'), page.click(resolveButton)]);
      assert.equal(response.status(), 200);
      await pending(context, 1);
      await page.waitForURL('**/review/3/4');
      assert.equal(requests.length, 1);
      assert.equal(await menu(page, 'Decisions').locator('.badge').textContent(), '1');
      await click(page, page.getByRole('button', { name: 'Review again' }));
      assert.equal(await page.locator('.page').getAttribute('data-re-review'), 'true');
    } finally {
      gate.resolve();
    }
  });
}

async function breakWarning(page, mode) {
  await page.evaluate(failure => {
    const fail = () => {
      if (failure === 'throw') throw new Error('warning failed');
      return Promise.reject(new Error('warning rejected'));
    };
    BroadcastChannel.prototype.postMessage = fail;
  }, mode);
}

for (const action of ['Submit', 'Remove']) {
  for (const mode of ['block', 'throw', 'reject']) {
    test(action + ' reflects the committed queue despite warning failure: ' + mode, async t => {
      const { page: editor, context } = await setup(t, undefined, { blockQueue: mode === 'block' });
      const page = await context.newPage();
      await save(editor);
      await page.setExtraHTTPHeaders({ 'X-Test-Show-Batch': 'true' });
      if (mode === 'block') await page.route(warningScript, route => route.abort());
      await page.goto('/library/Decisions');
      if (mode !== 'block') await breakWarning(page, mode);
      const path = '/Decisions/' + action;
      const requests = trackPosts(page, path);
      const submit = action === 'Submit';
      if (submit) await page.click('#submit-decisions');
      const [response] = await Promise.all([page.waitForResponse('**' + path),
        page.click(submit ? '#confirm-submit' : '.remove-form button')]);
      assert.equal(response.status(), 200);
      await pending(context, 0);
      await page.locator('.remove-form').waitFor({ state: 'detached' });
      assert.equal(await page.locator('#submitModal').isVisible(), false);
      assert.equal(await page.locator('.menu .badge').textContent(), '0');
      assert.equal(requests.length, 1);
      if (submit) {
        await page.getByText(/Decision batch 1 was submitted/).waitFor();
      } else {
        assert.equal(await page.locator('#summary-total').textContent(), 'Total: 0');
        assert.equal(await page.locator('#summary-not-duplicate').textContent(), 'Not Duplicate: 0');
        assert.ok(await page.locator('#submit-decisions').isDisabled());
      }
    });
  }
}

test('blocked warnings leave filtering, row navigation and deletion flags usable', async t => {
  const { page, context } = await setup(t, '/library/Pairs', { block: true });
  for (const legacy of [false, true]) {
    if (legacy) await page.evaluate(() => { document.querySelector('#pairsFilters').requestSubmit = undefined; });
    await navigate(page, () => page.selectOption('#tom', { index: 1 }));
    assert.ok(new URL(page.url()).searchParams.get('tom'));
    await click(page, page.getByText('Clear filters'));
    assert.equal(await page.inputValue('#tom'), '');
  }
  await click(page, page.locator('.pairs-row .work-title').first());
  assert.equal(new URL(page.url()).pathname, '/library/review/1/2');
  await flag(page, 1);
  await click(page, menu(page, 'Decisions'));
  await click(page, page.locator('#deletion-review-flags button'));
  await page.getByText(/Removed the deletion-review flag/).waitFor();
  await page.reload();
  assert.equal(await page.locator('#deletion-review-flags').count(), 0);
  await pending(context, 0);
});

test('blocked warnings preserve operation errors and unlock controls for retry', async t => {
  const { page, context, errors } = await setup(t, undefined, { block: true });
  for (const path of ['/review/resolve', '/Decisions/Remove', '/Decisions/Submit']) {
    await page.route('**' + path, route => route.fulfill({ status: 409, json: { error: 'Queue changed' } }), { times: 1 });
  }
  const seen = page.expectedDialog = [];
  const [alert] = await Promise.all([page.waitForEvent('dialog'), page.click(resolveButton)]);
  assert.equal(alert.message(), 'Queue changed');
  assert.deepEqual(seen, ['alert']);
  delete page.expectedDialog;
  await pending(context, 0);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await page.click('.remove-form button');
  await page.getByText('Queue changed').waitFor();
  assert.ok(await page.locator('.remove-form button').isEnabled());
  await page.click('#submit-decisions');
  await page.waitForSelector('#submitModal:focus');
  await page.click('#confirm-submit');
  await page.locator('#submitModal').getByText('Queue changed').waitFor();
  assert.ok(await page.locator('#confirm-submit').isEnabled());
  await page.getByRole('button', { name: 'Cancel' }).click();
  await page.locator('#submitModal').waitFor({ state: 'hidden' });
  await pending(context, 1);
  await page.click('.remove-form button');
  await page.locator('.remove-form').waitFor({ state: 'detached' });
  await pending(context, 0);
  assert.ok(errors.every(msg => /409/.test(msg)));
  errors.length = 0;
});

for (const operation of ['Review save', 'Decisions Remove']) {
  const saving = operation === 'Review save';
  const path = saving ? '/review/resolve' : '/Decisions/Remove';
  const ack = saving
    ? { saved: true, leftBibId: 1, rightBibId: 2, action: 'NotDuplicate',
        nextPairUrl: '/library/review/3/4', hasNextPair: true, reReview: false }
    : { removed: true, leftBibId: 1, rightBibId: 2, pendingCount: 0 };

  for (const [outcome, reply] of [
    ['redirect to HTML', { status: 302, headers: { location: '/library/Pairs' }, body: '' }],
    ['unexpected HTML', { contentType: 'text/html', body: '<html>Sign in</html>' }],
    ['wrong content type', { contentType: 'text/html', body: JSON.stringify(ack) }],
    ['malformed JSON', { contentType: 'application/json', body: '{' }],
    ['missing acknowledgment', { json: saving ? { nextPairUrl: ack.nextPairUrl } : { pendingCount: 0 } }],
    ['invalid marker', { json: { ...ack, [saving ? 'saved' : 'removed']: 'true' } }],
    ['different pair', { json: { ...ack, rightBibId: 4 } }],
    ['incomplete acknowledgment', { json: saving ? { ...ack, nextPairUrl: null } : { ...ack, pendingCount: undefined } }],
    ['invalid acknowledgment', { json: saving ? { ...ack, action: 'Skip' } : { ...ack, pendingCount: -1 } }],
    ['server failure', { status: 500, json: { error: 'Request failed' } }],
    ['lost before commit', null],
    ['lost after commit', null]
  ]) {
    test(operation + ' requires queue reconciliation: ' + outcome, async t => {
      const { page, context, errors } = await setup(t);
      if (saving) {
        // Keep the original document observable even if Review tries to advance.
        await page.route('**/review/*/*', route => route.fulfill({ status: 204 }));
      } else {
        await save(page);
        await click(page, menu(page, 'Decisions'));
      }
      await waitForInitialCount(page);
      const original = page.url();
      const posts = trackPosts(page, path);
      const write = await pauseRequest(page, path, () => page.click(saving ? resolveButton : '.remove-form button'));
      const committed = outcome === 'lost after commit';
      if (committed) assert.equal((await write.fetch()).status(), 200);
      const refresh = await pauseRequest(page, '/PendingCount', () => reply ? write.fulfill(reply) : write.abort());
      // A failed warning read must neither imply success nor block recovery.
      await deliver(page, refresh, { json: {} });
      const initial = saving ? 0 : 1;
      const remaining = committed ? 1 - initial : initial;
      await pending(context, remaining);
      assert.equal(page.url(), original);
      assert.equal(await menu(page, 'Decisions').locator('.badge').textContent(), String(initial));
      assert.equal(await page.evaluate(() => sessionStorage.getItem('bibDedupe:lastAction')), null);
      if (saving) {
        assert.equal(await page.locator('.controls button:enabled').count(), 0);
        assert.equal(await page.locator('.menu a[data-current-pair]').count(), 1);
      } else {
        assert.equal(await page.locator('#summary-total').textContent(), 'Total: 1');
        assert.ok(await page.isDisabled('.remove-form button'));
        assert.ok(await page.isDisabled('#submit-decisions'));
      }
      assert.ok(await signOut(page).isEnabled());
      const error = page.getByRole('alert').filter({ hasText: /could not confirm/i });
      await click(page, error.getByRole('link', { name: /Decisions/ }));
      assert.equal(page.url(), baseURL + '/library/Decisions');
      assert.equal(await page.locator('.remove-form').count(), remaining);
      assert.equal(await page.locator('#summary-total').textContent(), 'Total: ' + remaining);
      assert.equal(await page.locator('.menu .badge').textContent(), String(remaining));
      assert.equal(await page.isEnabled('#submit-decisions'), remaining > 0);
      await native(page, remaining > 0);
      assert.equal(posts.length, 1);
      assert.ok(errors.every(msg => /500|ERR_FAILED|Failed to fetch|NetworkError/.test(msg)), errors.join('\n'));
      errors.length = 0;
    });
  }
}

test('a lost Review response allows checking Decisions before retry with warnings blocked', async t => {
  const { page, context, errors } = await setup(t, undefined, { block: true });
  await page.route('**/review/resolve', route => route.abort(), { times: 1 });
  await page.click(resolveButton);
  await click(page, page.getByRole('alert').getByRole('link', { name: /Decisions/ }));
  assert.equal(await page.locator('.remove-form').count(), 0);
  await pending(context, 0);
  await click(page, menu(page, 'Current Pair'));
  await save(page);
  await pending(context, 1);
  assert.ok(errors.every(msg => /ERR_FAILED|Failed to fetch|NetworkError/.test(msg)), errors.join('\n'));
  errors.length = 0;
});

test('confirmed removal survives an unavailable count with synchronization blocked', async t => {
  const { page, context } = await setup(t, undefined, { block: true });
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await page.setExtraHTTPHeaders(countTimeout);
  const [removed] = await Promise.all([page.waitForResponse('**/Decisions/Remove'), page.click('.remove-form button')]);
  assert.deepEqual(await removed.json(), { removed: true, leftBibId: 1, rightBibId: 2, pendingCount: null });
  await page.locator('.remove-form').waitFor({ state: 'detached' });
  await pending(context, 0);
  assert.equal(await page.locator('#summary-total').textContent(), 'Total: 0');
  await native(page);
  await click(page, menu(page, 'Decisions'));
  await native(page, false);
});

test('removal updates the queue without waiting for a stalled or failed refresh', async t => {
  const { page, context } = await setup(t);
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await waitForInitialCount(page);
  const gate = Promise.withResolvers();
  await page.route('**/PendingCount', async route => {
    await gate.promise;
    await route.fulfill({ json: {} });
  }, { times: 1 });
  try {
    const [removed] = await Promise.all([page.waitForResponse('**/Decisions/Remove'),
      page.waitForRequest('**/PendingCount'), page.click('.remove-form button')]);
    assert.equal(removed.status(), 200);
    await pending(context, 0);
    await page.locator('.remove-form').waitFor({ state: 'detached', timeout: 2000 });
    assert.equal(await page.locator('#summary-total').textContent(), 'Total: 0');
    assert.equal(await page.locator('.menu .badge').textContent(), '0');
  } finally {
    gate.resolve();
  }
  await click(page, signOut(page));
  await page.getByText('Log in').waitFor();
});

for (const base of ['/library', '']) {
  test('fragment navigation exempts only a recognized document change at ' + (base || '/'), async t => {
    const { page } = await setup(t, base + '/review/1/2');
    await save(page);
    const link = menu(page, 'Decisions');
    async function pointTo(url) {
      await link.evaluate((el, href) => { el.href = href; }, url);
    }
    for (const path of ['/Decisions#one', '/Decisions/Batches#one', '/Decisions/Batches?q=1#one', '/Pairs#two']) {
      await pointTo(base + path);
      await click(page, link);
      assert.equal(page.url(), baseURL + base + path);
      await native(page);
    }
    // Reload in the same turn, well inside the navigation intent timeout.
    for (const hash of ['#three', '#three', '#']) {
      await pointTo(hash);
      const seen = page.expectedDialog = [];
      await Promise.all([page.waitForEvent('dialog'), link.evaluate(a => { a.click(); location.reload(); })]);
      delete page.expectedDialog;
      assert.deepEqual(seen, ['beforeunload']);
    }
    await pointTo(base + '/Decisions#cancelled');
    await link.evaluate(() => window.addEventListener('click', e => e.preventDefault(), { once: true }));
    await link.click();
    await native(page);
    for (const url of ['/other/Decisions#outside', 'https://example.test/Decisions#outside',
      ...(base ? ['/Decisions#outside'] : [])]) {
      await pointTo(url);
      const seen = page.expectedDialog = [];
      await link.click();
      delete page.expectedDialog;
      assert.deepEqual(seen, ['beforeunload']);
      await native(page);
    }
  });
}

test('the server rechecks an initially empty page against its own reviewer', async t => {
  const { page: editor, context, posts } = await setup(t, undefined, { blockQueue: true });
  const page = await context.newPage();
  await page.route(warningScript, route => route.abort());
  await page.goto('/library/Pairs');
  await save(editor);
  assert.equal(await page.locator('#signout-form').getAttribute('data-pending-count'), '0');
  await click(page, signOut(page));
  await pending(context, 1);
  assert.equal(posts.length, 0);
  await click(page, review(page));
  assert.equal(await page.locator('.remove-form').count(), 1);
});

for (const change of ['remove here', 'save elsewhere', 'remove elsewhere']) {
  test('delayed warning initialization reconciles a missed change: ' + change, async t => {
    const { page: editor, context } = await setup(t);
    const remove = change !== 'save elsewhere';
    if (remove) await save(editor);
    if (change === 'remove elsewhere') await click(editor, menu(editor, 'Decisions'));
    const queue = await context.newPage();
    const gate = Promise.withResolvers();
    await queue.route(warningScript, async route => {
      await gate.promise;
      await route.continue();
    }, { times: 1 });
    let refresh;
    try {
      await queue.goto('/library/Decisions', { waitUntil: 'domcontentloaded' });
      if (remove) {
        const source = change === 'remove here' ? queue : editor;
        await source.click('.remove-form button');
        await source.locator('.remove-form').waitFor({ state: 'detached' });
      } else {
        await save(editor);
      }
      await pending(context, remove ? 0 : 1);
      refresh = queue.waitForResponse('**/PendingCount');
    } finally {
      gate.resolve();
    }
    assert.deepEqual(await (await refresh).json(), { count: remove ? 0 : 1 });
    await queue.waitForLoadState();
    if (!remove) {
      await queue.keyboard.press('a');
      const seen = queue.expectedDialog = [];
      await Promise.all([queue.waitForEvent('dialog'), queue.close({ runBeforeUnload: true })]);
      delete queue.expectedDialog;
      assert.deepEqual(seen, ['beforeunload']);
    }
    await native(queue, !remove);
  });
}

test('cancelling a sign-out submit leaves the same action available', async t => {
  const { page, context, posts } = await setup(t, undefined, { block: true });
  await save(page);
  for (const button of [signOut(page), anyway(page)]) {
    await page.evaluate(() => window.addEventListener('submit', e => e.preventDefault(), { once: true }));
    await button.click();
    await checkClose(page, true);
    await pending(context, 1);
    assert.equal(posts.length, 0);
    assert.ok(await button.isEnabled());
    await click(page, button);
  }
  assert.equal(posts.length, 1);
  assert.equal((await context.request.get(countUrl)).status(), 401);
});

test('initialization while parsing refreshes a stale render before the next script loads', async t => {
  const { page: editor, context } = await setup(t);
  const page = await context.newPage();
  const parser = Promise.withResolvers();
  const script = Promise.withResolvers();
  await page.route('**/marc-comparison.js*', async route => {
    await parser.promise;
    await route.continue().catch(() => {});
  });
  await page.route(warningScript, async route => {
    await script.promise;
    await route.continue();
  });
  try {
    await page.goto('/library/review/1/2', { waitUntil: 'commit' });
    assert.equal(await page.locator('#signout-form').getAttribute('data-pending-count'), '0');
    await save(editor);
    const initial = page.waitForResponse('**/PendingCount');
    script.resolve();
    assert.deepEqual(await (await initial).json(), { count: 1 });
    assert.equal(await page.evaluate(() => document.readyState), 'loading');
  } finally {
    script.resolve();
    parser.resolve();
  }
  await page.waitForLoadState();
  await native(page);
});

test('a save during the initial count request supersedes its stale zero', { timeout: 15000 }, async t => {
  const { page: editor, context } = await setup(t);
  const page = await context.newPage();
  const initial = await holdCount(page, 0, () => page.goto('/library/Pairs'));
  const write = await pauseRequest(editor, '/review/resolve', () => editor.click(resolveButton));
  const response = await write.fetch();
  assert.equal(response.status(), 200);
  // Start observing after commit, before delivery triggers the cross-tab refresh.
  // Each release waits for its own response, ignoring unrelated focus reads.
  const fresh = await holdCount(page, 1, () => navigate(editor, () => write.fulfill({ response })));
  await fresh();
  await initial();
  await native(page);
});

test('without the Navigation API a prevented click cannot exempt an immediate reload', async t => {
  const { page: editor, context } = await setup(t);
  await save(editor);
  const page = await context.newPage();
  await page.addInitScript(() => Object.defineProperty(window, 'navigation', { value: undefined }));
  await page.goto('/review/1/2');
  await menu(page, 'Decisions').evaluate(a => { a.hash = 'queue'; });
  await click(page, menu(page, 'Decisions'));
  assert.equal(page.url(), baseURL + '/Decisions#queue');
  await page.keyboard.press('a');
  const seen = page.expectedDialog = [];
  await Promise.all([page.waitForEvent('dialog'), menu(page, 'Pair List').evaluate(link => {
    window.addEventListener('click', e => e.preventDefault(), { once: true });
    link.click();
    location.reload();
  })]);
  delete page.expectedDialog;
  assert.deepEqual(seen, ['beforeunload']);
});

test('a cancelled Navigation API event cannot exempt the next reload', async t => {
  const { page } = await setup(t);
  await save(page);
  await page.keyboard.press('a');
  if (!await page.evaluate(() => !!window.navigation)) return t.skip('Navigation API unavailable');
  const seen = page.expectedDialog = [];
  await Promise.all([page.waitForEvent('dialog'), menu(page, 'Pair List').evaluate(link => {
    window.navigation.addEventListener('navigate', e => {
      e.preventDefault();
      setTimeout(() => location.reload(), 0);
    }, { once: true });
    link.click();
  })]);
  delete page.expectedDialog;
  assert.deepEqual(seen, ['beforeunload']);
  assert.equal(new URL(page.url()).pathname, '/library/review/3/4');
  await native(page);
});

test('an aborted Navigation API attempt cannot exempt an immediate tab close', async t => {
  const { page, context } = await setup(t);
  if (!await page.evaluate(() => !!window.navigation)) return t.skip('Navigation API unavailable');
  await save(page);
  await click(page, menu(page, 'Decisions'));
  await page.keyboard.press('a');
  const aborted = await menu(page, 'Pair List').evaluate(link => new Promise(resolve => {
    window.navigation.addEventListener('navigate', event => {
      event.intercept({ handler: () => {
        window.stop();
        resolve(event.signal.aborted);
      } });
    }, { once: true });
    link.click();
  }));
  assert.equal(aborted, true);
  const seen = page.expectedDialog = [];
  const outcome = Promise.race(['dialog', 'close'].map(name => page.waitForEvent(name).then(() => name)));
  await page.close({ runBeforeUnload: true });
  assert.equal(await outcome, 'dialog');
  delete page.expectedDialog;
  assert.deepEqual(seen, ['beforeunload']);
  await pending(context, 1);
});

for (const base of ['', '/library']) {
  for (const suffix of ['', '/Index', '/Index/9']) {
    const path = base + '/Decisions' + suffix;
    test('Review decisions stays internal from ' + path, async t => {
      const { page, context, posts } = await setup(t, base + '/review/1/2');
      await save(page);
      const tab = await context.newPage();
      await tab.goto(path);
      const menuUrl = await menu(tab, 'Decisions').getAttribute('href');
      await signOut(tab).click();
      const outcome = Promise.race(['dialog', 'load'].map(type => tab.waitForEvent(type).then(() => type)));
      await review(tab).click();
      assert.equal(await outcome, 'load');
      assert.equal(tab.url(), baseURL + base + '/Decisions');
      assert.equal(menuUrl, base + '/Decisions');
      assert.equal(posts.length, 0);
      await pending(context, 1, base);
      await checkClose(tab, true);
    });
  }
}

test('reading the sign-out form without submitting cannot exempt an immediate reload', async t => {
  const { page, context } = await setup(t);
  await save(page);
  await page.keyboard.press('a');
  const seen = page.expectedDialog = [];
  const outcome = Promise.race(['dialog', 'load'].map(type => page.waitForEvent(type).then(() => type)));
  await signOut(page).evaluate(button => {
    new FormData(button.form);
    location.reload();
  });
  assert.equal(await outcome, 'dialog');
  delete page.expectedDialog;
  assert.deepEqual(seen, ['beforeunload']);
  await pending(context, 1);
});

test('a form navigation cancelled after form serialization can be retried', async t => {
  const { page, context, posts } = await setup(t, undefined, { block: true });
  if (!await page.evaluate(() => !!window.navigation)) return t.skip('Navigation API unavailable');
  await save(page);
  for (const button of [signOut(page), anyway(page)]) {
    const enabled = await button.evaluate(b => new Promise(resolve => {
      window.navigation.addEventListener('navigate', e => {
        e.preventDefault();
        setTimeout(() => resolve(!b.disabled), 0);
      }, { once: true });
      b.click();
    }));
    await pending(context, 1);
    assert.equal(posts.length, 0);
    assert.ok(enabled);
    await navigate(page, () => page.evaluate(() => document.querySelector('form[action*="/Account/"] button').click()));
  }
  assert.equal(posts.length, 1);
  assert.equal((await context.request.get(countUrl)).status(), 401);
});
