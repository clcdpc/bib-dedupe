const { before, after, test } = require('node:test');
const assert = require('node:assert/strict');
const { chromium, firefox } = require('playwright');
const engine = process.env.BROWSER === 'firefox' ? firefox : chromium;

let browser;
before(async () => { browser = await engine.launch(); });
after(async () => { await browser.close(); });

async function open(t, path = '/Pairs', options = {}, instance = browser) {
  const page = await instance.newPage({ baseURL: 'http://127.0.0.1:5180', ...options });
  page.setDefaultTimeout(10000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => {
    if (message.type() === 'error') {
      errors.push(message.text());
    }
  });
  t.after(async () => {
    await page.close();
    assert.deepEqual(errors, []);
  });
  await page.goto(path);
  return page;
}

test('data cells, padding and Review open the matching pair exactly once', async t => {
  const page = await open(t);
  const row = page.getByRole('table').locator('tbody tr').nth(1);
  assert.equal(await row.getByRole('button').count(), 0);
  const requests = [];
  page.on('request', request => {
    if (request.isNavigationRequest()) {
      requests.push(new URL(request.url()).pathname);
    }
  });
  for (const target of ['.work-title', '.work-author', '.tom-column', '.match-point-badge', 'td', '.review-btn']) {
    requests.length = 0;
    await row.locator(target).first().click(target === 'td' ? { position: { x: 2, y: 2 } } : {});
    await page.waitForURL('**/review/3/4');
    assert.deepEqual(requests, ['/review/3/4']);
    await page.goBack();
  }
});

test('Bib links and Review keep their own keyboard and pointer actions', async t => {
  const page = await open(t);
  const row = page.getByRole('table').locator('tbody tr').first();
  assert.equal(await row.getByRole('cell').count(), 9);
  assert.equal(await row.getAttribute('tabindex'), null);
  await page.locator('#hasHolds').focus();
  for (const id of [1, 2]) {
    const link = row.getByRole('link', { name: String(id) });
    await page.keyboard.press('Tab');
    assert.ok(await link.evaluate(el => el === document.activeElement));
    await link.evaluate(el => { el.innerHTML = '<span>' + el.textContent + '</span>'; });
    const nested = link.locator('span');
    for (const activate of [() => page.keyboard.press('Enter'), () => nested.click(),
      () => nested.click({ modifiers: ['Control'] })]) {
      const [popup] = await Promise.all([page.context().waitForEvent('page'), activate()]);
      await popup.waitForURL('**/bib/' + id);
      await popup.close();
      assert.equal(new URL(page.url()).pathname, '/Pairs');
    }
  }
  for (const badge of await row.locator('.match-point-badge').all()) {
    await page.keyboard.press('Tab');
    assert.ok(await badge.evaluate(el => el === document.activeElement));
  }
  await page.keyboard.press('Tab');
  assert.ok(await row.getByRole('link', { name: 'Review' }).evaluate(el => el === document.activeElement));
  await page.keyboard.press('Enter');
  await page.waitForURL('**/review/1/2');
});

test('Pair List badges reveal match values on focus and hover without copying', async t => {
  const page = await open(t);
  const row = page.locator('.pairs-row').first();
  const badge = row.locator('.match-point-badge').last();
  const tooltip = page.getByRole('tooltip');
  await page.evaluate(() => {
    navigator.clipboard.writeText = async text => { sessionStorage.copied = text; };
  });
  assert.equal(await badge.getAttribute('role'), null);
  assert.equal(await row.locator('.match-point .visually-hidden').last().textContent(), ': Value 1');
  await row.locator('.review-btn').focus();
  await page.keyboard.press('Shift+Tab');
  assert.ok(await badge.evaluate(el => el === document.activeElement));
  await tooltip.waitFor();
  assert.equal(await tooltip.innerText(), 'Value 1');
  await page.keyboard.press('Enter');
  await page.keyboard.press('Space');
  await page.keyboard.press('Tab');
  await tooltip.waitFor({ state: 'detached' });
  await badge.hover();
  await tooltip.waitFor();
  assert.equal(await tooltip.innerText(), 'Value 1');
  await badge.click();
  await page.waitForURL('**/review/1/2');
  assert.equal(await page.evaluate(() => sessionStorage.copied), undefined);
});

test('Review match buttons still copy with click, Enter and Space', async t => {
  const page = await open(t, '/review/3/4');
  const badge = page.locator('.menu .match-point-badge').last();
  assert.equal(await badge.getAttribute('role'), 'button');
  await page.evaluate(() => {
    window.copies = [];
    navigator.clipboard.writeText = async text => window.copies.push(text);
  });
  await badge.click();
  await page.keyboard.press('Enter');
  await page.keyboard.press('Space');
  assert.deepEqual(await page.evaluate(() => window.copies), ['Value 2', 'Value 2', 'Value 2']);
});

test('nested controls, non-primary clicks and dragging text stay on the list', async t => {
  const page = await open(t);
  const title = page.locator('.work-title').first();
  await title.evaluate(el => el.insertAdjacentHTML('beforeend', '<button><span>Action</span></button>'));
  await title.locator('button span').click();
  await title.click({ modifiers: ['Control'], position: { x: 2, y: 5 } });
  const { x, y } = await title.boundingBox();
  await page.mouse.move(x + 2, y + 8);
  await page.mouse.down();
  await page.mouse.move(x + 38, y + 8, { steps: 8 });
  await page.mouse.up();
  assert.ok(await page.evaluate(() => getSelection().toString().length > 0));
  await title.click({ button: 'middle', position: { x: 2, y: 5 } });
  assert.equal(new URL(page.url()).pathname, '/Pairs');
});

async function gestureFixture(t, options) {
  const page = await open(t, '/review/3/4', options);
  await page.goto('/Pairs');
  const row = page.locator('.pairs-row').first();
  assert.equal(await page.locator('[data-current-pair]').getAttribute('href'), '/review/3/4');
  const reviews = [];
  page.context().on('request', request => {
    const path = new URL(request.url()).pathname;
    if (/^\/review\//i.test(path)) reviews.push(path);
  });

  async function assertCurrentPair(expected) {
    // Read fresh session state without reloading and resetting the gesture handlers.
    const response = await page.request.get('/Pairs');
    const currentPair = await page.evaluate(html => new DOMParser().parseFromString(html, 'text/html')
      .querySelector('[data-current-pair]').getAttribute('href'), await response.text());
    assert.equal(currentPair, expected);
  }

  async function assertUnchanged() {
    await assertCurrentPair('/review/3/4');
    assert.deepEqual(reviews, []);
    assert.equal(new URL(page.url()).pathname, '/Pairs');
    assert.equal(page.context().pages().length, 1);
  }

  async function assertOpenedOnce() {
    await page.waitForURL('**/review/1/2');
    assert.deepEqual(reviews, ['/review/1/2']);
    await assertCurrentPair('/review/1/2');
  }

  async function clickWithSmallMovement() {
    const b = await row.locator('.work-title').last().boundingBox();
    const x = b.x + b.width - 10;
    const y = b.y + b.height / 2;
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + 2, y + 1);
    await page.mouse.up();
    await assertOpenedOnce();
  }
  return { page, row, assertUnchanged, assertOpenedOnce, clickWithSmallMovement };
}

for (const target of ['badge', 'nonselectable author', 'ordinary author', 'badge in another row']) {
  test('title selection allows a subsequent click on ' + target, async t => {
    const { page, row, assertUnchanged, assertOpenedOnce } = await gestureFixture(t);
    const source = target === 'badge in another row' ? page.locator('.pairs-row').nth(1) : row;
    const title = source.locator('.work-title').first();
    const { x, y, height } = await title.boundingBox();
    await page.mouse.move(x + 2, y + height / 2);
    await page.mouse.down();
    await page.mouse.move(x + 38, y + height / 2, { steps: 8 });
    await page.mouse.up();
    assert.ok(await title.evaluate(el => getSelection().containsNode(el, true) && !getSelection().isCollapsed));
    await assertUnchanged();

    const cell = row.locator(target.startsWith('badge') ? '.match-point-badge' : '.work-author').first();
    if (target === 'nonselectable author') {
      await cell.evaluate(el => { el.style.userSelect = 'none'; });
    }
    await cell.evaluate(el => el.addEventListener('click', () => {
      sessionStorage.collapsed = getSelection().isCollapsed;
    }, { once: true }));
    await cell.click();
    await assertOpenedOnce();
    assert.equal(await page.evaluate(() => sessionStorage.collapsed), String(target === 'ordinary author'));
  });
}

