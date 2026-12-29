// Charges that come back every month, and plans from the connected tracker.
import { amount, api, fullDate, html, money, parseDate, shortDate } from './core.js';
import { currencyPicker, facts, link, pageHead, scoped } from './shared.js';
import { fromServer, plural, t } from './i18n.js';

export async function load(params, signal) {
    const insights = await api(scoped('insights'), { signal });
    const planned = await api(`integrations/csharp?currency=${insights.currency}`, { signal });
    return { insights, planned };
}

const late = r => parseDate(r.nextExpectedDate) < new Date(new Date().toDateString());

const row = r => html`<li class="entry"><a class="entry-main" href="${link('merchant', { name: r.merchant, currency: r.currency })}">
    <time datetime="${r.nextExpectedDate}">${shortDate(r.nextExpectedDate)}</time>
    <span class="entry-name"><strong>${r.merchant}</strong><small>${late(r) ? html`<span class="bad">Expected but not recorded yet</span>` : t`${r.category}, seen in ${plural(r.monthsActive, 'month')}`}</small></span>
    ${money(r.averageAmount, r.currency)}</a></li>`;

export function view({ insights: i, planned }) {
    const items = [...i.upcoming].sort((a, b) => a.nextExpectedDate.localeCompare(b.nextExpectedDate));
    const plans = planned.connection.connected;
    return html`${pageHead(t`Recurring`, currencyPicker(i.currency))}
        ${items.length ? html`<p class="figure">${amount(i.recurringMonthly)} <span class="unit">${i.currency} a month</span></p>
            <p class="lead">That is about <strong>${amount(i.recurringAnnual)}</strong> a year across ${plural(items.length, 'payment')}.</p>
            <section><div class="section-head"><h2>Next expected</h2><a href="/api/recurring/calendar.ics" download>Add to calendar (.ics)</a></div><ul class="entries">${items.map(row)}</ul>
            <p class="note">A charge counts as recurring after three similar amounts in three different months. Dates and amounts are estimates. A clear jump in price shows up in <a href="#alerts">Alerts</a>.</p></section>`
            : html`<p class="lead">Nothing recurring in ${i.currency} yet. Rent, subscriptions and bills appear here once the same merchant has charged a similar amount in three different months.</p>`}
        <section><div class="section-head"><h2>Planned subscriptions</h2><a href="${link('settings', { tab: 'connection' })}">${plans ? t`Connection` : t`Connect a tracker`}</a></div>
            ${plans ? html`${facts([[t`Per month`, money(planned.summary.monthlyEquivalent, i.currency)], [t`Per year`, money(planned.summary.annualEquivalent, i.currency)],
                    [t`Still due this month`, money(planned.summary.remainingThisMonth, i.currency)], [t`Last updated`, planned.connection.lastSyncedAt && fullDate(planned.connection.lastSyncedAt)]])}
                ${planned.summary.alerts.length > 0 && html`<ul class="notices">${planned.summary.alerts.slice(0, 20).map(a => html`<li>${fromServer(a.message)}</li>`)}</ul>`}
                <ul class="entries">${planned.summary.upcoming.slice(0, 50).map(p => html`<li class="entry"><div class="entry-main"><time datetime="${p.dueDate}">${shortDate(p.dueDate)}</time>
                    <span class="entry-name"><strong>${p.name}</strong><small>${p.matchedExpenseId !== null ? t`Already recorded as an expense` : t`Planned`}</small></span>${money(p.cost, p.currency)}</div></li>`)}</ul>`
                : html`<p class="quiet">If you keep your subscriptions in C# Expense Tracker, connect it and the plans count towards the month-end estimate.</p>`}</section>`;
}
