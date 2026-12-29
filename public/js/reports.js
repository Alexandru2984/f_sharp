// Looking back: one month, one year, money in and out, and all merchants.
import { $, amount, api, fill, fullDate, html, isoDate, money, monthYear, parseDate, roughly, rounded, shortDate, shortMonth } from './core.js';
import { barChart, flowChart, meter, tableView, yearCalendar } from './charts.js';
import { currencyPicker, facts, go, link, pageHead, scoped, session, tabs } from './shared.js';
import { incomeDialog } from './entry.js';
import { capital, fromServer, plural, t } from './i18n.js';

const views = ['month', 'year', 'cashflow', 'merchants'];
const tabOf = params => views.includes(params.get('tab')) ? params.get('tab') : 'month';
const thisMonth = () => isoDate(new Date()).slice(0, 7);
const shiftMonth = (month, by) => isoDate(new Date(Number(month.slice(0, 4)), Number(month.slice(5)) - 1 + by, 1)).slice(0, 7);

export async function load(params, signal) {
    switch (tabOf(params)) {
        case 'year': return api(scoped(`reports/yearly?year=${encodeURIComponent(params.get('year') ?? '')}`), { signal });
        case 'cashflow': {
            const [flow, incomes] = await Promise.all([api(scoped('cashflow'), { signal }), api('incomes', { signal })]);
            return { ...flow, incomes };
        }
        case 'merchants': return { currency: null, merchants: session.currency ? await api(scoped('merchants'), { signal }) : session.merchants };
        default: return api(scoped(`reports/monthly?month=${encodeURIComponent(params.get('month') ?? thisMonth())}`), { signal });
    }
}

const change = (now, before) => before > 0 ? `${now >= before ? '+' : '−'}${roughly(Math.abs((now - before) / before * 100))}%` : t`New`;

const shares = (rows, currency, target) => html`<ul class="budgets">${rows.map(r => html`<li class="budget"><div class="line"><a href="${target(r)}"><strong>${r.name}</strong></a><span>${money(r.total, currency)} <small>${r.note}</small></span></div>${meter(r.share)}</li>`)}</ul>`;

function month(r) {
    const from = `${r.month}-01`, end = parseDate(from);
    const to = isoDate(new Date(end.getFullYear(), end.getMonth() + 1, 0));
    const top = r.topMerchants[0]?.total ?? 1;
    return html`<div class="stepper"><a class="icon-button" href="${link('reports', { tab: 'month', month: shiftMonth(r.month, -1) })}" aria-label="Previous month">‹</a><h2>${capital(monthYear(r.month))}</h2>
            ${r.month < thisMonth() ? html`<a class="icon-button" href="${link('reports', { tab: 'month', month: shiftMonth(r.month, 1) })}" aria-label="Next month">›</a>` : html`<span></span>`}</div>
        ${r.expenseCount ? html`<p class="figure">${amount(r.total)} <span class="unit">${r.currency}</span></p>
            <p class="lead">${plural(r.expenseCount, 'expense')}. ${r.previousMonthTotal > 0 ? t`${change(r.total, r.previousMonthTotal)} compared with ${amount(r.previousMonthTotal)} in the month before.` : t`There is no month before it to compare with.`}
                ${r.anomalyCount > 0 && html`<a href="#alerts">${plural(r.anomalyCount, 'charge')} still flagged.</a>`}</p>
            <div class="columns even"><section><h2>By category</h2>${shares(r.byCategory.map(c => ({ name: c.category, total: c.total, share: c.share, note: `${roughly(c.share)}%` })), r.currency, c => link('expenses', { category: c.name, currency: r.currency, from, to }))}</section>
                <section><h2>Top merchants</h2>${shares(r.topMerchants.map(m => ({ name: m.merchant, total: m.total, share: m.total / top * 100, note: `${m.count}×` })), r.currency, m => link('merchant', { name: m.name, currency: r.currency }))}</section></div>`
            : html`<p class="quiet">Nothing recorded in ${monthYear(r.month)}${session.currencies.length > 1 && t` in ${r.currency}`}.</p>`}`;
}