test('creating, replacing or extending a selection within the drag threshold leaves Current Pair unchanged', async t => {
  const { page, row, assertUnchanged } = await gestureFixture(t);
  const titles = row.locator('.work-title');
  await titles.evaluateAll(([left, right]) => {
    left.textContent = 'Title one';
    right.textContent = 'Title two';
  });

  // Control the exact boundaries between a real press and release so that
  // drag cancellation cannot mask a missing selection check.
  async function select(title, end, expected) {
    const { x, y, height } = await title.boundingBox();
    await page.mouse.move(x + 2, y + height / 2);
    await page.mouse.down();
    await title.evaluate((el, end) => getSelection().setBaseAndExtent(el.firstChild, 0, el.firstChild, end), end);
    await page.mouse.up();
    await assertUnchanged();
    assert.equal(await title.evaluate(el => getSelection().anchorNode === el.firstChild && getSelection().toString()), expected);
  }

  await select(titles.first(), 5, 'Title');
  await select(titles.last(), 5, 'Title'); // Same offsets and text, different nodes.
  await select(titles.last(), 9, 'Title two');
  await select(titles.first(), 9, 'Title one');
});

for (const [index, target] of ['left Bib', 'right Bib', 'nested Bib text', 'nested button text'].entries()) {
  test('releasing just outside ' + target + ' leaves Current Pair unchanged', async t => {
    const { page, row, assertUnchanged, clickWithSmallMovement } = await gestureFixture(t);
    const bib = row.locator('.bib-id-link').nth(index === 1 ? 1 : 0);
    if (index === 2) {
      await bib.evaluate(el => { el.innerHTML = '<span>' + el.textContent + '</span>'; });
    } else if (index === 3) {
      await bib.evaluate(el => {
        el.outerHTML = '<button style="padding:0;border:0"><span>Action</span></button>';
      });
    }
    const b = await (index === 3 ? row.locator('button') : bib).boundingBox();
    const x = Math.floor(b.x + b.width - 1);
    const y = Math.round(b.y + b.height / 2);
    const targets = await page.evaluate(([x, y]) =>
      [x, x + 2].map(px => document.elementFromPoint(px, y).tagName), [x, y]);
    assert.deepEqual(targets, [index < 2 ? 'A' : 'SPAN', 'TD']);
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + 2, y, { steps: 2 });
    await page.mouse.up();
    await assertUnchanged();
    await clickWithSmallMovement();
  });
}

for (const area of ['blank space', 'title text', 'outside the table']) {
  test('dragging out and back (' + area + ') does not activate Review', async t => {
    const { page, row, assertUnchanged, clickWithSmallMovement } = await gestureFixture(t);
    const b = await row.locator('.work-title').first().boundingBox();
    const x = Math.floor(b.x + (area === 'title text' ? 2 : b.width - 35));
    const y = Math.round(b.y + b.height / 2);
    await page.mouse.move(x, y);
    await page.mouse.down();
    if (area === 'outside the table') {
      // A single move outside must be seen even if no intermediate event reaches the row.
      await page.mouse.move(x, (await page.locator('.pairs-table').boundingBox()).y - 10);
    } else {
      await page.mouse.move(x + 30, y, { steps: 10 });
      assert.equal(await page.evaluate(() => getSelection().isCollapsed), area === 'blank space');
    }
    await page.mouse.move(x, y, { steps: area === 'outside the table' ? 1 : 10 });
    await page.mouse.up();
    await assertUnchanged();
    assert.ok(await page.evaluate(() => getSelection().isCollapsed));
    await clickWithSmallMovement();
  });
}

test('a rapid return drag stays cancelled when Chromium combines moves', async t => {
  const { page, row, assertUnchanged, clickWithSmallMovement } = await gestureFixture(t);
  const title = row.locator('.work-title').first();
  const b = await title.boundingBox();
  await title.evaluate(el => el.addEventListener('pointerdown', event => {
    window.start = event;
  }, { once: true }));
  await page.mouse.move(b.x + b.width - 36, b.y + b.height / 2);
  await page.mouse.down();
  // Native move batching depends on frame timing. Only simulate the batched
  // move, leaving the press, release and resulting click to Chromium.
  await page.evaluate(() => {
    const { target, pointerId, clientX, clientY } = window.start;
    const move = { pointerId, clientX, clientY, pointerType: 'mouse', isPrimary: true, buttons: 1, bubbles: true };
    const coalescedEvents = [clientX + 30, clientX].map(x =>
      new PointerEvent('pointermove', { ...move, clientX: x }));
    target.dispatchEvent(new PointerEvent('pointermove', { ...move, coalescedEvents }));
  });
  await page.mouse.up();
  await assertUnchanged();
  await clickWithSmallMovement();
});

test('dragging across blank space or releasing outside the table does not activate Review', async t => {
  const { page, row, assertUnchanged, clickWithSmallMovement } = await gestureFixture(t);
  const { x, y, width } = await row.locator('.work-title').first().boundingBox();
  for (const endX of [x + width - 3, 2]) {
    await page.mouse.move(x + width - 35, y + 12);
    await page.mouse.down();
    await page.mouse.move(endX, y + 12, { steps: 8 });
    await page.mouse.up();
    await assertUnchanged();
  }
  await clickWithSmallMovement();
});

test('touch scrolling cancels row activation and the next tap opens Review', { skip: engine === firefox && 'Requires CDP' }, async t => {
  const { page, row, assertUnchanged } = await gestureFixture(t, { hasTouch: true });
  const session = await page.context().newCDPSession(page);
  const { x, y } = await row.locator('.work-title').first().boundingBox();
  await page.evaluate(() => {
    document.addEventListener('pointercancel', () => { window.cancelled = true; }, { once: true });
    document.addEventListener('scrollend', () => { window.scrolled = true; }, { once: true });
  });
  // Space the input timestamps like a slow swipe so the tap doesn't stop a fling.
  let timestamp = Date.now() / 1000;
  for (const [type, dy] of [['touchStart', 10], ['touchMove', -30], ['touchMove', -80], ['touchEnd']]) {
    timestamp += 0.2;
    await session.send('Input.dispatchTouchEvent', {
      type, timestamp, touchPoints: dy === undefined ? [] : [{ x: x + 20, y: y + dy }]
    });
  }
  await page.waitForFunction(() => window.cancelled && window.scrolled && scrollY > 0);
  await assertUnchanged();
  await row.locator('.work-title').first().tap();
  await page.waitForURL('**/review/1/2');
});

test('Holds stays labelled and aligned for each selection and wraps with its select', async t => {
  const page = await open(t);
  const holds = page.getByRole('combobox', { name: 'Holds', exact: true });
  for (const [value, count] of [['', 10], ['true', 9], ['false', 1]]) {
    if (value) {
      await holds.selectOption(value);
      await page.waitForURL('**/Pairs?**hasHolds=' + value);
    }
    assert.equal(await holds.inputValue(), value);
    assert.equal(await page.locator('.pairs-row').count(), count);
    for (const width of [1280, 320]) {
      await page.setViewportSize({ width, height: 800 });
      const label = await page.locator('label[for="hasHolds"]').boundingBox();
      const select = await holds.boundingBox();
      assert.ok(label.height > 0 && label.y + label.height <= select.y && label.x === select.x);
      assert.ok(select.x + select.width <= width);
      if (width === 1280) {
        const bottoms = await page.locator('#pairsFilters select, #pairsFilters button')
          .evaluateAll(controls => controls.map(el => el.getBoundingClientRect().bottom));
        assert.ok(Math.max(...bottoms) - Math.min(...bottoms) <= 1);
      }
    }
  }
  assert.equal(await page.locator('.work-title').first().innerText(), 'Left Title 6');
  await page.locator('#tom').selectOption('1');
  await page.waitForURL('**tom=1&**');
  await page.locator('#matchType').selectOption('Secondary');
  await page.waitForURL('**matchType=Secondary&**');
  await page.locator('.work-title').first().click();
  await page.waitForURL('**/review/11/12');
  await page.getByRole('link', { name: 'Pair List' }).click();
  assert.equal(await page.locator('[data-current-pair]').getAttribute('href'), '/review/11/12');
  assert.deepEqual(await page.locator('#pairsFilters select').evaluateAll(list => list.map(el => el.value)),
    ['1', 'Secondary', 'false']);
  await page.getByRole('button', { name: 'Clear filters' }).click();
  await page.waitForSelector('.pairs-row:nth-child(10)');
  assert.equal(await holds.inputValue(), '');
});

