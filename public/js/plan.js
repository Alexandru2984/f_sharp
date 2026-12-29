// Monthly limits per category and savings goals.
import { $, amount, api, attempt, confirmDialog, formProblem, fullDate, handleForm, html, isoDate, money, monthName, openDialog, post, put, remove, roughly, shortDate, toast } from './core.js';
import { meter } from './charts.js';
import { categories, currencyOptions, currencyPicker, defaultCurrency, pageHead, refresh, scoped } from './shared.js';
import { budgetLine } from './overview.js';
import { plural, t } from './i18n.js';

export async function load(params, signal) {
    const [overview, ideas, goals] = await Promise.all([api(scoped('overview'), { signal }), api(scoped('budgets/suggestions'), { signal }), api('goals', { signal })]);
    return { overview, ideas: ideas.suggestions, goals };
}

const goalNote = g => g.saved >= g.targetAmount ? t`Reached.`
    : [g.deadline && g.monthlyNeeded !== null && t`${amount(g.monthlyNeeded)} a month gets you there by ${fullDate(g.deadline)}.`,
        g.expectedDate ? t`At your pace of ${amount(g.monthlyPace)} a month: ${fullDate(g.expectedDate)}.` : !g.deadline && t`Put something aside to see when you get there.`].filter(Boolean).join(' ');

const goalCard = g => html`<article class="goal" data-goal="${g.id}"><div class="line"><h3>${g.name}</h3><span>${roughly(g.percentage)}%</span></div>
    <p class="goal-amount">${amount(g.saved)} <small>of ${money(g.targetAmount, g.currency)}</small></p>${meter(g.percentage)}<p class="note">${goalNote(g)}</p>
    <div class="actions"><button type="button" class="button small" data-goal-act="add">Put aside</button><button type="button" class="button small plain" data-goal-act="take">Take out</button><button type="button" class="text-button" data-goal-act="edit">Edit</button></div>
    ${g.entries.length > 0 && html`<details><summary>History</summary><ul class="entries">${g.entries.slice(0, 50).map(e => html`<li class="entry"><div class="entry-main"><time datetime="${e.date}">${shortDate(e.date)}</time>
        <span class="entry-name">${e.amount < 0 ? t`Taken out` : t`Set aside`}${e.note && html`<small>${e.note}</small>`}</span>${money(e.amount, g.currency)}</div><button type="button" class="text-button" data-entry="${e.id}" aria-label="Remove entry of ${shortDate(e.date)}">Remove</button></li>`)}</ul></details>`}</article>`;

export function view({ overview: o, ideas, goals }) {
    const limit = o.budgets.reduce((sum, b) => sum + b.limit, 0), spent = o.budgets.reduce((sum, b) => sum + b.spent, 0);
    return html`${pageHead(t`Budgets and goals`, currencyPicker(o.currency))}
        <section><div class="section-head"><h2>Limits for ${monthName(o.month)}</h2><button type="button" class="button small" data-new-budget>New limit</button></div>
            ${o.budgets.length ? html`<p class="lead"><strong>${amount(spent)}</strong> of ${money(limit, o.currency)} used, ${o.daysInMonth - o.dayOfMonth ? t`${plural(o.daysInMonth - o.dayOfMonth, 'day')} to go` : t`last day of the month`}. The small mark shows where each category is heading.</p>
                <ul class="budgets two">${o.budgets.map(b => budgetLine(b, html`<button type="button" class="text-button" data-budget="${b.category}" aria-label="Change the limit for ${b.category}">Change</button>`))}</ul>`
                : html`<p class="quiet">No limits in ${o.currency} yet.</p>`}
            ${ideas.length > 0 && html`<div class="ideas"><p>Based on your last three months:</p>${ideas.map(i => html`<button type="button" class="chip" data-idea="${i.category}">${i.category} ${amount(i.limit)}</button>`)}</div>`}</section>
        <section><div class="section-head"><h2>Goals</h2><button type="button" class="button small" data-new-goal>New goal</button></div>
            ${goals.length ? html`<div class="goals">${goals.map(goalCard)}</div>` : html`<p class="quiet">Saving for something? Give it a name and an amount, then note what you put aside. The page tells you when you will get there.</p>`}</section>`;
}

function budgetDialog(currency, budget = {}) {
    const editing = budget.limit !== undefined && budget.known;
    const dialog = openDialog(editing ? t`Limit for ${budget.category}` : t`New limit`, html`<form>
        ${editing ? html`<input type="hidden" name="category" value="${budget.category}"><input type="hidden" name="currency" value="${currency}">` : html`<div class="field"><label for="budget-category">Category</label>
            <input id="budget-category" name="category" list="budget-categories" required maxlength="100" autocomplete="off" value="${budget.category}"><datalist id="budget-categories">${categories().map(c => html`<option value="${c}"></option>`)}</datalist></div>`}
        <div class="amount-fields"><div class="field"><label for="budget-limit">Limit per month</label><input id="budget-limit" name="limitAmount" type="number" inputmode="decimal" min="0.01" max="99999999.99" step="0.01" required value="${budget.limit}"></div>
            ${!editing && html`<div class="field"><label for="budget-currency">Currency</label><select id="budget-currency" name="currency">${currencyOptions(currency)}</select></div>`}</div>
        ${formProblem}<div class="actions"><button type="submit" class="button">Save limit</button>${editing && html`<button type="button" class="button plain danger-text" data-delete>Remove limit</button>`}</div></form>`);
    $(editing ? '#budget-limit' : '#budget-category', dialog).focus();
    handleForm($('form', dialog), async values => {
        await post('budgets', { ...values, limitAmount: Number(values.limitAmount) });
        dialog.close();
        toast(t`Limit for ${values.category} saved.`);
        await refresh();
    });
    $('[data-delete]', dialog)?.addEventListener('click', event => attempt(event.currentTarget, async () => {
        await remove(`budgets/${encodeURIComponent(budget.category)}?currency=${currency}`);
        dialog.close();
        toast(t`Limit for ${budget.category} removed.`, { action: t`Undo`, run: () => attempt(null, async () => { await post('budgets', { category: budget.category, currency, limitAmount: budget.limit }); await refresh(); }) });
        await refresh();
    }));
}

