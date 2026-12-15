const { before, after, test } = require('node:test');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

let browser;
before(async () => { browser = await chromium.launch(); });
after(async () => { await browser.close(); });

async function open(t, path = '/Pairs', options = {}) {
  const page = await browser.newPage({ baseURL: 'http://127.0.0.1:5180', ...options });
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

test('touch scrolling cancels row activation and the next tap opens Review', async t => {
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
