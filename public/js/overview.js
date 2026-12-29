// The front page: this month in one sentence, one chart and what needs attention.
import { $, amount, api, attempt, html, money, monthName, post, roughly, shortDate, toast } from './core.js';
import { monthChart, meter, tableView } from './charts.js';
import { currencyPicker, dataChanged, expenseRow, pageHead, scoped, showAlertCount } from './shared.js';
import { openExpensesFrom } from './entry.js';
import { capital, fromServer, language, plural, t } from './i18n.js';

export const load = (params, signal) => api(scoped('overview'), { signal });

const ordinal = n => language === 'ro' ? n : n + (n % 100 >= 11 && n % 100 <= 13 ? 'th' : ['th', 'st', 'nd', 'rd'][n % 10] ?? 'th');

function summary(o) {
    const last = monthName(o.previousMonth);
    const outlook = o.dayOfMonth < o.daysInMonth
        ? html`On course for about <strong>${amount(o.projected)}</strong> by the ${ordinal(o.daysInMonth)}.` : html`The month ends today.`;
    const change = o.changePercent === null ? '' : o.changePercent === 0 ? html` Exactly as much as at this point in ${last}.`
        : html` That is ${roughly(Math.abs(o.changePercent))}% ${o.changePercent > 0 ? t`more` : t`less`} than at this point in ${last}.`;
    const left = o.income > 0 && html` ${amount(o.income)} came in, so ${o.income >= o.spent ? html`${amount(o.income - o.spent)} is left` : html`you are ${amount(o.spent - o.income)} over`}.`;
    return html`<p class="lead">${outlook}${change}${left}</p>`;
}

const alertRow = a => html`<li class="entry"><a class="entry-main" href="#alerts"><time datetime="${a.date}">${shortDate(a.date)}</time>
    <span class="entry-name"><strong>${a.merchant}</strong><small>${fromServer(a.reason)}</small></span><span class="flagged">${money(a.amount, a.currency)}</span></a></li>`;

const budgetNote = b => b.spent > b.limit ? html`<strong class="bad">${amount(b.spent - b.limit)} over</strong>`
    : b.exhaustedOn ? html`Reached around ${shortDate(b.exhaustedOn)} at this pace` : html`${amount(b.limit - b.spent)} left`;

export const budgetLine = (b, action) => html`<li class="budget"><div class="line"><strong>${b.category}</strong><span>${amount(b.spent)} <small>of ${amount(b.limit)}</small></span></div>
    ${meter(b.percentage, { over: b.spent > b.limit, expected: b.limit ? b.projected / b.limit * 100 : 0 })}<p class="note">${budgetNote(b)}${action}</p></li>`;

export function view(o) {
    if (!o.expenseCount) {
        return html`${pageHead(t`Your statement is empty`)}
            <p class="lead">Add a few expenses and this page shows where the month is heading and which charges look wrong.</p>
            <div class="starts">
                <section><h2>Bring a bank statement</h2><p>Import a CSV export. You see every row before anything is saved.</p><a class="button" href="#import">Import a file</a></section>
                <section><h2>Type one in</h2><p>Amount, merchant, done. Press <kbd>N</kbd> anywhere to add another.</p><button type="button" class="button" data-do="add">Add an expense</button></section>
                <section><h2>Look around first</h2><p>Load eight months of sample data. You can erase it in the settings.</p><button type="button" class="button plain" data-sample>Load sample data</button></section>
            </div>`;
    }
    const month = capital(monthName(o.month)), last = capital(monthName(o.previousMonth));
    return html`${pageHead(t`${month} so far`, html`${currencyPicker(o.currency)}<button type="button" class="button add-desktop" data-do="add">Add expense</button>`)}
        <p class="figure">${amount(o.spent)} <span class="unit">${o.currency}</span></p>
        ${summary(o)}
        <figure class="chart-block"><figcaption class="legend"><span><i class="key now"></i>${month}</span><span><i class="key expected"></i>Expected</span><span><i class="key before"></i>${last}</span></figcaption>
            <div class="chart" id="month-chart"></div>
            ${tableView([t`Day`, month, last], Array.from({ length: Math.max(o.daily.length, o.previousCumulative.length) }, (_, i) => [i + 1, o.daily[i] ? amount(o.daily[i].cumulative) : '', o.previousCumulative[i] === undefined ? '' : amount(o.previousCumulative[i])]))}</figure>
        <div class="columns"><div>
            <section><div class="section-head"><h2>Needs your eye</h2>${o.alertCount > 0 && html`<a href="#alerts">${o.alertCount > o.alerts.length ? t`All ${plural(o.alertCount, 'alert')}` : t`Review`}</a>`}</div>
                ${o.alerts.length ? html`<ul class="entries">${o.alerts.map(alertRow)}</ul>` : html`<p class="quiet">Nothing stands out. Every charge was checked against your own history.</p>`}</section>
            <section><div class="section-head"><h2>Latest expenses</h2><a href="#expenses">All expenses</a></div><ul class="entries">${o.recent.map(e => expenseRow(e))}</ul></section>
        </div><div>
            <section><div class="section-head"><h2>Coming up</h2><a href="#recurring">Recurring</a></div>
                ${o.upcoming.length ? html`<ul class="entries">${o.upcoming.map(u => html`<li class="entry"><div class="entry-main"><time datetime="${u.date}">${shortDate(u.date)}</time><span class="entry-name"><strong>${u.name}</strong><small>${u.planned ? t`Planned` : t`Estimated from earlier charges`}</small></span>${money(u.amount, o.currency)}</div></li>`)}</ul>`
                    : html`<p class="quiet">No recurring charge is expected in the next two weeks.</p>`}</section>
            <section><div class="section-head"><h2>Budgets</h2><a href="#plan">${o.budgets.length ? t`All budgets` : t`Set one`}</a></div>
                ${o.budgets.length ? html`<ul class="budgets">${o.budgets.slice(0, 4).map(b => budgetLine(b))}</ul>` : html`<p class="quiet">A limit on one category is a good start. The plan page suggests amounts from your own spending.</p>`}</section>
            ${o.goals.length > 0 && html`<section><div class="section-head"><h2>Goals</h2><a href="#plan">All goals</a></div>
                <ul class="budgets">${o.goals.slice(0, 3).map(g => html`<li class="budget"><div class="line"><strong>${g.name}</strong><span>${roughly(g.percentage)}%</span></div>${meter(g.percentage)}<p class="note"><span>${amount(g.saved)} of ${money(g.targetAmount, g.currency)}</span></p></li>`)}</ul></section>`}
        </div></div>`;
}

export function ready(root, o) {
    showAlertCount(o.alertCount);
    $('[data-sample]', root)?.addEventListener('click', event => attempt(event.currentTarget, async () => {
        await post('demo-data');
        toast(t`Sample data loaded.`);
        await dataChanged();
    }));
    const host = $('#month-chart', root);
    if (host) {
        monthChart(host, { daily: o.daily, previous: o.previousCumulative, day: o.dayOfMonth, days: o.daysInMonth, projected: o.projected, currency: o.currency,
            names: [capital(monthName(o.month)), capital(monthName(o.previousMonth))] });
        openExpensesFrom(root, o.recent);
    }
}