test('Review navigation, match badges and counts fit without overlap', async t => {
  const page = await open(t, '/review/3/4');
  await page.evaluate(() => {
    document.querySelectorAll('.menu-hold-summary__count').forEach((el, i) => {
      el.textContent = ['L: 123', 'T: 579', 'R: 456'][i];
    });
    const point = document.querySelector('.menu .match-point');
    for (const label of ['ISBN', 'Title & Author', 'OCLC']) {
      const copy = point.cloneNode(true);
      copy.firstElementChild.textContent = label;
      point.parentElement.append(copy);
    }
  });
  for (const width of [989, 1440, 1200, 1024, 768, 390, 320]) {
    await page.setViewportSize({ width, height: 800 });
    const menu = await page.locator('.menu').boundingBox();
    const boxes = await page.locator('.menu-links a, .menu .match-point-badge, .menu-hold-summary__label, .menu-hold-summary__count, .signout')
      .evaluateAll(items => items.map(el => el.getBoundingClientRect().toJSON()));
    assert.equal(boxes.length, 14);
    for (const [i, box] of boxes.entries()) {
      assert.ok(box.left >= 0 && box.right <= width && box.width && box.height, width + 'px: clipped item ' + i);
      assert.ok(box.top >= menu.y && box.bottom <= menu.y + menu.height);
      for (const other of boxes.slice(i + 1)) {
        assert.ok(box.right <= other.left || other.right <= box.left || box.bottom <= other.top || other.bottom <= box.top,
          width + 'px: overlap at item ' + i);
      }
    }
    if (width >= 1200) {
      assert.ok(Math.max(...boxes.map(b => b.top)) < Math.min(...boxes.map(b => b.bottom)));
    }
    const controls = page.locator('.menu a, .menu button, .menu [role=button]');
    await controls.first().focus();
    for (const control of await controls.all()) {
      assert.ok(await control.evaluate(el => el === document.activeElement));
      await control.click({ trial: true });
      // Leave the badge before tabbing so its hover tooltip dismisses.
      await page.mouse.move(0, 0);
      await page.keyboard.press('Tab');
    }
  }
});

test('a tall summary stays readable and leaves Review reachable at high zoom', async t => {
  const page = await open(t, '/review/3/4');
  await page.setViewportSize({ width: 320, height: 200 });
  const badge = page.locator('.menu .match-point-badge').first();
  await badge.evaluate(el => { el.textContent = 'InternationalStandardBookNumberAndMoreCharacters'; });
  assert.ok(await badge.evaluate(el => el.scrollHeight <= el.clientHeight && el.scrollWidth <= el.clientWidth));
  const pane = page.locator('#leftDiv');
  await pane.scrollIntoViewIfNeeded();
  assert.ok(await pane.evaluate(el => el.clientHeight > 0 && el.getBoundingClientRect().top < innerHeight));
});

test('MARC links open exact local destinations and preserve the comparison', async t => {
  const page = await open(t);
  const pairLinks = await page.locator('.pairs-row').first().locator('.bib-id-link')
    .evaluateAll(links => links.map(a => a.href));
  await page.goto('/review/1/2');
  await page.locator('.controls button:enabled').first().waitFor();
  const review = page.url();
  const state = () => page.evaluate(() => ({
    pair: { ...document.querySelector('.page').dataset },
    scroll: [...document.querySelectorAll('.tab-pane.active')].map(p => p.scrollTop),
    available: [...document.querySelectorAll('.controls button')].map(b => !b.disabled)
  }));
  for (const [index, side] of ['left', 'right'].entries()) {
    const id = index + 1;
    const pane = page.locator('#' + side + 'Div');
    const resource = 'http://127.0.0.1:5180/resource/' + id;
    const destinations = [pairLinks[index], resource + '?format=audio&title=a%20book#part-2',
      resource + '?format=ebook'];
    if (side === 'left') destinations.push(resource + '?long=' + 'x'.repeat(200));
    const links = pane.getByRole('link');
    assert.equal(await links.count(), destinations.length);
    assert.equal(await links.first().textContent(), String(id));
    assert.equal(await pane.locator('.sf[data-marc-code=u][data-marc-tag="856"]').first()
      .getAttribute('title'), '856 $u — URL');
    const relative = pane.locator('.val').filter({ hasText: /^\/relative$/ });
    assert.equal(await relative.count(), 1);
    assert.equal(await relative.locator('a').count(), 0);

    for (const key of [false, true]) {
      if (key) await page.locator('button[data-tab="' + side + '-items"]').focus();
      for (const [i, url] of destinations.entries()) {
        const link = links.nth(i);
        if (key) {
          await page.keyboard.press('Tab');
          // Firefox includes the scrollable pane itself in sequential keyboard navigation.
          if (i === 0 && await pane.evaluate(p => document.activeElement === p)) {
            await page.keyboard.press('Tab');
          }
          // Paired rows without links are now tab stops in the same table order.
          while (await pane.evaluate(p => p.contains(document.activeElement) && document.activeElement.matches('tr'))) {
            await page.keyboard.press('Tab');
          }
          assert.ok(await link.evaluate(a => document.activeElement === a &&
            getComputedStyle(a).outlineStyle !== 'none'));
        } else {
          await link.click({ trial: true });
        }
        assert.ok(await link.evaluate(a => getComputedStyle(a).textDecorationLine.includes('underline')));
        // Let scroll synchronization settle. Each pane can have a different maximum scrollTop.
        await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
        const before = await state();
        const [popup] = await Promise.all([page.context().waitForEvent('page'),
          key ? page.keyboard.press('Enter') : link.click()]);
        await popup.waitForLoadState();
        assert.equal(popup.url(), url);
        assert.equal(await popup.evaluate(() => window.opener), null);
        assert.equal(page.context().pages().length, 2);
        await popup.close();
        assert.equal(page.url(), review);
        assert.deepEqual(await state(), before);
      }
    }
  }
});

async function checkNavigation(page, link, destination, keyboard = false) {
  const context = page.context();
  const original = page.url();
  assert.equal(await link.evaluate(a => a.href), destination);
  const requests = [];
  const onResponse = response => {
    if (response.request().isNavigationRequest()) requests.push([response.url(), response.status()]);
  };
  context.on('response', onResponse);
  const [popup] = await Promise.all([
    context.waitForEvent('page', { timeout: 10000 }),
    keyboard ? link.press('Enter') : link.click()
  ]);
  await popup.waitForLoadState();
  context.off('response', onResponse);
  assert.deepEqual(requests, [[destination.split('#')[0], 200]]);
  assert.equal(popup.url(), destination);
  assert.equal(await popup.evaluate(() => window.opener), null);
  assert.equal(context.pages().length, 2);
  await popup.close();
  assert.equal(page.url(), original);
}

test('Encoded 856 links retain their text, attributes and navigation in both panes', async t => {
  const page = await open(t, '/review/1/2', { extraHTTPHeaders: { 'X-Test-Resources': '1' } });
  await page.context().route('https://catalog.example.org/**', route => route.fulfill({ body: 'Catalog' }));
  for (const side of ['left', 'right']) {
    for (const url of ['https://catalog.example.org/search?q=Les%20Mis%C3%A9rables',
      'https://catalog.example.org/Les%20Mis%c3%a9rables?name=a%2Fb&name=c%3Fd#Caf%C3%A9%20Music']) {
      const value = page.locator('#' + side + 'Div .sf .val').getByText(url, { exact: true });
      const link = page.locator('#' + side + 'Div .sf a').filter({ hasText: url });
      assert.equal(await link.count(), 1, url);
      assert.equal(await value.innerText(), url);
      assert.equal(await link.getAttribute('href'), url);
      await checkNavigation(page, link, url, side === 'right');
    }
  }
});

test('Only canonical IPv4 suffixes in IPv6 resource links allow navigation', async t => {
  const page = await open(t, '/review/1/2', { extraHTTPHeaders: { 'X-Test-Resources': '1' } });
  const original = page.url();
  const requests = [];
  await page.context().route(/^https:/, route => {
    requests.push(route.request().url());
    return route.fulfill({ body: 'Catalog' });
  });
  for (const url of ['https://[::ffff:192.0.2.09]/catalog', 'https://[::ffff:192.0.2.010]/catalog']) {
    const values = page.locator('.sf .val').filter({ hasText: url });
    assert.deepEqual(await values.allTextContents(), [url, url]);
    assert.equal(await values.locator('a').count(), 0, url);
    await values.first().click();
  }
  assert.deepEqual(requests, []);
  assert.equal(page.context().pages().length, 1);
  assert.equal(page.url(), original);

  for (const [url, destination] of [
    ['https://[::ffff:192.0.2.10]/catalog', 'https://[::ffff:c000:20a]/catalog'],
    ['https://[::ffff:127.0.0.1]:8443/catalog', 'https://[::ffff:7f00:1]:8443/catalog'],
    ['https://[::ffff:127.0.0.1]:443/Les%20Mis%c3%a9rables', 'https://[::ffff:7f00:1]/Les%20Mis%c3%a9rables']
  ]) {
    const links = page.getByRole('link', { name: url, exact: true });
    assert.deepEqual(await links.allTextContents(), [url, url]);
    assert.equal(await links.first().getAttribute('href'), url);
    await checkNavigation(page, links.first(), destination);
    assert.equal(requests.at(-1), destination);
  }
});