function year(r) {
    const { year: y } = r, compared = r.previousTotal > 0;
    return html`<div class="stepper">${r.years.includes(y - 1) || y > Math.min(...r.years) ? html`<a class="icon-button" href="${link('reports', { tab: 'year', year: y - 1 })}" aria-label="Previous year">‹</a>` : html``}<h2>${y}</h2>
            ${y < Math.max(...r.years) ? html`<a class="icon-button" href="${link('reports', { tab: 'year', year: y + 1 })}" aria-label="Next year">›</a>` : html`<span></span>`}</div>
        ${r.count ? html`<p class="figure">${amount(r.total)} <span class="unit">${r.currency}</span></p>
            <p class="lead">${plural(r.count, 'expense')}${r.previousTotal > 0 && t`, ${change(r.total, r.previousTotal)} compared with all of ${y - 1}`}.${r.income > 0 && t` ${amount(r.income)} came in.`}</p>
            <section><h2>Every day of the year</h2><div class="calendar" id="year-calendar"></div></section>
            <section><h2>Month by month</h2><figure class="chart-block"><figcaption class="legend"><span><i class="key now"></i>${y}</span>${r.previousTotal > 0 && html`<span><i class="key reference"></i>${y - 1}</span>`}</figcaption><div class="chart" id="year-months"></div>
                ${tableView([t`Month`, y, compared && y - 1].filter(Boolean), r.months.map(m => [capital(shortMonth(m.month)), amount(m.total), ...(compared ? [amount(m.previous)] : [])]))}</figure></section>
            <section><h2>What stood out</h2>${facts([
                r.largest && [t`Largest expense`, html`${money(r.largest.amount, r.largest.currency)}<small>${r.largest.merchant}, ${fullDate(r.largest.date)}</small>`],
                r.mostVisited && [t`Most visited`, html`${r.mostVisited.merchant}<small>${plural(r.mostVisited.count, 'charge')}</small>`],
                r.busiestWeekday && [t`Most spent on`, html`${fromServer(r.busiestWeekday)}s`],
                [t`Days without spending`, html`${r.noSpendDays}<small>counted since ${fullDate(r.firstDay)}</small>`],
                r.longestNoSpendStreak > 1 && [t`Longest quiet stretch`, html`${plural(r.longestNoSpendStreak, 'day')}<small>until ${fullDate(r.longestNoSpendEnd)}</small>`]])}</section>
            <section><h2>Categories</h2><div class="scroll"><table><thead><tr><th scope="col">Category</th><th scope="col">${y}</th>${compared && html`<th scope="col">${y - 1}</th><th scope="col">Change</th>`}</tr></thead>
                <tbody>${r.categories.map(c => html`<tr><th scope="row"><a href="${link('expenses', { category: c.category, currency: r.currency, from: `${y}-01-01`, to: `${y}-12-31` })}">${c.category}</a></th><td>${amount(c.total)}</td>${compared && html`<td>${amount(c.previous)}</td><td>${change(c.total, c.previous)}</td>`}</tr>`)}</tbody></table></div></section>`
            : html`<p class="quiet">Nothing recorded in ${y}.</p>`}`;
}

