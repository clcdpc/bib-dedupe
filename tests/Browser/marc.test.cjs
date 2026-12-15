const { test } = require('node:test');
const assert = require('node:assert/strict');
const { align, differences } = require('../../src/Clc.BibDedupe.Web/wwwroot/js/marc-comparison.js');

const data = (tag, ...subfields) => ({ tag, indicators: [' ', ' '], subfields });
const source = (id, note = 'A', supplier = 'Library') =>
  data('037', ['a', id], ['b', supplier], ['n', note]);
const isbn = (id, qualifier = 'cloth') => data('020', ['a', id], ['q', qualifier]);

// Identify occurrences by input position, even when their content is identical.
function check(left, right, expected) {
  const pairs = (a, b) => align(a, b).map(([l, r]) => [l ? a.indexOf(l) : null, r ? b.indexOf(r) : null]);
  const matches = rows => rows.filter(([l, r]) => l !== null && r !== null).sort();
  const actual = pairs(left, right);
  assert.deepEqual(actual, expected);
  assert.deepEqual(pairs(left, right), actual);
  const reversed = pairs(right, left).map(([r, l]) => [l, r]);
  assert.deepEqual(matches(reversed), matches(actual));
  for (const rows of [actual, reversed]) {
    for (const [side, input] of [left, right].entries()) {
      assert.deepEqual(rows.map(row => row[side]).filter(i => i !== null).sort(), [...input.keys()].sort());
    }
  }
}

const separate = [[0, null], [null, 0]];
const paired = [[0, 0]];
const two = [[0, 0], [1, 1]];
const swapped = [[0, 1], [1, 0]];

test('037 exact matches survive reordered fields and extra occurrences on either side', () => {
  const a = source('A'), b = source('B');
  check([a, b], [a, b], two);
  check([a, b], [b, a], swapped);
  check([a, b], [b], [[0, null], [1, 0]]);
  check([a, b], [a], [[0, 0], [1, null]]);
  check([b], [a, b], [[null, 0], [0, 1]]);
  check([a], [a, b], [[0, 0], [null, 1]]);
});

test('020 ISBNs and other repeated tags align across order changes', () => {
  check([isbn('1'), isbn('2')], [isbn('2'), isbn('1')], swapped);
  const note = text => data('500', ['a', text]);
  check([note('a'), note('b')], [note('b'), note('a')], swapped);
  check([note('a'), note('b')], [note('c')], [[0, null], [1, null], [null, 0]]);
});

test('identical duplicates pair first to first and never consume another occurrence twice', () => {
  check([source('1'), source('1')], [source('1'), source('1')], two);
  check([source('1'), source('1')], [source('1')], [[0, 0], [1, null]]);
});

test('exact equality respects both indicators, codes, boundaries, order and multiplicity', () => {
  const field = data('650', ['a', 'a'], ['x', 'bc']);
  for (const other of [
    { ...field, indicators: ['1', ' '] }, { ...field, indicators: [' ', '1'] },
    data('650', ['a', 'a'], ['z', 'bc']), data('650', ['a', 'ab'], ['x', 'c']),
    data('650', ['x', 'bc'], ['a', 'a']), data('650', ['a', 'a'], ['x', 'bc'], ['x', 'bc'])
  ]) check([field], [other], separate);
});

test('only known nonrepeatable singletons correspond without a shared key', () => {
  for (const tag of ['LDR', '001', '003', '005', '008']) {
    check([{ tag, value: '1' }], [{ tag, value: '2' }], paired);
  }
  check([data('245', ['a', 'Title'])], [data('245', ['a', 'Other'])], paired);
  for (const tag of ['006', '007']) check([{ tag, value: '1' }], [{ tag, value: '2' }], separate);
  check([{ tag: '001', value: '1' }, { tag: '001', value: '2' }],
    [{ tag: '001', value: '2' }, { tag: '001', value: '3' }], [[0, null], [1, 0], [null, 1]]);
  check([data('856', ['u', 'one'])], [data('856', ['u', 'two'])], separate);
  check([data('043', ['a', 'n-us---'])], [data('043', ['a', 'e-fr---'])], separate);
});

test('near matches require literal identifiers, source and indicators', () => {
  check([source('A')], [source('A', 'B')], paired);
  check([isbn('123')], [isbn('123', 'pbk')], paired);
  for (const other of [source('a'), source('A.'), source('A', 'B', 'Other'),
    { ...source('A'), indicators: ['2', ' '] }]) check([source('A')], [other], separate);
  check([isbn('12-3')], [isbn('123')], separate);
  check([isbn('12 3')], [isbn('123')], separate);
});

test('missing, whitespace-only or repeated identifying subfields preclude near matches', () => {
  for (const [tag, ...fields] of [
    ['020'], ['020', ['a', ' ']], ['020', ['a', '1'], ['a', '2']],
    ['037', ['a', '1']], ['037', ['b', 'B']], ['037', ['a', ''], ['b', 'B']],
    ['037', ['a', '1'], ['b', ' ']], ['037', ['a', '1'], ['b', 'B'], ['b', 'C']]
  ]) check([data(tag, ...fields, ['n', 'A'])], [data(tag, ...fields, ['n', 'B'])], separate);
  check([isbn('1')], [data('020', ['a', '1'], ['a', '2'])], separate);
});

test('ties on either or both sides remain unpaired', () => {
  const [a, b, c, d] = ['A', 'B', 'C', 'D'].map(n => source('1', n));
  check([a], [b, c], [[0, null], [null, 0], [null, 1]]);
  check([a, b], [c, d], [[0, null], [1, null], [null, 0], [null, 1]]);
});

test('exact matches take priority and can remove a tie before matching independent keys', () => {
  check([source('1', 'A'), source('1', 'B')], [source('1', 'B'), source('1', 'C')], swapped);
  check([source('1'), source('2')], [source('2', 'B'), source('1', 'C')], swapped);
  check([isbn('1', 'pbk'), isbn('1')], [isbn('1')], [[0, null], [1, 0]]);
});

test('differences consume equal repeated subfields first and mark only remaining occurrences', () => {
  const n = value => ['n', value];
  const a = [n('first'), n('same'), n('same'), n('last'), ['c', 'old']];
  const b = [n('same'), n('added'), n('last'), ['c', 'new'], ['f', 'first']];
  assert.deepEqual(differences(a, b), [[0, 2, 4], [1, 3, 4]]);
  assert.deepEqual(differences(b, a), [[1, 3, 4], [0, 2, 4]]);
  assert.deepEqual(differences(a, a), [[], []]);
});