test('Numeric 856 host labels rejected by the browser stay plain text', async t => {
  const page = await open(t, '/review/1/2', { extraHTTPHeaders: { 'X-Test-Resources': '1' } });
  for (const host of ['books.0xAB', 'books.0Xab.', 'books.0x', 'books.09', 'books.0xAB.example.org']) {
    const url = 'https://' + host + '/catalog';
    const accepted = await page.evaluate(s => URL.canParse(s), url);
    assert.equal(accepted, host === 'books.0xAB.example.org');
    const values = page.locator('.sf .val').filter({ hasText: url });
    assert.deepEqual(await values.allTextContents(), [url, url]);
    assert.equal(await values.locator('a').count(), accepted ? 2 : 0, url);
  }
});

const origin = 'http://127.0.0.1:5180';
const external = 'https://leap.example.org/bib/';
for (const [template, base, prefix, suffix = ''] of [
  ['bib/{0}', '', origin + '/bib/'],
  ['bib/{bibId}', '/library', origin + '/library/bib/'],
  ['bib/', '/library', origin + '/library/bib/'],
  ['?id={bibId}&view=full#details', '/library', origin + '/library/Pairs?id=', '&view=full#details'],
  ['~/bib/{0}', '/library', origin + '/library/bib/'],
  ['bib/{0}?view=a%2Fb&view=full#title', '/library', origin + '/library/bib/', '?view=a%2Fb&view=full#title'],
  ['/bib/{0}', '/library', origin + '/bib/'],
  ['/bib/{bibId}', '/library', origin + '/bib/'],
  [external + '{0}', '/library', external],
  [external + '{bibId}', '/library', external],
  [external, '/library', external]
]) {
  test('Leap destinations from Pair List and Review for ' + template, async t => {
    const page = await open(t, base + '/Pairs', { extraHTTPHeaders: { 'X-Test-Leap': template } });
    await page.context().route(external + '**', route => route.fulfill({ body: 'Leap' }));
    const pair = page.locator('.pairs-row').first();
    for (const id of [1, 2]) {
      await checkNavigation(page, pair.getByRole('link', { name: String(id), exact: true }), prefix + id + suffix);
    }
    await page.goto(base + '/review/1/2' + (base ? '/' : ''));
    for (const [side, id] of [['left', 1], ['right', 2]]) {
      const link = page.locator('#' + side + 'Div').getByRole('link', { name: String(id), exact: true });
      await checkNavigation(page, link, prefix + id + suffix, true);
    }
  });
}

test('Leap links in batch history resolve from the application base', async t => {
  const page = await open(t, '/library/Decisions/Batches', { extraHTTPHeaders: { 'X-Test-Leap': 'bib/{0}' } });
  await page.locator('.batch-details-toggle').click();
  const table = page.locator('.batch-history-table');
  for (const id of [1, 2]) {
    await checkNavigation(page, table.getByRole('link', { name: String(id), exact: true }), origin + '/library/bib/' + id);
  }
});

test('Leap links in Decisions and re-review retain the pending decision', async t => {
  const path = '/library/review/1/2';
  const page = await open(t, path, { extraHTTPHeaders: { 'X-Test-Leap': 'bib/{0}' } });
  await Promise.all([page.waitForURL(url => url.pathname !== path),
    page.locator('.controls button[data-action="NotDuplicate"]').click()]);
  await page.goto('/library/Decisions/');
  const row = page.locator('#decision-table tbody tr');
  assert.equal(await row.getAttribute('data-unavailable'), 'false');
  for (const id of [1, 2]) {
    await checkNavigation(page, row.getByRole('link', { name: String(id), exact: true }), origin + '/library/bib/' + id);
  }
  await page.goto(path);
  const state = () => page.locator('.page').evaluate(p => ({ ...p.dataset }));
  const before = await state();
  assert.equal(before.reReview, 'true');
  assert.equal(before.reReviewAction, 'NotDuplicate');
  for (const [side, id] of [['left', 1], ['right', 2]]) {
    const pane = page.locator('#' + side + 'Div');
    await checkNavigation(page, pane.getByRole('link', { name: String(id), exact: true }), origin + '/library/bib/' + id, true);
    await checkNavigation(page, pane.locator('.sf a').first(), origin + '/resource/' + id + '?format=audio&title=a%20book#part-2', true);
    assert.deepEqual(await state(), before);
  }
  await page.reload();
  assert.deepEqual(await state(), before);
});

test('MARC without Leap configuration keeps both IDs as text', async t => {
  const page = await open(t, '/review/1/2', { extraHTTPHeaders: { 'X-Test-No-Leap': '1' } });
  const ids = page.locator('tr:has(.t[data-marc-tag="001"]) .val');
  assert.deepEqual(await ids.allTextContents(), ['1', '2']);
  assert.equal(await ids.locator('a').count(), 0);
  assert.equal(await page.locator('.sf a').count(), 5);
});

test('MARC resource text can be selected and copied and long links wrap in aligned rows', async t => {
  const page = await open(t, '/review/1/2');
  await page.locator('.menu .match-point-badge').last().hover();
  await page.getByRole('tooltip').waitFor();
  assert.equal(await page.getByRole('tooltip').innerText(), 'Value 1');
  await page.mouse.move(0, 0);
  await page.getByRole('tooltip').waitFor({ state: 'detached' });
  const link = page.locator('#leftDiv .sf a').first();
  assert.equal(await link.count(), 1);
  await link.evaluate(a => {
    getSelection().selectAllChildren(a);
    document.addEventListener('copy', event => {
      window.copied = getSelection().toString();
      event.preventDefault();
    }, { once: true });
  });
  await page.keyboard.press('Control+c');
  assert.equal(await page.evaluate(() => window.copied), await link.textContent());
  for (const width of [1440, 1024, 989, 768, 390, 320]) {
    await page.setViewportSize({ width, height: 800 });
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const panes = page.locator('.tab-pane.active');
    assert.ok(await panes.evaluateAll(items => items.every(p => p.scrollWidth <= p.clientWidth)), width + 'px');
    assert.ok(await page.locator('#leftDiv .sf a').last().evaluate(a => a.getClientRects().length > 1));
    const [left, right] = await panes.evaluateAll(items => items.map(p =>
      [...p.querySelectorAll('tr')].map(row => [row.querySelector('.t').dataset.marcTag, row.offsetHeight])));
    assert.deepEqual(left, right, width + 'px');
  }
});

function comparison(t, orientation = 'normal', options = {}) {
  return open(t, '/review/1/2', { extraHTTPHeaders: { 'X-Test-Comparison': orientation }, ...options });
}

function field(page, side, value) {
  return page.locator('#' + side + 'Div tr').filter({ has: page.getByText(value, { exact: true }) });
}

for (const orientation of ['normal', 'reverse']) {
  test('MARC comparison preserves the rendered data and aligns real counterparts ' + orientation, async t => {
    const page = await comparison(t, orientation);
    const panes = page.locator('.tab-pane.active');
    const original = await page.evaluate(async () => {
      const html = await (await fetch(location.href)).text();
      const doc = new DOMParser().parseFromString(html, 'text/html');
      return [...doc.querySelectorAll('.marc-table')].map(table =>
        [...table.rows].map(row => row.textContent).sort());
    });
    const verify = async () => {
      const actual = await panes.evaluateAll(items => items.map(p =>
        [...p.querySelectorAll('tr:not(.placeholder-row)')].map(row => row.textContent).sort()));
      assert.deepEqual(actual, original);
      const rows = await panes.evaluateAll(items => items.map(p =>
        [...p.querySelectorAll('tr')].map(row => row.querySelector('.val')?.textContent ?? null)));
      if (orientation === 'reverse') rows.reverse();
      const [a, b] = rows;
      assert.equal(a.length, b.length);
      assert.equal(a.length, 254); // 10 pairs and 244 one-sided fields
      for (const [i, value] of a.entries()) {
        if (value === 'TIE' || value === 'EXTRA' || value?.startsWith('Note ') || value?.startsWith('Subject ')) {
          assert.equal(b[i], null);
        } else if (value === null) {
          assert.match(b[i], /^(TIE|Note )/);
        } else if (i >= 4) {
          assert.equal(value, b[i]);
        }
      }
      assert.equal(await page.locator('.placeholder-row:not([aria-hidden=true]), .placeholder-row[tabindex]').count(), 0);
      assert.equal(await page.locator('.placeholder-row').count(), 244);
      assert.equal(await page.locator('.marc-table .sf a').count(), 3);
      assert.deepEqual(await page.locator('.marc-difference .val').allTextContents().then(values => values.sort()),
        ['Description A', 'Description B ' + 'x'.repeat(125), 'Inserted']);
    };
    await verify();
    await page.evaluate(() => { window.originalLink = document.querySelector('.marc-table a'); });
    await page.addScriptTag({ url: '/js/clc-dedupe.js' });
    await verify();
    assert.ok(await page.evaluate(() => window.originalLink === document.querySelector('.marc-table a')));
  });
}

