// Every expense: search, filters, and changes to several at once.
import { $, api, attempt, confirmDialog, formProblem, handleForm, html, isoDate, longDate, openDialog, post, toast } from './core.js';
import { categories, currencyOptions, dataChanged, expenseRow, go, link, pageHead, session } from './shared.js';
import { openExpensesFrom } from './entry.js';
import { capital, plural, t } from './i18n.js';

const PAGE = 40;
const names = ['search', 'category', 'currency', 'from', 'to', 'minAmount', 'maxAmount', 'sort'];
const sorts = { newest: t`Newest first`, oldest: t`Oldest first`, 'amount-desc': t`Largest first`, 'amount-asc': t`Smallest first` };

const filtersOf = params => Object.fromEntries(names.map(name => [name, params.get(name) ?? '']).filter(([, value]) => value));

export async function load(params, signal) {
    const query = new URLSearchParams({ ...filtersOf(params), page: params.get('page') ?? 1, pageSize: PAGE });
    return api('expenses?' + query, { signal });
}

function describe(f) {
    return [
        f.search && ['search', `“${f.search}”`], f.category && ['category', f.category], f.currency && ['currency', f.currency],
        f.from && ['from', t`from ${longDate(f.from)}`], f.to && ['to', t`until ${longDate(f.to)}`],
        f.minAmount && ['minAmount', t`at least ${f.minAmount}`], f.maxAmount && ['maxAmount', t`at most ${f.maxAmount}`]
    ].filter(Boolean);
}

/** Day headings only make sense while the list is in date order. */
function list(items, byDay) {
    if (!byDay) return html`<ul class="entries">${items.map(e => expenseRow(e, { select: true }))}</ul>`;
    const days = new Map();
    for (const e of items) days.set(e.date.slice(0, 10), [...(days.get(e.date.slice(0, 10)) ?? []), e]);
    return [...days].map(([day, own]) => html`<section class="day-group"><h2>${capital(longDate(day))}${day.slice(0, 4) !== String(new Date().getFullYear()) && ` ${day.slice(0, 4)}`}</h2>
        <ul class="entries">${own.map(e => expenseRow(e, { select: true, dated: false }))}</ul></section>`);
}

export function view(result, params) {
    const f = filtersOf(params);
    const pages = Math.max(1, Math.ceil(result.total / PAGE)), page = result.page;
    const today = new Date(), first = new Date(today.getFullYear(), today.getMonth(), 1);
    const ranges = [[t`This month`, first, today], [t`Last month`, new Date(today.getFullYear(), today.getMonth() - 1, 1), new Date(today.getFullYear(), today.getMonth(), 0)],
        [t`This year`, new Date(today.getFullYear(), 0, 1), today]];
    const option = (value, label, selected) => html`<option value="${value}" ${value === selected && html`selected`}>${label}</option>`;
    return html`${pageHead(t`Expenses`, html`<button type="button" class="button add-desktop" data-do="add">Add expense</button>`)}
        <form class="filters" role="search">
            <div class="search-line"><input type="search" name="search" maxlength="200" value="${f.search}" placeholder="Merchant or note" aria-label="Search merchant or note"><button type="submit" class="button">Search</button></div>
            <details ${describe(f).some(([name]) => name !== 'search') && html`open`}><summary>Filters</summary><div class="filter-grid">
                <label>Category<select name="category">${option('', t`All`)}${[...new Set([...categories(), f.category].filter(Boolean))].map(c => option(c, c, f.category))}</select></label>
                <label>Currency<select name="currency">${option('', t`All`)}${currencyOptions(f.currency)}</select></label>
                <label>From<input type="date" name="from" min="1900-01-01" max="2100-12-31" value="${f.from}"></label>
                <label>Until<input type="date" name="to" min="1900-01-01" max="2100-12-31" value="${f.to}"></label>
                <label>At least<input type="number" inputmode="decimal" name="minAmount" min="0" max="100000000" step="0.01" value="${f.minAmount}"></label>
                <label>At most<input type="number" inputmode="decimal" name="maxAmount" min="0" max="100000000" step="0.01" value="${f.maxAmount}"></label>
                <label>Order<select name="sort">${Object.entries(sorts).map(([value, label]) => option(value, label, f.sort || 'newest'))}</select></label></div>
                <div class="actions"><button type="submit" class="button small">Apply</button>${ranges.map(([label, from, to]) => html`<a class="chip" href="${link('expenses', { ...f, from: isoDate(from), to: isoDate(to) })}">${label}</a>`)}</div></details>
            ${describe(f).length > 0 && html`<p class="active-filters">${describe(f).map(([name, label]) => html`<a class="chip on" href="${link('expenses', { ...f, [name]: '' })}">${label}<span aria-hidden="true"> ×</span><span class="hidden">, remove filter</span></a>`)}<a href="#expenses">Clear all</a></p>`}
        </form>
        <div class="list-head"><p>${plural(result.total, 'expense')}</p><p><button type="button" class="text-button" data-select aria-pressed="false">Select</button> <a href="/api/expenses/export?${new URLSearchParams(f)}" download>Export CSV</a></p></div>
        ${result.items.length ? list(result.items, !f.sort || f.sort === 'newest' || f.sort === 'oldest')
            : html`<p class="quiet">${session.merchants.length ? t`No expense matches these filters.` : t`No expenses yet. Add one or import a bank statement.`}</p>`}
        ${pages > 1 && html`<nav class="pager" aria-label="Pages">${page > 1 ? html`<a class="button plain" rel="prev" href="${link('expenses', { ...f, page: page - 1 })}">Previous</a>` : html`<span></span>`}
            <span>Page ${page} of ${pages}</span>${page < pages ? html`<a class="button plain" rel="next" href="${link('expenses', { ...f, page: page + 1 })}">Next</a>` : html`<span></span>`}</nav>`}
        <div class="selection-bar" role="region" aria-label="Selected expenses" hidden><span aria-live="polite"></span>
            <button type="button" class="button small" data-bulk="categorize">Set category</button><button type="button" class="button small danger" data-bulk="delete">Delete</button></div>`;
}

