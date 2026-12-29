// Adding and changing expenses and income.
import { $, amount, attempt, formProblem, handleForm, html, isoDateTime, moneyText, openDialog, post, put, remove, toast } from './core.js';
import { categories, currencyOptions, dataChanged, defaultCurrency, session } from './shared.js';
import { t } from './i18n.js';

const field = (id, label, control, hint) => html`<div class="field"><label for="${id}">${label}</label>${control}${hint && html`<small id="${id}-hint">${hint}</small>`}</div>`;

const amountFields = item => html`<div class="amount-fields">
    ${field('entry-amount', t`Amount`, html`<input id="entry-amount" name="amount" type="number" inputmode="decimal" min="0.01" max="99999999.99" step="0.01" required value="${item.amount}" autocomplete="off">`)}
    ${field('entry-currency', t`Currency`, html`<select id="entry-currency" name="currency">${currencyOptions(item.currency)}</select>`)}</div>`;

const dateField = item => field('entry-date', t`When`, html`<input id="entry-date" name="date" type="datetime-local" required min="1900-01-01T00:00" max="2100-12-31T23:59" value="${item.date.slice(0, 16)}">`);

export function expenseDialog(item, { focus = 'entry-amount' } = {}) {
    const editing = item?.id !== undefined;
    const e = { amount: '', currency: defaultCurrency(), merchant: '', category: '', description: '', date: isoDateTime(new Date()), ...item };
    const dialog = openDialog(editing ? t`Edit expense` : t`Add expense`, html`
        ${!editing && html`<div class="switch" role="group" aria-label="Kind of entry"><button type="button" aria-pressed="true">Expense</button><button type="button" aria-pressed="false" data-income>Income</button></div>`}
        <form>${amountFields(e)}
            ${field('entry-merchant', t`Merchant`, html`<input id="entry-merchant" name="merchant" list="known-merchants" maxlength="200" required value="${e.merchant}" autocomplete="off">
                <datalist id="known-merchants">${session.merchants.map(m => html`<option value="${m.merchant}"></option>`)}</datalist>`)}
            ${field('entry-category', t`Category`, html`<input id="entry-category" name="category" list="known-categories" maxlength="100" required value="${e.category}" autocomplete="off">
                <datalist id="known-categories">${categories().map(c => html`<option value="${c}"></option>`)}</datalist>`)}
            ${dateField(e)}
            ${field('entry-description', t`Note (optional)`, html`<input id="entry-description" name="description" maxlength="500" value="${e.description}" autocomplete="off">`)}
            ${formProblem}
            <div class="actions"><button type="submit" class="button">${editing ? t`Save changes` : t`Add expense`}</button>
                ${editing && html`<button type="button" class="button plain" data-copy>Duplicate</button><button type="button" class="button plain danger-text" data-delete>Delete</button>`}</div>
            ${editing && html`<p><a href="#merchant?name=${encodeURIComponent(e.merchant)}&amp;currency=${e.currency}" data-close>Everything at ${e.merchant}</a></p>`}
        </form>`);
    const form = $('form', dialog);
    $('#' + focus, dialog).focus();

    // A known merchant fills in its usual category until the person chooses one.
    let chosen = e.category !== '';
    form.elements.category.addEventListener('input', () => { chosen = form.elements.category.value !== ''; });
    form.elements.merchant.addEventListener('input', () => {
        const known = session.merchants.find(m => m.merchant.toLowerCase() === form.elements.merchant.value.trim().toLowerCase());
        if (known && !chosen) form.elements.category.value = known.category;
    });

    handleForm(form, async values => {
        const body = { ...values, amount: Number(values.amount) };
        await (editing ? put(`expenses/${e.id}`, body) : post('expenses', body));
        dialog.close();
        toast(editing ? t`Changes saved.` : t`Added ${moneyText(body.amount, body.currency)} at ${body.merchant}.`);
        await dataChanged();
    });
    $('[data-income]', dialog)?.addEventListener('click', () => { dialog.close(); incomeDialog(); });
    $('[data-copy]', dialog)?.addEventListener('click', () => { dialog.close(); expenseDialog({ ...e, id: undefined, date: isoDateTime(new Date()) }); });
    $('[data-delete]', dialog)?.addEventListener('click', event => attempt(event.currentTarget, async () => {
        await remove(`expenses/${e.id}`);
        dialog.close();
        toast(t`Deleted ${amount(e.amount)} ${e.currency} at ${e.merchant}.`, { action: t`Undo`, run: () => attempt(null, async () => {
            await post('expenses', { amount: e.amount, currency: e.currency, merchant: e.merchant, category: e.category, description: e.description, date: e.date });
            await dataChanged();
        }) });
        await dataChanged();
    }));
}