async function checkGeometry(page) {
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const metrics = await page.locator('.tab-pane.active').evaluateAll(panes => {
    const [left, right] = panes.map(p => [...p.querySelectorAll('tr')].map(r => r.getBoundingClientRect()));
    const origins = panes.map(p => {
      const bar = p.parentElement.querySelector('.tab-buttons').getBoundingClientRect();
      return [bar.top, bar.bottom, p.getBoundingClientRect().top,
        p.querySelector('.marc-table').getBoundingClientRect().top, p.querySelector('tr').getBoundingClientRect().top];
    });
    return {
      width: innerWidth,
      origins,
      readable: panes.every(p => p.clientHeight >= parseFloat(getComputedStyle(p).lineHeight)),
      positions: panes.map(p => p.scrollTop),
      overflow: panes.some(p => p.scrollWidth > p.clientWidth),
      drift: Math.max(...left.map((r, i) => Math.abs(r.top - right[i].top))),
      height: Math.max(...left.map((r, i) => Math.abs(r.height - right[i].height)))
    };
  });
  assert.ok(metrics.readable, JSON.stringify(metrics));
  assert.ok(metrics.origins[0].every((y, i) => Math.abs(y - metrics.origins[1][i]) < 1), JSON.stringify(metrics));
  assert.ok(!metrics.overflow && metrics.drift < 1 && metrics.height < 1, JSON.stringify(metrics));
  return metrics.positions;
}

async function checkTabLabels(page) {
  const labels = await page.getByRole('button', { name: /^(MARC|Items \(\d+\))$/ }).evaluateAll(buttons =>
    buttons.map(button => {
      const range = document.createRange();
      range.selectNodeContents(button);
      const lines = [...range.getClientRects()];
      const box = button.getBoundingClientRect();
      return {
        text: button.textContent,
        wrapped: lines.length > 1,
        fits: button.parentElement.scrollWidth <= button.parentElement.clientWidth &&
          lines.every(r => r.left >= box.left - 1 && r.right <= box.right + 1 &&
            r.top >= box.top - 1 && r.bottom <= box.bottom + 1)
      };
    }));
  assert.equal(labels.length, 4);
  assert.ok(labels.every(label => label.fits), JSON.stringify(labels));
  return labels.filter(label => label.wrapped).length;
}

test('MARC origins with unequal item counts and wrapping tabs', async t => {
  const firefoxPrefs = { 'font.minimum-size.x-western': 18 };
  const instance = await engine.launch(engine === firefox
    ? { firefoxUserPrefs: firefoxPrefs } : { ignoreDefaultArgs: ['--hide-scrollbars'] });
  t.after(() => instance.close());
  const viewport = engine === firefox ? { width: 340, height: 650 } : { width: 320, height: 230 };
  for (const [a, b, orientation] of [[1, 10], [1, 10, 'reverse'], [1, 1000], [1, 1000, 'reverse'], [0, 100], [10, 10]]) {
    const counts = orientation ? [b, a] : [a, b];
    await t.test(counts.join(' vs '), async t => {
      const page = await open(t, '/review/1/2', {
        viewport, extraHTTPHeaders: { 'X-Test-Comparison': orientation || 'normal', 'X-Test-Item-Counts': [a, b].join(',') }
      }, instance);
      assert.deepEqual(await page.locator('button[data-tab$="-items"]').allTextContents(),
        counts.map(n => 'Items (' + n + ')'));
      await checkGeometry(page);
      await checkTabLabels(page);
      for (const [side, fraction] of [['left', 0.5], ['right', 1]]) {
        await page.locator('#' + side + 'Div').evaluate((p, f) => { p.scrollTop = p.scrollHeight * f; }, fraction);
        await page.waitForFunction(() => leftDiv.scrollTop > 0 && leftDiv.scrollTop === rightDiv.scrollTop);
        await checkGeometry(page);
      }
      if (a !== 1 || b !== 1000) return;

      const wraps = new Set();
      for (const side of ['left', 'right']) {
        await page.locator('button[data-tab=' + side + '-items]').click();
        await page.setViewportSize({ width: 1200, height: 650 });
        assert.ok(await page.locator('#' + side + 'Items').isVisible());
        assert.equal(await page.locator('.marc-table:visible').count(), 1);
        await page.locator('button[data-tab=' + side + '-marc]').click();
        await checkGeometry(page);
        const wide = await page.locator('.tab-buttons').first().boundingBox();
        for (const width of [390, 360, 350, 340, 330, 320, 300, 280, 260, 1200]) {
          await page.setViewportSize({ width, height: viewport.height });
          await checkGeometry(page);
          wraps.add(await checkTabLabels(page));
        }
        assert.equal((await page.locator('.tab-buttons').first().boundingBox()).height, wide.height);
      }
      assert.deepEqual(wraps, new Set([0, 1, 2]));
    });
  }
});

if (engine === firefox) {
  test('MARC panes remain readable below tall tabs at a large minimum font size', async t => {
    const large = await firefox.launch({ firefoxUserPrefs: { 'font.minimum-size.x-western': 24 } });
    t.after(() => large.close());
    const page = await open(t, '/review/1/2', {
      viewport: { width: 340, height: 230 },
      extraHTTPHeaders: { 'X-Test-Comparison': 'normal', 'X-Test-Item-Counts': '1,1000' }
    }, large);
    for (const width of [340, 320]) {
      await page.setViewportSize({ width, height: 230 });
      await checkGeometry(page);
      await checkTabLabels(page);
      await page.locator('#leftDiv').scrollIntoViewIfNeeded();
      await page.locator('#leftDiv').hover();
      await page.mouse.wheel(0, 500);
      await page.waitForFunction(() => leftDiv.scrollTop > 0 && leftDiv.scrollTop === rightDiv.scrollTop);
      await checkGeometry(page);
    }
  });
}

for (const failure of ['blocked script', 'initialization exception']) {
  test('MARC comparison recovers on reload after ' + failure, async t => {
    const path = '/library/review/1/2';
    const page = await browser.newPage({ baseURL: origin, extraHTTPHeaders: { 'X-Test-Comparison': 'normal' } });
    t.after(() => page.close());
    const errors = [], diagnostics = [], posts = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => {
      if (message.type() === 'error') diagnostics.push(message.text());
    });
    await page.goto(path);
    await Promise.all([page.waitForURL(url => url.pathname !== path),
      page.locator('.controls button[data-action="NotDuplicate"]').click()]);
    page.on('request', request => {
      if (request.method() === 'POST') posts.push(request.url());
    });
    // Firefox may retry a failed speculative request when it reaches the script tag.
    const script = '**/marc-comparison.js*';
    await page.route(script, async route => {
      if (failure === 'blocked script') return route.abort();
      const response = await route.fetch();
      await route.fulfill({
        contentType: 'text/javascript',
        headers: { 'Cache-Control': 'no-store' },
        body: await response.text() +
          '\nMarcComparison.differences = () => { throw new Error("injected failure"); };'
      });
    });

    await page.goto(path);
    const alert = page.getByRole('alert').filter({ hasText: /MARC comparison/i });
    assert.ok(await alert.isVisible(), JSON.stringify({ errors, diagnostics }));
    assert.doesNotMatch(await alert.innerText(), /injected failure|ReferenceError|TypeError/);
    assert.ok(diagnostics.some(text => /MARC comparison/i.test(text)));
    assert.equal(await page.locator('.frames:visible, .controls:visible').count(), 0);
    assert.ok(await page.getByRole('link', { name: 'Pair List' }).isVisible());
    assert.equal(await page.locator('[data-current-pair]').getAttribute('href'), path);
    const state = () => page.locator('.page').evaluate(p => ({ ...p.dataset }));
    const pending = await state();
    assert.equal(pending.reReviewAction, 'NotDuplicate');
    const decisionCount = page.getByRole('link', { name: /Decisions/ }).locator('.badge');
    assert.equal(await decisionCount.textContent(), '1');

    await page.unroute(script);
    diagnostics.length = 0;
    await alert.getByRole('link', { name: /reload/i }).click();
    await page.locator('.controls button:enabled').first().waitFor();
    assert.equal(page.url(), origin + path);
    assert.equal(await alert.count(), 0);
    assert.deepEqual(await state(), pending);
    assert.equal(await decisionCount.textContent(), '1');
    assert.equal(await page.locator('.marc-difference').count(), 3);
    await checkGeometry(page);
    assert.deepEqual(posts, []);
    assert.deepEqual(errors, []);
    assert.deepEqual(diagnostics, []);
  });
}