function cashflow(r) {
    const active = r.months.filter(m => m.income || m.spent), sum = key => active.reduce((total, m) => total + m[key], 0);
    const income = sum('income'), left = income - sum('spent');
    return html`<div class="section-head"><h2>The last twelve months</h2><button type="button" class="button small" data-income>Add income</button></div>
        ${income ? html`<p class="figure">${amount(left)} <span class="unit">${r.currency} ${left < 0 ? t`short` : t`left over`}</span></p>
            <p class="lead">${amount(income)} came in and ${amount(sum('spent'))} went out${left > 0 && t`. You kept ${rounded(left / income * 100)}%`}.</p>`
            : html`<p class="lead">Add what you earn and this page shows what is left each month.</p>`}
        ${active.length > 0 && html`<figure class="chart-block"><figcaption class="legend"><span><i class="key income"></i>In</span><span><i class="key now"></i>Out</span></figcaption><div class="chart" id="flow-chart"></div>
            ${tableView([t`Month`, t`In`, t`Out`, t`Left`], r.months.map(m => [`${shortMonth(m.month)} ${m.month.slice(0, 4)}`, amount(m.income), amount(m.spent), amount(m.net)]))}</figure>`}
        <section><h2>Income entries</h2>${r.incomes.length ? html`<ul class="entries">${r.incomes.slice(0, 100).map(i => html`<li class="entry"><button type="button" class="entry-main" data-income-id="${i.id}"><time datetime="${i.date}">${shortDate(i.date)}</time><span class="entry-name"><strong>${i.source}</strong><small>${i.note}</small></span>${money(i.amount, i.currency)}</button></li>`)}</ul>`
            : html`<p class="quiet">None yet.</p>`}</section>`;
}

const merchantRows = (items, needle) => items.filter(m => m.merchant.toLowerCase().includes(needle)).slice(0, 200)
    .map(m => html`<tr><th scope="row"><a href="${link('merchant', { name: m.merchant })}">${m.merchant}</a><small>${m.category}</small></th><td>${m.count}</td><td>${amount(m.average)}</td><td>${amount(m.total)}</td></tr>`);

const merchants = ({ merchants: items }) => items.length ? html`<label class="search-field">Find a merchant<input type="search" id="merchant-search" autocomplete="off"></label>
    <div class="scroll"><table><thead><tr><th scope="col">Merchant</th><th scope="col">Charges</th><th scope="col">Average</th><th scope="col">Total</th></tr></thead><tbody id="merchant-rows">${merchantRows(items, '')}</tbody></table></div>`
    : html`<p class="quiet">No merchants in this currency yet.</p>`;

export function view(data, params) {
    const tab = tabOf(params);
    const currency = data.currency ?? (session.currency || session.me.currency || session.currencies[0]?.currency);
    return html`${pageHead(t`Reports`, currencyPicker(currency))}
        ${tabs('reports', tab, [['month', t`Month`], ['year', t`Year`], ['cashflow', t`Money in and out`], ['merchants', t`Merchants`]])}
        ${{ month, year, cashflow, merchants }[tab](data)}`;
}

export function ready(root, data, params) {
    const tab = tabOf(params);
    if (tab === 'year' && data.count) {
        const day = date => go('expenses', { from: date, to: date, currency: data.currency });
        yearCalendar($('#year-calendar', root), { year: data.year, days: data.days, currency: data.currency, first: data.firstDay, last: data.lastDay, onSelect: day });
        barChart($('#year-months', root), { currency: data.currency, label: t`Spending per month in ${data.year}`, compare: data.previousTotal > 0 ? data.year - 1 : '',
            items: data.months.map(m => ({ label: shortMonth(m.month), name: capital(monthYear(m.month)), value: m.total, before: m.previous, month: m.month })),
            onSelect: item => go('reports', { tab: 'month', month: item.month }) });
    }
    if (tab === 'cashflow') {
        if ($('#flow-chart', root)) flowChart($('#flow-chart', root), { months: data.months, currency: data.currency });
        $('[data-income]', root).addEventListener('click', () => incomeDialog());
        root.addEventListener('click', event => {
            const id = event.target.closest('[data-income-id]')?.dataset.incomeId;
            if (id) incomeDialog(data.incomes.find(i => String(i.id) === id));
        });
    }
    $('#merchant-search', root)?.addEventListener('input', event => {
        const rows = merchantRows(data.merchants, event.target.value.trim().toLowerCase());
        fill($('#merchant-rows', root), rows.length ? html`${rows}` : html`<tr><td colspan="4">No merchant with this name.</td></tr>`);
    });
}