export function incomeDialog(item) {
    const editing = item !== undefined;
    const i = { amount: '', currency: defaultCurrency(), source: '', note: '', date: isoDateTime(new Date()), ...item };
    const dialog = openDialog(editing ? t`Edit income` : t`Add income`, html`
        ${!editing && html`<div class="switch" role="group" aria-label="Kind of entry"><button type="button" aria-pressed="false" data-expense-kind>Expense</button><button type="button" aria-pressed="true">Income</button></div>`}
        <form>${amountFields(i)}
            ${field('entry-source', t`From`, html`<input id="entry-source" name="source" maxlength="100" required value="${i.source}" autocomplete="off" placeholder="Salary">`)}
            ${dateField(i)}
            ${field('entry-note', t`Note (optional)`, html`<input id="entry-note" name="note" maxlength="300" value="${i.note}" autocomplete="off">`)}
            ${formProblem}
            <div class="actions"><button type="submit" class="button">${editing ? t`Save changes` : t`Add income`}</button>
                ${editing && html`<button type="button" class="button plain danger-text" data-delete>Delete</button>`}</div></form>`);
    $('#entry-amount', dialog).focus();
    handleForm($('form', dialog), async values => {
        const body = { ...values, amount: Number(values.amount) };
        await (editing ? put(`incomes/${i.id}`, body) : post('incomes', body));
        dialog.close();
        toast(editing ? t`Changes saved.` : t`Added ${moneyText(body.amount, body.currency)} from ${body.source}.`);
        await dataChanged();
    });
    $('[data-expense-kind]', dialog)?.addEventListener('click', () => { dialog.close(); expenseDialog(); });
    $('[data-delete]', dialog)?.addEventListener('click', event => attempt(event.currentTarget, async () => {
        await remove(`incomes/${i.id}`);
        dialog.close();
        toast(t`Income deleted.`);
        await dataChanged();
    }));
}

/** Rows made with expenseRow() open the expense they stand for. */
export function openExpensesFrom(root, expenses) {
    const byId = new Map(expenses.map(e => [String(e.id), e]));
    root.addEventListener('click', event => {
        const row = event.target.closest('[data-expense]');
        if (row && byId.has(row.dataset.expense)) expenseDialog(byId.get(row.dataset.expense));
    });
}

/** Understands "12.50 lidl" and "12,5 eur city transit". */
export function parseQuickEntry(text) {
    const match = /^(\d{1,8}(?:[.,]\d{1,2})?)\s*(?:([a-z]{3})\s+)?(\S.*)$/i.exec(text.trim());
    if (!match) return null;
    const currency = match[2]?.toUpperCase();
    const isCurrency = currency && [...session.currencies.map(c => c.currency), 'EUR', 'RON', 'USD', 'GBP'].includes(currency);
    const name = isCurrency || !match[2] ? match[3] : `${match[2]} ${match[3]}`;
    const known = session.merchants.find(m => m.merchant.toLowerCase() === name.toLowerCase())
        ?? session.merchants.find(m => m.merchant.toLowerCase().startsWith(name.toLowerCase()));
    return { amount: match[1].replace(',', '.'), currency: isCurrency ? currency : defaultCurrency(), merchant: known?.merchant ?? name, category: known?.category ?? '' };
}