test('Reload Review keeps the assigned pair when another tab changes filters', async t => {
  const context = await browser.newContext({ baseURL: origin });
  t.after(() => context.close());
  const page = await context.newPage();
  const script = '**/marc-comparison.js*';
  await page.route(script, route => route.abort());
  await page.goto('/library/review');
  const current = page.locator('[data-current-pair]');
  assert.equal(await current.getAttribute('href'), '/library/review/1/2');
  await page.unroute(script);
  // A fresh request to the generic Review route would now select a different pair.
  const other = await context.newPage();
  await other.goto('/library/Pairs?tom=3');
  await other.close();
  await page.getByRole('alert').getByText(/Reload Review/).click();
  await page.locator('.marc-table').first().waitFor();
  assert.equal(await current.getAttribute('href'), '/library/review/1/2');
});

test('MARC comparison keeps wrapped fields aligned through resize, hidden tabs and scrolling', async t => {
  const page = await comparison(t);
  await checkGeometry(page);
  for (const width of [1600, 1440, 1200, 1073, 1024, 989, 871, 768, 390, 320, 1351]) {
    await page.setViewportSize({ width, height: width === 320 ? 230 : 650 });
    await checkGeometry(page);
  }
  for (const side of ['left', 'right']) {
    await page.locator('button[data-tab=' + side + '-items]').click();
    await page.setViewportSize({ width: side === 'left' ? 989 : 1200, height: 460 });
    await page.locator('.marc-table:visible').first().locator('tr').first().scrollIntoViewIfNeeded();
    await page.locator('.tab-pane.active .marc-table tr').nth(4).hover();
    await page.mouse.wheel(0, 900);
    await page.waitForFunction(() => document.querySelector('.tab-pane.active[id$=Div]').scrollTop > 0);
    await page.locator('button[data-tab=' + side + '-marc]').click();
    const [position] = await checkGeometry(page);
    assert.ok(position > 0);
    await page.locator('#' + side + 'Div').hover();
    await page.mouse.wheel(0, 800);
    await page.waitForFunction(y => leftDiv.scrollTop > y && leftDiv.scrollTop === rightDiv.scrollTop, position);
    await checkGeometry(page);
  }
});

// A correct first frame can still be undone by the other pane's queued scroll.
async function settledScroll(page) {
  return page.evaluate(async () => {
    let previous, stable = 0;
    for (let frame = 0; frame < 120; frame++) {
      await new Promise(requestAnimationFrame);
      const positions = [leftDiv, rightDiv].map(p => [p.scrollLeft, p.scrollTop]);
      const current = JSON.stringify(positions);
      stable = current === previous ? stable + 1 : 0;
      if (stable === 4) return positions;
      previous = current;
    }
    throw new Error('MARC scrolling did not settle at ' + previous);
  });
}

async function checkScroll(page, y) {
  assert.deepEqual(await settledScroll(page), [[0, y], [0, y]]);
  assert.deepEqual(await checkGeometry(page), [y, y]);
}

const shortViewport = { width: 600, height: 305 };

for (const side of ['left', 'right']) {
  test('MARC scroll preserves twelve consecutive steps from ' + side, async t => {
    const page = await comparison(t, 'normal', { viewport: shortViewport });
    const pane = page.locator('#' + side + 'Div');
    await checkScroll(page, 0);
    await pane.evaluate(async p => {
      for (let i = 0; i < 12; i++) {
        p.scrollTop += 100;
        await new Promise(requestAnimationFrame);
      }
    });
    await checkScroll(page, 1200);
  });

  test('MARC scroll preserves rapid wheel movement and reversal from ' + side, async t => {
    const page = await comparison(t, 'normal', { viewport: shortViewport });
    const pane = page.locator('#' + side + 'Div');
    assert.ok(await pane.evaluate(p => p.scrollHeight - p.clientHeight > 2000));
    await pane.hover();
    for (let i = 0; i < 20; i++) await page.mouse.wheel(0, 100);
    await checkScroll(page, 2000);
    for (let i = 0; i < 19; i++) await page.mouse.wheel(0, -100);
    await checkScroll(page, 100);
    await page.mouse.wheel(0, -100);
    await checkScroll(page, 0);
  });

  test('MARC keyboard scrolling keeps both cued rows visible from ' + side, async t => {
    const page = await comparison(t, 'normal', { viewport: shortViewport });
    const pane = page.locator('#' + side + 'Div');
    const stops = pane.locator('tr[tabindex], a[href]');
    const verify = async index => {
      await settledScroll(page);
      await checkGeometry(page);
      const result = await stops.nth(index).evaluate(stop => {
        const index = stop.closest('tr').rowIndex;
        const rows = [leftDiv, rightDiv].map(p => {
          const row = p.querySelector('table').rows[index];
          const box = row.getBoundingClientRect();
          const top = p.getBoundingClientRect().top + p.clientTop;
          const visible = Math.min(box.bottom, top + p.clientHeight) - Math.max(box.top, top);
          return { cued: row.matches('.marc-cued'), visible, height: box.height };
        });
        return { focused: document.activeElement === stop, index, rows };
      });
      assert.ok(result.focused && result.rows.every(r => r.cued && r.visible >= Math.min(10, r.height)),
        JSON.stringify(result));
    };
    await stops.first().focus();
    await pane.hover();
    await page.mouse.wheel(0, 100);
    await checkScroll(page, 100);
    await page.mouse.move(0, 0);
    // Cross the nested 001 link, wrapped ORDER and 244 unpaired fields to the first 856.
    for (let i = 0; i < 8; i++) await page.keyboard.press('Tab');
    await verify(8);
    await page.keyboard.press('Tab');
    await verify(9);
    for (let i = 0; i < 8; i++) await page.keyboard.press('Shift+Tab');
    await verify(1);

    const other = side === 'left' ? 'right' : 'left';
    await page.locator('button[data-tab=' + other + '-items]').click();
    await page.setViewportSize({ width: 390, height: 350 });
    await page.locator('button[data-tab=' + other + '-marc]').click();
    await stops.nth(6).focus();
    await page.keyboard.press('Tab');
    await verify(7);
    // Force the next native focus scroll while the first one's echo can still be pending.
    await page.setViewportSize(shortViewport);
    await stops.first().focus();
    await settledScroll(page);
    await pane.evaluate(async p => {
      const stops = p.querySelectorAll('tr[tabindex], a[href]');
      stops[7].focus();
      await new Promise(requestAnimationFrame);
      stops[8].focus();
    });
    await verify(8);
    await page.keyboard.press('Shift+Tab');
    await verify(7);

    // Both panes can have a pending native scroll when focus switches sides.
    const switchFocus = () => page.evaluate(side => {
      const other = side === 'left' ? rightDiv : leftDiv;
      const pane = side === 'left' ? leftDiv : rightDiv;
      other.querySelector('tr:last-child a').focus();
      pane.querySelector('tr[tabindex]').focus();
    }, side);
    await switchFocus();
    await verify(0);
    // Repeat with the leader already visible, so it needs no native scroll event.
    await switchFocus();
    await verify(0);
  });
}

test('MARC scroll alternates panes across resize, Items restoration and content bounds', async t => {
  const page = await comparison(t, 'normal', { viewport: { width: 1600, height: 650 } });
  await page.setViewportSize({ width: 989, height: 460 });
  await checkScroll(page, 0);
  const alternate = () => page.evaluate(async () => {
    for (const pane of [leftDiv, rightDiv, leftDiv, rightDiv]) {
      pane.scrollTop += 100;
      await new Promise(requestAnimationFrame);
    }
  });
  await alternate();
  await checkScroll(page, 400);
  await page.locator('button[data-tab=left-items]').click();
  await page.setViewportSize(shortViewport);
  await page.locator('#rightDiv').evaluate(p => { p.scrollTop = 900; });
  await page.locator('button[data-tab=left-marc]').click();
  await checkScroll(page, 900);
  await alternate();
  await checkScroll(page, 1300);
  // Recalculate twice before either scroll event runs, then move the restored pane.
  await page.evaluate(() => {
    for (const y of [1400, 1500]) {
      leftDiv.scrollTop = y;
      window.dispatchEvent(new Event('resize'));
    }
    rightDiv.scrollTop += 100;
  });
  await checkScroll(page, 1600);
  await page.evaluate(() => {
    rightDiv.scrollTop += 100;
    window.dispatchEvent(new Event('resize'));
  });
  await checkScroll(page, 1700);
  const end = await page.evaluate(() => {
    leftDiv.scrollTop = leftDiv.scrollHeight;
    return leftDiv.scrollTop;
  });
  assert.ok(end > 2000);
  await checkScroll(page, end);
  await page.locator('#rightDiv').hover();
  await page.mouse.wheel(0, -100);
  await checkScroll(page, end - 100);
});

