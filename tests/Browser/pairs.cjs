const { before, after, test } = require('node:test');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

let browser;
before(async () => { browser = await chromium.launch(); });
after(async () => { await browser.close(); });

async function open(t, path = '/Pairs') {
  const page = await browser.newPage({ baseURL: 'http://127.0.0.1:5180' });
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
    for (const activate of [() => page.keyboard.press('Enter'), () => link.locator('span').click()]) {
      const [popup] = await Promise.all([page.waitForEvent('popup'), activate()]);
      await popup.waitForURL('**/bib/' + id);
      await popup.close();
      assert.equal(new URL(page.url()).pathname, '/Pairs');
    }
  }
  await page.keyboard.press('Tab');
  assert.ok(await row.getByRole('link', { name: 'Review' }).evaluate(el => el === document.activeElement));
  await page.keyboard.press('Enter');
  await page.waitForURL('**/review/1/2');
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

test('dragging across blank space does not activate Review', async t => {
  const page = await open(t);
  const title = page.locator('.work-title').first();
  await page.locator('.review-btn').first().evaluate(link => {
    link.addEventListener('click', event => {
      event.preventDefault();
      link.dataset.activated = 'true';
    });
  });
  const { x, y, width } = await title.boundingBox();
  await page.mouse.move(x + width - 35, y + 12);
  await page.mouse.down();
  await page.mouse.move(x + width - 3, y + 12, { steps: 8 });
  await page.mouse.up();
  assert.equal(new URL(page.url()).pathname, '/Pairs');
  assert.equal(await page.locator('.review-btn').first().getAttribute('data-activated'), null);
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
