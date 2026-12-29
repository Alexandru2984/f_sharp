// The interface is written in English; other languages are looked up by the English text.

export const language = document.documentElement.lang;
export const locale = language === 'ro' ? 'ro-RO' : 'en-GB';
const catalog = language === 'ro' ? await import('./ro.js') : null;

const entities = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
export const escapeText = text => text.replace(/[&<>"']/g, c => entities[c]);

const put = (text, values) => text.replace(/\{(\d)\}/g, (_, i) => values[i]);

/** Text outside of markup: t`Added ${amount} at ${merchant}.` */
export function t(parts, ...values) {
    const text = parts.reduce((whole, part, i) => `${whole}{${i - 1}}${part}`);
    return put(catalog?.texts[text] ?? text, values);
}

/** "1 charge", "5 charges"; Romanian also needs "20 de cheltuieli". */
const rules = new Intl.PluralRules(locale);
const counted = new Intl.NumberFormat(locale, { maximumFractionDigits: 0 });
export function plural(count, one, many = one + 's') {
    const form = rules.select(count);
    const [single, several] = catalog?.nouns[one] ?? [one, many];
    return `${counted.format(count)}${catalog && form === 'other' ? ' de' : ''} ${form === 'one' ? single : several}`;
}

/** Headings begin with a month or a day, which Romanian writes in lower case. */
export const capital = text => text.charAt(0).toLocaleUpperCase(locale) + text.slice(1);

// ---- markup ----

const attributes = /\s(aria-label|placeholder|title|alt|href)="([^"]*)"/g;

/** Calls `change(text, isLink)` for each run of text and each readable attribute of some markup. */
export function eachText(markup, change) {
    return markup.replace(/<[^>]*>|[^<]+/g, piece => piece.startsWith('<')
        ? piece.replace(attributes, (all, name, text) => ` ${name}="${change(text, name === 'href')}"`)
        : piece.replace(/^(\s*)([\s\S]*?)(\s*)$/, (all, before, text, after) => before + (text && change(text, false)) + after));
}

// A value stands in the joined template as one private character.
const FIRST = 0xE000;
const held = /[\uE000-\uF8FF]/g;

/** The English key of a text, with its values as {0}, {1}. */
export const keyOf = text => {
    let next = 0;
    return text.replace(/\s+/g, ' ').replace(held, () => `{${next++}}`);
};

const compiled = new WeakMap();
/** The fixed text of a template in the chosen language: strings, and the numbers of the values between them. */
export function translated(parts) {
    let pieces = compiled.get(parts);
    if (pieces) return pieces;
    let markup = parts.reduce((whole, part, i) => whole + String.fromCharCode(FIRST + i - 1) + part);
    if (catalog) {
        markup = eachText(markup, text => {
            const found = catalog.texts[keyOf(text)];
            return found === undefined ? text : put(escapeText(found), text.match(held) ?? []);
        });
    }
    pieces = markup.split(/([\uE000-\uF8FF])/).map((piece, i) => i % 2 ? piece.charCodeAt(0) - FIRST : piece);
    compiled.set(parts, pieces);
    return pieces;
}

/** The fixed markup of a page, once at the start. */
export function translatePage(root) {
    if (!catalog) return;
    const lookUp = text => catalog.texts[keyOf(text)] ?? text;
    for (const element of root.querySelectorAll('[aria-label], [href^="/"]')) {
        for (const name of ['aria-label', 'href']) if (element.hasAttribute(name)) element.setAttribute(name, lookUp(element.getAttribute(name)));
    }
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) if (walker.currentNode.data.trim()) walker.currentNode.data = lookUp(walker.currentNode.data.trim());
}

// ---- texts of the server ----

// The API answers in English. "First charge at %s" is kept as 'First charge at {0}'.
const answers = catalog && Object.entries(catalog.server).filter(([text]) => text.includes('{0}')).map(([text, own]) =>
    [new RegExp('^' + text.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{\d\}/g, '(.+?)') + '$', 's'), own]);
const localNumber = value => new Intl.NumberFormat(locale, { minimumFractionDigits: value.split('.')[1].length }).format(value);

export function fromServer(text) {
    if (!catalog || !text) return text;
    if (Object.hasOwn(catalog.server, text)) return catalog.server[text];
    for (const [pattern, own] of answers) {
        const match = pattern.exec(text);
        if (match) return put(own, match.slice(1).map(value => /^\d+\.\d\d?$/.test(value) ? localNumber(value) : value));
    }
    return text;
}

// ---- choosing ----

export function chooseLanguage(code) {
    try { localStorage.setItem('language', code); } catch { /* the browser's language applies */ }
    location.reload();
}