function goalDialog(goal) {
    const g = { name: '', targetAmount: '', currency: defaultCurrency(), deadline: '', ...goal };
    const dialog = openDialog(goal ? t`Edit goal` : t`New goal`, html`<form>
        <div class="field"><label for="goal-name">What for?</label><input id="goal-name" name="name" required maxlength="100" value="${g.name}" autocomplete="off" placeholder="Summer trip"></div>
        <div class="amount-fields"><div class="field"><label for="goal-target">Amount</label><input id="goal-target" name="targetAmount" type="number" inputmode="decimal" min="0.01" max="99999999.99" step="0.01" required value="${g.targetAmount}"></div>
            <div class="field"><label for="goal-currency">Currency</label><select id="goal-currency" name="currency">${currencyOptions(g.currency)}</select></div></div>
        <div class="field"><label for="goal-deadline">By when (optional)</label><input id="goal-deadline" name="deadline" type="date" min="1900-01-01" max="2100-12-31" value="${g.deadline?.slice(0, 10)}"></div>
        ${formProblem}<div class="actions"><button type="submit" class="button">Save goal</button>${goal && html`<button type="button" class="button plain danger-text" data-delete>Delete goal</button>`}</div></form>`);
    $('#goal-name', dialog).focus();
    handleForm($('form', dialog), async values => {
        const body = { ...values, targetAmount: Number(values.targetAmount), deadline: values.deadline || null };
        await (goal ? put(`goals/${goal.id}`, body) : post('goals', body));
        dialog.close();
        toast(t`${values.name} saved.`);
        await refresh();
    });
    $('[data-delete]', dialog)?.addEventListener('click', async () => {
        dialog.close();
        if (!await confirmDialog(t`Delete ${goal.name}?`, t`The goal and its history are removed. Your expenses stay as they are.`, t`Delete goal`)) return;
        attempt(null, async () => { await remove(`goals/${goal.id}`); toast(t`${goal.name} deleted.`); await refresh(); });
    });
}

function entryDialog(goal, sign) {
    const dialog = openDialog(sign > 0 ? t`Put aside for ${goal.name}` : t`Take out of ${goal.name}`, html`<form>
        <div class="field"><label for="goal-amount">Amount in ${goal.currency}</label><input id="goal-amount" name="amount" type="number" inputmode="decimal" min="0.01" max="99999999.99" step="0.01" required value="${sign > 0 && goal.monthlyNeeded ? goal.monthlyNeeded : ''}"></div>
        <div class="field"><label for="goal-date">Date</label><input id="goal-date" name="date" type="date" required min="1900-01-01" max="2100-12-31" value="${isoDate(new Date())}"></div>
        <div class="field"><label for="goal-note">Note (optional)</label><input id="goal-note" name="note" maxlength="200" autocomplete="off"></div>
        ${formProblem}<div class="actions"><button type="submit" class="button">${sign > 0 ? t`Put aside` : t`Take out`}</button></div></form>`);
    $('#goal-amount', dialog).select();
    handleForm($('form', dialog), async values => {
        await post(`goals/${goal.id}/entries`, { ...values, amount: sign * Number(values.amount) });
        dialog.close();
        toast(t`${goal.name} updated.`);
        await refresh();
    });
}

export function ready(root, { overview: o, ideas, goals }) {
    root.addEventListener('click', event => {
        const button = event.target.closest('button');
        if (!button) return;
        const { budget, idea, goalAct, entry } = button.dataset;
        const goal = goals.find(g => String(g.id) === button.closest('[data-goal]')?.dataset.goal);
        if (button.matches('[data-new-budget]')) budgetDialog(o.currency);
        else if (budget) { const b = o.budgets.find(x => x.category === budget); budgetDialog(o.currency, { category: b.category, limit: b.limit, known: true }); }
        else if (idea) { const i = ideas.find(x => x.category === idea); budgetDialog(o.currency, { category: i.category, limit: i.limit }); }
        else if (button.matches('[data-new-goal]')) goalDialog();
        else if (goalAct === 'edit') goalDialog(goal);
        else if (goalAct) entryDialog(goal, goalAct === 'add' ? 1 : -1);
        else if (entry) attempt(button, async () => { await remove(`goals/${goal.id}/entries/${entry}`); await refresh(); });
    });
}
