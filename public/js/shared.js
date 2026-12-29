// What the signed-in pages have in common: the session, the chosen currency and navigation.
import { api, html, money, shortDate } from './core.js';
import { language, t } from './i18n.js';

export const session = { me: null, currency: '', currencies: [], merchants: [], alertCount: 0 };

const router = {};
export const connectRouter = functions => Object.assign(router, functions);
export const go = (page, params) => router.go(page, params);
export const refresh = () => router.refresh();
export const enterApp = target => router.enter(target);
export const leaveApp = target => router.leave(target);
export const showAlertCount = count => router.showAlertCount(count);
/** For changes that alter the lists used by forms and the currency choice. */
export const dataChanged = async () => { await loadLists(); await router.refresh(); };

export function link(page, params = {}) {
    const query = new URLSearchParams(Object.entries(params).filter(([, value]) => value !== '' && value != null)).toString();
    return '#' + page + (query && '?' + query);
}

export const scoped = path => session.currency ? `${path}${path.includes('?') ? '&' : '?'}currency=${session.currency}` : path;

export async function loadLists() {
    const [currencies, merchants] = await Promise.all([api('currencies'), api('merchants')]);
    session.currencies = currencies;
    session.merchants = merchants;
}

export const categories = () => [...new Set(session.merchants.map(m => m.category))].sort((a, b) => a.localeCompare(b));
export const defaultCurrency = () => session.currency || session.me?.currency || session.currencies[0]?.currency || 'EUR';

export function currencyOptions(selected) {
    const codes = [...new Set([...session.currencies.map(c => c.currency), 'EUR', 'RON', 'USD', 'GBP', selected].filter(Boolean))];
    return codes.map(code => html`<option ${code === selected && html`selected`}>${code}</option>`);
}

/** Only worth a control when there is something to choose from. */
export const currencyPicker = current => session.currencies.length < 2 ? html`` : html`<label class="picker">Currency
    <select id="currency-picker">${session.currencies.map(c => html`<option ${c.currency === current && html`selected`}>${c.currency}</option>`)}</select></label>`;

export function pageHead(title, tools) {
    return html`<header class="page-head"><h1 tabindex="-1">${title}</h1><div class="tools">${tools}</div></header>`;
}

export const tabs = (page, current, entries, extra = {}) => html`<nav class="subtabs" aria-label="Sections">
    ${entries.map(([id, label]) => html`<a href="${link(page, { ...extra, tab: id })}" ${id === current && html`aria-current="page"`}>${label}</a>`)}</nav>`;

export const languageSwitch = html`<div class="switch" role="group" aria-label="Language">${[['en', 'English'], ['ro', 'Română']]
    .map(([code, name]) => html`<button type="button" lang="${code}" data-language="${code}" aria-pressed="${String(code === language)}">${name}</button>`)}</div>`;

export const empty = (title, text, action) => html`<div class="empty"><h2>${title}</h2><p>${text}</p>${action}</div>`;

export const expenseRow = (e, { flagged = false, select = false, dated = true } = {}) => html`<li class="entry">
    ${select && html`<label class="pick"><input type="checkbox" name="pick" value="${e.id}" aria-label="Select ${e.merchant}"></label>`}
    <button type="button" class="entry-main" data-expense="${e.id}">
        ${dated && html`<time datetime="${e.date}">${shortDate(e.date)}</time>`}
        <span class="entry-name"><strong>${e.merchant}</strong><small>${e.category}${e.description && html` · ${e.description}`}</small></span>
        <span class="${flagged ? 'flagged' : ''}">${money(e.amount, e.currency)}</span>
    </button></li>`;

export const severity = level => html`<span class="severity ${level}">${{ critical: t`Critical`, high: t`High`, medium: t`Medium`, low: t`Low` }[level] ?? level}</span>`;

/** Rows of [label, value]; the value may be markup. */
export const facts = rows => html`<dl class="facts">${rows.filter(Boolean).map(([label, value]) => html`<div><dt>${label}</dt><dd>${value}</dd></div>`)}</dl>`;
