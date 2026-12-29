// Everything about one merchant.
import { $, amount, api, attempt, formProblem, fullDate, handleForm, html, monthYear, post, remove, shortMonth, toast } from './core.js';
import { barChart, tableView } from './charts.js';
import { currencyPicker, dataChanged, expenseRow, facts, link, pageHead, scoped } from './shared.js';
import { openExpensesFrom } from './entry.js';
import { capital, plural, t } from './i18n.js';

export const load = (params, signal) => api(scoped(`merchants/detail?name=${encodeURIComponent(params.get('name') ?? '')}`), { signal });

export function view(m) {
    const usual = m.categories[0].category;
    return html`<p class="back"><a href="${link('reports', { tab: 'merchants' })}">All merchants</a></p>${pageHead(m.merchant, currencyPicker(m.currency))}
        <p class="figure">${amount(m.total)} <span class="unit">${m.currency}</span></p>
        <p class="lead">${plural(m.count, 'charge')} since ${fullDate(m.firstDate)}.</p>
        ${facts([[t`Typical charge`, amount(m.median)], [t`Average`, amount(m.average)], [t`Smallest`, amount(m.smallest)], [t`Largest`, amount(m.largest)], [t`Last charge`, fullDate(m.lastDate)]])}
        <section><h2>The last twelve months</h2><figure class="chart-block"><div class="chart" id="merchant-chart"></div>${tableView([t`Month`, m.currency], m.months.map(x => [capital(monthYear(x.month)), amount(x.total)]))}</figure></section>
        <section><div class="section-head"><h2>Latest charges</h2><a href="${link('expenses', { search: m.merchant, currency: m.currency })}">All charges</a></div><ul class="entries">${m.recent.map(e => expenseRow(e))}</ul></section>
        <section><h2>Always file under</h2><p>Future imports and past charges from ${m.merchant} get this category.</p>
            <form class="inline-form"><label class="hidden" for="rule-category">Category</label><input id="rule-category" name="category" required maxlength="100" value="${usual}" autocomplete="off"><button type="submit" class="button">Apply</button>${formProblem}</form></section>`;
}

export function ready(root, m) {
    openExpensesFrom(root, m.recent);
    barChart($('#merchant-chart', root), { currency: m.currency, label: t`Spending at ${m.merchant} per month`,
        items: m.months.map(x => ({ label: shortMonth(x.month), name: capital(monthYear(x.month)), value: x.total })) });
    handleForm($('form', root), async ({ category }) => {
        const { rule } = await post('rules', { pattern: m.merchant, matchKind: 'exact', category });
        const { changed } = await post(`rules/${rule.id}/apply`);
        toast(changed ? t`${plural(changed, 'charge')} moved to ${category}.` : t`New charges go to ${category}.`, { action: t`Undo rule`, run: () => attempt(null, () => remove(`rules/${rule.id}`)) });
        await dataChanged();
    });
}
