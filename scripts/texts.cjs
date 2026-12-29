'use strict';
// Finds the English texts of the interface, so that check_public.cjs can compare them with a translation.

/** Strings and template literals of a script, with the tag in front of a template. */
function literals(source) {
    const found = [];
    // Reads code from `at` up to the brace that closes a template value, or to the end.
    const code = (at, nested) => {
        let depth = 0, before = '';
        while (at < source.length) {
            const c = source[at];
            if (source.startsWith('//', at)) { at = source.indexOf('\n', at); if (at < 0) return source.length; continue; }
            if (source.startsWith('/*', at)) { at = source.indexOf('*/', at) + 2; continue; }
            if (c === '\'' || c === '"') {
                const start = at++;
                while (source[at] !== c) at += source[at] === '\\' ? 2 : 1;
                found.push({ kind: 'string', text: source.slice(start + 1, at), start, end: ++at });
            } else if (c === '`') at = template(at, /([\w$]*)$/.exec(source.slice(0, at))[1]);
            // A slash begins an expression only where a value is expected.
            else if (c === '/' && (before === '' || '(,=:[!&|?{};>'.includes(before))) {
                let set = false;
                for (at++; source[at] !== '/' || set; at++) { if (source[at] === '\\') at++; else if (source[at] === '[') set = true; else if (source[at] === ']') set = false; }
                at++;
            } else {
                if (c === '{') depth++;
                if (c === '}' && depth-- === 0 && nested) return at;
                at++;
            }
            if (!/\s/.test(c)) before = c;
        }
        return at;
    };
    const template = (start, tag) => {
        const item = { kind: 'template', tag, parts: [''], start };
        found.push(item);
        let at = start + 1;
        while (source[at] !== '`') {
            if (source.startsWith('${', at)) { at = code(at + 2, true) + 1; item.parts.push(''); continue; }
            const length = source[at] === '\\' ? 2 : 1;
            item.parts[item.parts.length - 1] += source.slice(at, at + length);
            at += length;
        }
        item.end = at + 1;
        return item.end;
    };
    code(0, false);
    return found;
}

// Attributes that a template adds as a whole, such as html`checked`, are not texts.
const attribute = /^(selected|checked|open|disabled|required|[a-z-]+="[^"]*")$/;

/** Keys of the interface: t`...`, the fixed text of html`...` and the page itself. */
function interfaceTexts(scripts, page, eachText, keyOf) {
    const texts = new Set(), nouns = new Set();
    const add = text => { if (/[a-z]/i.test(text.replace(/\{\d\}/g, '')) && !attribute.test(text)) texts.add(text); };
    const addMarkup = markup => eachText(markup, (text, isLink) => { if (!isLink) add(keyOf(text)); return text; });
    for (const source of scripts) {
        for (const { tag, parts } of literals(source)) {
            if (tag === 't') add(parts.reduce((whole, part, i) => `${whole}{${i - 1}}${part}`));
            if (tag === 'html') addMarkup(parts.reduce((whole, part, i) => whole + String.fromCharCode(0xE000 + i - 1) + part));
        }
        for (const [, noun] of source.matchAll(/plural\((?:[^()]|\([^()]*\))*?, '([a-z ]+)'/g)) nouns.add(noun);
    }
    addMarkup(page.replace(/[\s\S]*<body[^>]*>/, '').replace(/<noscript>[\s\S]*?<\/noscript>/, ''));
    return { texts, nouns };
}

// Log lines, startup errors, calendar files and invented names, none of which the interface shows.
const internal = [/^(SELECT|INSERT|UPDATE|DELETE|CREATE|ALTER|DROP|PRAGMA|INTEGER|WHERE|CAST|Date (?:ASC|DESC)|Data Source)\b/, /^(DESCRIPTION|PRODID):/, /^Anomaly detection completed/, /^An unhandled exception/, /^Background anomaly/, /^Expected (a number|a positive|comma)/,
    /^Connector destination/, /^Detection waited/, /^Expired import cleanup/, /^Snapshot /, /^Unsupported or missing subscription/, /^Finance \($/, /^Mac OS X$/, /^Samsung Internet$/, /^\{0\}, about \{1\} \{2\}$/, /^Muted rule$/,
    /^(Alert|Anomaly|Budget|Expense|Goal) not found$/, /^(Corner Market|City Transit|Luna Bistro|Nordlicht Audio|Eating out)$/, /^Row \{0\}: \{1\}$/];

/** Texts of the server with their values as {0}, {1}. */
function serverTexts(sources) {
    const found = new Set(['{0} not found', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday']);
    for (const source of sources) {
        if (source.includes('module DemoData')) continue;
        // The middleware writes its JSON by hand.
        for (const [, text] of source.matchAll(/\\"error\\":\\"([^"\\]+)/g)) found.add(text);
        for (const [, literal] of source.matchAll(/"((?:[^"\\\n]|\\.)*)"/g)) {
            let next = 0;
            const text = literal.replace(/%%|%(?:\.\d+)?[a-zA-Z]/g, code => code === '%%' ? '%' : `{${next++}}`);
            if (/^[A-Z{].* /.test(text) && !text.includes('\\') && !internal.some(pattern => pattern.test(text))) found.add(text);
        }
    }
    return found;
}

module.exports = { interfaceTexts, serverTexts };