export function ready(root, result, params) {
    openExpensesFrom(root, result.items);
    const form = $('form.filters', root);
    form.addEventListener('submit', event => {
        event.preventDefault();
        const values = Object.fromEntries(new FormData(form));
        if (values.sort === 'newest') values.sort = '';
        go('expenses', values);
    });

    const bar = $('.selection-bar', root), toggle = $('[data-select]', root);
    const picked = () => [...root.querySelectorAll('[name="pick"]:checked')].map(box => Number(box.value));
    const update = () => {
        const count = picked().length;
        bar.hidden = count === 0;
        $('span', bar).textContent = t`${count} selected`;
    };
    toggle.addEventListener('click', () => {
        const on = root.classList.toggle('selecting');
        toggle.setAttribute('aria-pressed', String(on));
        toggle.textContent = on ? t`Stop selecting` : t`Select`;
        if (!on) root.querySelectorAll('[name="pick"]').forEach(box => { box.checked = false; });
        update();
    });
    root.addEventListener('change', event => { if (event.target.name === 'pick') update(); });
    $('[data-bulk="delete"]', root).addEventListener('click', async event => {
        const button = event.currentTarget, ids = picked();
        if (!await confirmDialog(t`Delete ${plural(ids.length, 'expense')}?`, t`This cannot be undone.`, t`Delete`)) return;
        attempt(button, async () => {
            const { changed } = await post('expenses/bulk', { ids, action: 'delete' });
            toast(t`${plural(changed, 'expense')} deleted.`);
            await dataChanged();
        });
    });
    $('[data-bulk="categorize"]', root).addEventListener('click', () => {
        const ids = picked();
        const dialog = openDialog(t`Category for ${plural(ids.length, 'expense')}`, html`<form><div class="field"><label for="bulk-category">Category</label>
            <input id="bulk-category" name="category" list="bulk-categories" required maxlength="100" autocomplete="off"><datalist id="bulk-categories">${categories().map(c => html`<option value="${c}"></option>`)}</datalist></div>
            ${formProblem}<div class="actions"><button type="submit" class="button">Set category</button></div></form>`);
        handleForm($('form', dialog), async ({ category }) => {
            const { changed } = await post('expenses/bulk', { ids, action: 'categorize', category });
            dialog.close();
            toast(t`${plural(changed, 'expense')} moved to ${category}.`);
            await dataChanged();
        });
    });
}