test('MARC scroll preserves both axes when the other pane clamps a fractional request', async t => {
  const page = await comparison(t, 'normal', { viewport: shortViewport });
  // Give the normally wrapping tables different horizontal scroll ranges.
  await page.addStyleTag({ content: '#leftDiv::after, #rightDiv::after { content: ""; display: block; width: 800px }' +
    '#rightDiv::after { width: 350px }' });
  const limit = await page.evaluate(() => {
    rightDiv.scrollLeft = rightDiv.scrollWidth;
    const max = rightDiv.scrollLeft;
    rightDiv.scrollLeft = 0;
    return max;
  });
  await settledScroll(page);
  const [x, y] = await page.evaluate(() => {
    leftDiv.scrollTo(250.5, 410.75);
    return [leftDiv.scrollLeft, leftDiv.scrollTop];
  });
  assert.ok(x > limit && limit > 0);
  assert.deepEqual(await settledScroll(page), [[x, y], [limit, y]]);
  await page.evaluate(() => { rightDiv.scrollTop = 600; });
  assert.deepEqual(await settledScroll(page), [[x, 600], [limit, 600]]);
  await page.evaluate(() => { rightDiv.scrollTo(20, 250); });
  assert.deepEqual(await settledScroll(page), [[20, 250], [20, 250]]);

  // Reverse the ranges. Resizing must not treat a clamped left pane as the source.
  await page.addStyleTag({ content: '#leftDiv::after { width: 350px } #rightDiv::after { width: 800px }' });
  await page.evaluate(() => { rightDiv.scrollLeft = 250; });
  assert.deepEqual(await settledScroll(page), [[limit, 250], [250, 250]]);
  await page.setViewportSize({ width: 599, height: 306 });
  assert.equal((await settledScroll(page))[1][0], 250);
  await page.evaluate(() => {
    leftDiv.scrollTop = 1000;
    rightDiv.scrollLeft = 30;
    window.dispatchEvent(new Event('resize'));
  });
  assert.deepEqual(await settledScroll(page), [[30, 1000], [30, 1000]]);
});

test('MARC comparison stays aligned when synchronizing heights introduces a scrollbar', async t => {
  // Let the natural tables fit, but make the 254 synchronized rows overflow.
  // Headless Chromium otherwise hides the scrollbar that changes the wrapping width.
  const visible = await engine.launch({ ignoreDefaultArgs: ['--hide-scrollbars'] });
  t.after(() => visible.close());
  const page = await open(t, '/review/1/2', {
    extraHTTPHeaders: { 'X-Test-Comparison': 'normal' },
    viewport: { width: 1000, height: 8000 }
  }, visible);
  await checkGeometry(page);
});

test('MARC comparison cues both rows from either pane and keeps focus independent of hover', async t => {
  const page = await comparison(t);
  const active = page.locator('.marc-cued');
  const expectCue = async value => {
    assert.deepEqual(await active.evaluateAll(rows => rows.map(r => r.querySelector('.val').textContent)), [value, value]);
  };
  await page.locator('button[data-tab=left-items]').focus();
  await field(page, 'right', 'SHARED').hover();
  await expectCue('SHARED');
  await page.keyboard.press('Enter');
  await page.keyboard.press('Shift+Tab');
  await page.keyboard.press('Enter');
  await expectCue('SHARED');
  for (const side of ['left', 'right']) {
    const shared = field(page, side, 'SHARED');
    await shared.locator('.t').hover();
    await expectCue('SHARED');
    await shared.locator('.sf').first().hover();
    await expectCue('SHARED');
    await field(page, 'left', 'EXTRA').hover();
    assert.equal(await active.count(), 0);
    await shared.focus();
    await page.keyboard.press('Tab');
    const near = field(page, side, 'ORDER');
    assert.ok(await near.evaluate(r => r === document.activeElement && r.matches(':focus-visible')));
    await expectCue('ORDER');
    await near.locator('.sf').last().hover();
    await page.mouse.move(0, 0);
    await expectCue('ORDER');
    await shared.hover();
    assert.equal(await active.count(), 4);
    await page.keyboard.press('Shift+Tab');
    await expectCue('SHARED');
    await page.mouse.move(0, 0);
    await page.keyboard.press('Shift+Tab');
    await expectCue('0316154075');
    await page.locator('button[data-tab=' + side + '-items]').click();
    assert.equal(await active.count(), 0);
    await page.locator('button[data-tab=' + side + '-marc]').click();
    const links = page.locator('#' + side + 'Div .val a');
    for (const link of [links.first(), links.last()]) {
      await link.focus();
      assert.equal(await active.count(), 2);
      await link.hover();
      assert.equal(await active.count(), 2);
      await page.mouse.move(0, 0);
      assert.equal(await active.count(), 2);
      await page.locator('button[data-tab=' + side + '-marc]').focus();
      assert.equal(await active.count(), 0);
    }
  }
});

for (const colorScheme of ['light', 'dark', 'forced']) {
  test('MARC comparison differences remain visible while cued in ' + colorScheme, async t => {
    const page = await comparison(t, 'normal', colorScheme === 'forced' ? { forcedColors: 'active' } : { colorScheme });
    const near = field(page, 'right', 'ORDER');
    const before = await near.boundingBox();
    await near.locator('.sf').last().hover();
    assert.deepEqual(await near.boundingBox(), before);
    const changed = near.locator('.marc-difference');
    assert.equal(await changed.count(), 1);
    assert.ok(await changed.evaluate(el => el.getClientRects().length > 1 &&
      getComputedStyle(el).outlineStyle !== 'none' && getComputedStyle(el.closest('tr')).outlineStyle !== 'none'));
    await checkGeometry(page);
  });
}

test('MARC comparison preserves nested anchors, selection and focus in a changed value', async t => {
  const page = await open(t);
  await page.setExtraHTTPHeaders({ 'X-Test-Comparison': 'normal' });
  // Only 856 and 001 currently render links. Exercise a linked note before comparison starts.
  await page.route('**/review/1/2', async route => {
    const response = await route.fetch();
    const html = (await response.text()).replace('>Description A</span>',
      '><a href="/resource/42" target="_blank" rel="noopener noreferrer">Description A</a></span>');
    await route.fulfill({ response, body: html });
  });
  await page.goto('/review/1/2');
  const link = page.locator('#leftDiv .marc-difference a');
  await field(page, 'left', 'SHARED').focus();
  await page.keyboard.press('Tab');
  assert.ok(await link.evaluate(a => a === document.activeElement &&
    getComputedStyle(a).textDecorationLine.includes('underline') && getComputedStyle(a).outlineStyle !== 'none'));
  await link.evaluate(a => getSelection().selectAllChildren(a));
  await page.setViewportSize({ width: 989, height: 700 });
  await checkGeometry(page);
  assert.equal(await page.evaluate(() => getSelection().toString()), 'Description A');
  assert.equal(await page.locator('.marc-cued').count(), 2);
  await checkNavigation(page, link, origin + '/resource/42', true);
  const [popup] = await Promise.all([page.context().waitForEvent('page'), link.click({ modifiers: ['Control'] })]);
  await popup.waitForURL('**/resource/42');
  await popup.close();
});

function flagHeaders(left, right) {
  return {
    'X-Test-Comparison': 'normal', 'X-Test-Reviewer': crypto.randomUUID() + '@example.test',
    'X-Test-Holdings-1': left, 'X-Test-Holdings-2': right
  };
}

const flagButton = (page, id) => page.getByRole('button', { name: 'Flag for deletion review for Bib ' + id });
const flagStatus = (page, id) => page.locator('.frame').nth(id - 1).getByText('Flagged for deletion review', { exact: true });

