const MarcComparison = (() => {
    // Only compare differing singletons by tag when the tag itself defines one slot.
    const singletonTags = new Set([
        'LDR', '001', '003', '005', '008', '010', '040', '043',
        '100', '110', '111', '130', '240', '245', '263'
    ]);

    function group(items, keyOf) {
        const groups = new Map();
        items.forEach((item, index) => {
            const key = keyOf(item);
            if (key == null) return;
            if (!groups.has(key)) groups.set(key, []);
            groups.get(key).push(index);
        });
        return groups;
    }

    function exactKey(field) {
        return JSON.stringify([field.indicators, field.subfields, field.value]);
    }

    function identity({ tag, indicators, subfields }) {
        if (!subfields || (tag !== '020' && tag !== '037')) return null;
        const values = [];
        for (const code of tag === '037' ? ['a', 'b'] : ['a']) {
            const parts = subfields.filter(([c]) => c === code);
            if (parts.length !== 1 || !parts[0][1].trim()) return null;
            values.push(parts[0][1]);
        }
        return JSON.stringify([indicators, ...values]);
    }

    // Pair equal occurrences in input order. A near key must be unique on BOTH
    // sides among the remaining fields, even if several candidates look alike.
    function match(left, right, keyOf, unique = false) {
        const pairs = new Map();
        const candidates = group(right, keyOf);
        for (const [key, a] of group(left, keyOf)) {
            const b = candidates.get(key);
            if (!b || (unique && (a.length !== 1 || b.length !== 1))) continue;
            for (let i = 0; i < Math.min(a.length, b.length); i++) pairs.set(a[i], b[i]);
        }
        return pairs;
    }

    function remaining(items, used) {
        return items.map((_, i) => i).filter(i => !used.has(i));
    }

    function differences(left, right) {
        const same = match(left, right, part => JSON.stringify(part));
        return [remaining(left, same), remaining(right, new Set(same.values()))];
    }

    function alignTag(tag, left, right) {
        if (singletonTags.has(tag) && left.length === 1 && right.length === 1) {
            return [[left[0], right[0]]];
        }

        const pairs = match(left, right, exactKey);
        const used = new Set(pairs.values());
        const a = remaining(left, pairs);
        const b = remaining(right, used);
        const near = match(a.map(i => left[i]), b.map(i => right[i]), identity, true);
        for (const [i, j] of near) {
            pairs.set(a[i], b[j]);
            used.add(b[j]);
        }

        // Keep left order. Emit right-only fields as we pass their original
        // position on the way to each paired right field, then drain the tail.
        const rows = [];
        let cursor = 0;
        function appendUntil(end) {
            while (cursor < end) {
                if (!used.has(cursor)) rows.push([null, right[cursor]]);
                cursor++;
            }
        }
        left.forEach((field, i) => {
            const j = pairs.get(i);
            if (j !== undefined) appendUntil(j);
            rows.push([field, j === undefined ? null : right[j]]);
        });
        appendUntil(right.length);
        return rows;
    }

    function align(left, right) {
        const a = group(left, field => field.tag);
        const b = group(right, field => field.tag);
        const tags = [...new Set([...a.keys(), ...b.keys()])];
        tags.sort((x, y) => x === 'LDR' ? -1 : y === 'LDR' ? 1 : x.localeCompare(y));
        return tags.flatMap(tag => alignTag(tag,
            (a.get(tag) || []).map(i => left[i]), (b.get(tag) || []).map(i => right[i])));
    }

    return { align, differences };
})();

if (typeof module !== 'undefined') module.exports = MarcComparison;
