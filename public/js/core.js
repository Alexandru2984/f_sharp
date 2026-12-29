// Shared building blocks: safe markup, the API client, formats, dialogs and messages.
import { escapeText, fromServer, language, locale, t, translated } from './i18n.js';

// ---- markup ----

// Every value placed into a template is escaped. Only the result of another
// template counts as markup, so user data can never become HTML.
class Markup {
    constructor(text) { this.text = text; }
    toString() { return this.text; }
}

const policy = window.trustedTypes?.createPolicy('finance', { createHTML: text => text }) ?? { createHTML: text => text };
const render = value =>
    value instanceof Markup ? value.text
    : Array.isArray(value) ? value.map(render).join('')
    : value === false || value === true || value == null ? ''
    : escapeText(String(value));

/** Markup from a template. Its fixed text appears in the chosen language, the values as they are. */
export const html = (parts, ...values) =>
    new Markup(translated(parts).map(piece => typeof piece === 'number' ? render(values[piece]) : piece).join(''));

export function fill(element, markup) {
    if (!(markup instanceof Markup)) throw new TypeError('fill() expects markup made with html``');
    element.innerHTML = policy.createHTML(markup.text);
    return element;
}

export const icon = name => html`<svg class="icon" aria-hidden="true"><use href="#i-${name}"></use></svg>`;
export const $ = (selector, root = document) => root.querySelector(selector);

// ---- API ----

export class ApiError extends Error {
    constructor(status, body) {
        super(fromServer(body?.error) || body?.errors?.map(fromServer).join(' ') || (status === 429 ? t`Too many requests. Wait a minute and try again.` : t`Something went wrong. Please try again.`));
        this.status = status;
        this.code = body?.code;
    }
}

const signedOutListeners = [];
export const onSignedOut = listener => signedOutListeners.push(listener);

export async function api(path, { method = 'GET', body, signal } = {}) {
    const form = body instanceof FormData;
    let response;
    try {
        response = await fetch('/api/' + path, {
            method, signal, cache: 'no-store', credentials: 'same-origin',
            headers: { 'Accept-Language': language, ...(body && !form && { 'Content-Type': 'application/json' }) },
            body: form ? body : body && JSON.stringify(body)
        });
    } catch (error) {
        if (error.name === 'AbortError') throw error;
        throw new ApiError(0, { error: t`No connection. Check your network and try again.` });
    }
    const data = response.headers.get('Content-Type')?.includes('json') ? await response.json() : null;
    if (response.ok) return data;
    const error = new ApiError(response.status, data);
    if (response.status === 401 && data?.error === 'Unauthorized') signedOutListeners.forEach(listener => listener());
    throw error;
}

export const post = (path, body = {}) => api(path, { method: 'POST', body });
export const put = (path, body) => api(path, { method: 'PUT', body });
export const patch = path => api(path, { method: 'PATCH' });
export const remove = path => api(path, { method: 'DELETE' });

// ---- formats ----