async function checkFlagLayout(page) {
  for (const width of [1440, 1024, 989, 768, 390, 320]) {
    await page.setViewportSize({ width, height: width === 320 ? 230 : 650 });
    await checkGeometry(page);
    await checkTabLabels(page);
    const heights = await page.locator('.record-tabs').evaluateAll(tabs => tabs.map(t => t.getBoundingClientRect().height));
    assert.equal(heights[0], heights[1]);
    assert.ok(await page.locator('.tab-buttons').evaluateAll(bars =>
      bars.every(b => b.scrollWidth <= b.clientWidth && b.scrollHeight <= b.clientHeight)));
  }
}

for (const [left, right] of [['empty', 'items'], ['failed', 'empty'], ['empty', 'empty'], ['items', 'failed']]) {
  test('deletion review headers and MARC alignment: ' + left + '/' + right, async t => {
    const page = await open(t, '/review/1/2', {
      extraHTTPHeaders: flagHeaders(left, right), colorScheme: right === 'empty' ? 'dark' : 'light'
    });
    for (const [id, outcome] of [[1, left], [2, right]]) {
      assert.equal(await flagButton(page, id).count(), Number(outcome === 'empty'));
    }
    await checkFlagLayout(page);
    for (const id of [1, 2]) {
      if ([left, right][id - 1] !== 'empty') continue;
      await page.setViewportSize({ width: 989, height: 550 });
      await page.locator('#leftDiv').evaluate(p => { p.scrollTop = 243; });
      await page.waitForFunction(() => rightDiv.scrollTop === 243);
      const button = flagButton(page, id);
      await page.locator('button[data-tab$="-items"]').nth(id - 1).focus();
      await page.keyboard.press('Tab');
      assert.ok(await button.evaluate(b => document.activeElement === b && getComputedStyle(b).outlineStyle !== 'none'));
      await page.keyboard.press('Enter');
      await flagStatus(page, id).waitFor();
      assert.ok(await flagStatus(page, id).evaluate(s => s === document.activeElement));
      assert.deepEqual(await checkGeometry(page), [243, 243]);
      assert.equal(new URL(page.url()).pathname, '/review/1/2');
      if (id === 1 && right === 'empty') assert.equal(await flagButton(page, 2).count(), 1);
      await checkFlagLayout(page);
      await page.reload();
      await flagStatus(page, id).waitFor();
    }
  });
}

test('deletion review stays independent through re-review, removal and submission', async t => {
  const path = '/library/review/1/2';
  const headers = { ...flagHeaders('empty', 'empty'), 'X-Test-Leap': 'bib/{0}' };
  const page = await open(t, path, { extraHTTPHeaders: headers });
  await page.locator('[data-tab="right-items"].tab-button').click();
  let requests = 0;
  page.on('request', r => { if (r.url().endsWith('/review/flag')) requests++; });
  await flagButton(page, 1).evaluate(b => { b.click(); b.click(); });
  await flagStatus(page, 1).waitFor();
  assert.equal(requests, 1);
  assert.ok(await page.locator('#rightItems').isVisible());
  await page.locator('[data-tab="right-marc"].tab-button').click();
  await checkGeometry(page);
  await page.goto('/library/Decisions');
  const section = page.locator('#deletion-review-flags');
  assert.ok(await page.locator('#submit-decisions').isDisabled());
  assert.equal(await section.locator('li').count(), 1);
  await checkNavigation(page, section.getByRole('link', { name: '1', exact: true }), origin + '/library/bib/1');
  await page.goto(path);
  await Promise.all([page.waitForURL(url => url.pathname !== path),
    page.locator('.controls button[data-action="NotDuplicate"]').click()]);
  await page.goto(path);
  await flagStatus(page, 1).waitFor();
  assert.equal(await page.locator('.page').getAttribute('data-re-review'), 'true');
  await page.setExtraHTTPHeaders({ ...headers, 'X-Test-No-Title': '1' });
  await flagButton(page, 2).click();
  await flagStatus(page, 2).waitFor();
  await page.goto('/library/Decisions');
  assert.equal(await section.locator('li').count(), 2);
  assert.equal(await page.locator('.menu .badge').textContent(), '1');
  await section.getByRole('button', { name: /Remove .*Bib 1$/ }).click();
  await page.getByText('Removed the deletion-review flag for Bib 1.').waitFor();
  assert.equal(await page.locator('#decision-table tbody tr').count(), 1);
  await page.goto(path);
  await flagButton(page, 1).waitFor();
  await flagStatus(page, 2).waitFor();
  await page.goto('/library/Decisions');
  await page.locator('#submit-decisions').click();
  assert.equal(await page.locator('#modal-total').textContent(), '1');
  await Promise.all([page.waitForEvent('load'), page.locator('#confirm-submit').click()]);
  assert.equal(await page.locator('#decision-table').count(), 0);
  assert.ok(await page.locator('#submit-decisions').isDisabled());
  await page.setExtraHTTPHeaders({ ...headers, 'X-Test-No-Leap': '1', 'X-Test-Holdings-2': 'failed' });
  await page.reload();
  assert.equal(await section.locator('a').count(), 0);
  assert.match(await section.innerText(), /Bib 2/);
  assert.doesNotMatch(await section.innerText(), /Right Title/);
  await section.getByRole('button', { name: /Remove .*Bib 2$/ }).click();
  await page.getByText('Removed the deletion-review flag for Bib 2.').waitFor();
  assert.equal(await section.count(), 0);
  await page.goto(path);
  assert.equal(await flagButton(page, 2).count(), 0);
});

test('deletion review POST requires authorization, antiforgery and the rendered target', async t => {
  const headers = flagHeaders('empty', 'empty');
  const page = await open(t, '/review/1/2', { extraHTTPHeaders: headers });
  const token = await flagButton(page, 1).getAttribute('data-flag-token');
  const csrf = await page.locator('#token-form input').inputValue();
  const form = { leftBibId: 1, rightBibId: 2, bibId: 1, token };
  const post = async (fields, extra = {}) => (await page.request.post('/review/flag', {
    headers: { RequestVerificationToken: csrf, ...extra }, form: { ...form, ...fields }
  })).status();
  assert.equal(await post({}, { 'X-Test-Reviewer': 'anonymous' }), 401);
  assert.equal(await post({}, { 'X-Test-Reviewer': 'denied' }), 403);
  assert.equal(await post({}, { RequestVerificationToken: 'bad' }), 400);
  assert.equal((await page.request.post('/review/flag', { form })).status(), 400);
  assert.equal(await post({ bibId: 2 }), 400);
  assert.equal(await post({ bibId: 999 }), 400);
  assert.equal(await post({ rightBibId: 4 }), 400);
  assert.equal(await post({ itemCount: 0 }, { 'X-Test-Holdings-1': 'items' }), 409);
  assert.equal(await post({}, { 'X-Test-Holdings-1': 'failed' }), 503);
  await page.goto('/Decisions');
  assert.equal(await page.locator('#deletion-review-flags').count(), 0);
  assert.deepEqual(await Promise.all([post({}), post({})]), [200, 200]);
  await page.reload();
  assert.equal(await page.locator('#deletion-review-flags li').count(), 1);
  await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Reviewer': 'different@example.test' });
  await page.reload();
  assert.equal(await page.locator('#deletion-review-flags').count(), 0);
});

test('deletion review reports changed holdings in one pane and preserves geometry', async t => {
  const headers = flagHeaders('empty', 'empty');
  const instance = await engine.launch(engine === chromium ? { ignoreDefaultArgs: ['--hide-scrollbars'] } : {});
  t.after(() => instance.close());
  const page = await instance.newPage({ baseURL: origin, extraHTTPHeaders: headers, viewport: { width: 390, height: 200 } });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.on('console', m => {
    if (m.type() === 'error' && !(m.location().url.endsWith('/review/flag') && /409|503/.test(m.text())))
      errors.push(m.text());
  });
  await page.goto('/review/1/2');
  // Leave just enough room for the headers. An error can introduce a page scrollbar
  // without a window resize, changing the wrapping width of both MARC tables.
  const minimum = await page.locator('.page').evaluate(p => p.scrollHeight);
  await page.setViewportSize({ width: 390, height: minimum + 1 });
  await checkGeometry(page);
  for (const [value, text] of [['items', 'now has items'], ['failed', 'could not be verified']]) {
    await page.setExtraHTTPHeaders({ ...headers, 'X-Test-Holdings-1': value });
    await flagButton(page, 1).press('Enter', { timeout: 5000 });
    await page.getByText(text).waitFor({ timeout: 5000 });
    assert.ok(await flagButton(page, 1).evaluate(b => b === document.activeElement));
    assert.equal(await flagStatus(page, 1).count(), 0);
    await checkGeometry(page);
    await checkFlagLayout(page);
  }
  await flagButton(page, 2).click();
  await flagStatus(page, 2).waitFor({ timeout: 5000 });
  await checkGeometry(page);
  assert.deepEqual(errors, []);
});