const number = new Intl.NumberFormat(locale, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const whole = new Intl.NumberFormat(locale, { maximumFractionDigits: 0 });
const tenths = new Intl.NumberFormat(locale, { maximumFractionDigits: 1 });
export const amount = value => number.format(value);
export const rounded = value => whole.format(value);
export const roughly = value => tenths.format(value);
export const money = (value, currency) => html`<span class="money">${amount(value)}<span class="unit"> ${currency}</span></span>`;
export const moneyText = (value, currency) => `${amount(value)} ${currency}`;

/** Expense dates are local wall-clock times; date-only text must not shift by the UTC offset. */
export const parseDate = text => text instanceof Date ? text : new Date(text.length === 10 ? text + 'T00:00:00' : text);
const format = options => { const f = new Intl.DateTimeFormat(locale, options); return value => f.format(parseDate(value)); };
export const shortDate = format({ day: 'numeric', month: 'short' });
export const fullDate = format({ day: 'numeric', month: 'short', year: 'numeric' });
export const longDate = format({ weekday: 'long', day: 'numeric', month: 'long' });
export const dateTime = format({ day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
export const clock = format({ hour: '2-digit', minute: '2-digit' });
export const monthName = text => new Intl.DateTimeFormat(locale, { month: 'long' }).format(parseDate(text.slice(0, 7) + '-01'));
export const monthYear = text => new Intl.DateTimeFormat(locale, { month: 'long', year: 'numeric' }).format(parseDate(text.slice(0, 7) + '-01'));
export const shortMonth = text => new Intl.DateTimeFormat(locale, { month: 'short' }).format(parseDate(text.slice(0, 7) + '-01'));

const two = n => String(n).padStart(2, '0');
export const isoDate = date => `${date.getFullYear()}-${two(date.getMonth() + 1)}-${two(date.getDate())}`;
export const isoDateTime = date => `${isoDate(date)}T${two(date.getHours())}:${two(date.getMinutes())}`;

export const ruleNames = {
    CAT_OUTLIER: t`Unusual for the category`, MERCHANT_SPIKE: t`Unusual for the merchant`, SUB_HIKE: t`Price increase`,
    DUPLICATE: t`Charged twice`, BURST: t`Rapid charges`, NEW_MERCHANT: t`Large first charge`,
    CAT_CHANGE: t`Category changed`, NIGHT: t`Night charge`, LEGACY: t`Earlier finding`
};

// ---- messages ----

export function toast(message, { action, run, problem = false } = {}) {
    const area = $('#toasts');
    const item = document.createElement('div');
    item.className = problem ? 'toast problem' : 'toast';
    fill(item, html`<span>${message}</span>${action && html`<button type="button">${action}</button>`}`);
    const close = () => item.remove();
    const timer = setTimeout(close, action ? 8000 : 4500);
    $('button', item)?.addEventListener('click', () => { clearTimeout(timer); close(); run(); });
    // One message at a time keeps the screen free on a phone.
    area.replaceChildren(item);
}

/** Runs an action, disables its button meanwhile and shows what went wrong. */
export async function attempt(button, work, showProblem = message => toast(message, { problem: true })) {
    if (button?.getAttribute('aria-busy') === 'true') return undefined;
    button?.setAttribute('aria-busy', 'true');
    try {
        return await work();
    } catch (error) {
        if (error.name === 'AbortError') return undefined;
        if (!(error instanceof ApiError)) console.error(error);
        showProblem(error.message, error);
        return undefined;
    } finally {
        button?.removeAttribute('aria-busy');
    }
}

// ---- dialogs ----

export function openDialog(title, body, { wide = false } = {}) {
    const dialog = document.createElement('dialog');
    dialog.className = wide ? 'dialog wide' : 'dialog';
    dialog.setAttribute('aria-labelledby', 'dialog-title');
    fill(dialog, html`<div class="dialog-head"><h2 id="dialog-title">${title}</h2>
        <button type="button" class="icon-button" data-close aria-label="Close">${icon('close')}</button></div>
        <div class="dialog-body">${body}</div>`);
    dialog.addEventListener('click', event => {
        if (event.target === dialog || event.target.closest('[data-close]')) dialog.close();
    });
    dialog.addEventListener('close', () => dialog.remove());
    document.body.append(dialog);
    dialog.showModal();
    return dialog;
}

export const closeDialogs = () => document.querySelectorAll('dialog[open]').forEach(dialog => dialog.close());

export function confirmDialog(title, text, action, { danger = true } = {}) {
    return new Promise(resolve => {
        const dialog = openDialog(title, html`<p>${text}</p><div class="actions">
            <button type="button" class="button ${danger ? 'danger' : ''}" data-yes>${action}</button>
            <button type="button" class="button plain" data-close>Cancel</button></div>`);
        let answer = false;
        $('[data-yes]', dialog).addEventListener('click', () => { answer = true; dialog.close(); });
        dialog.addEventListener('close', () => resolve(answer));
    });
}

/** Submits a form: keeps the entries on failure and puts the problem next to them. */
export function handleForm(form, work) {
    form.addEventListener('submit', event => {
        event.preventDefault();
        const problem = $('.form-problem', form);
        if (problem) problem.textContent = '';
        attempt($('[type="submit"]', form), () => work(Object.fromEntries(new FormData(form)), form),
            problem ? message => { problem.textContent = message; } : undefined);
    });
}

export const formProblem = html`<p class="form-problem" role="alert"></p>`;

/** Offers data as a file without sending it anywhere. */
export function saveFile(name, type, text) {
    const url = URL.createObjectURL(new Blob([text], { type }));
    const link = document.createElement('a');
    link.href = url;
    link.download = name;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}
