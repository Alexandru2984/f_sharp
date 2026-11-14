'use strict';

// Product views share the same authenticated API and never persist financial data in the browser.
const localDate = date => `${date.getFullYear()}-${String(date.getMonth()+1).padStart(2,'0')}-${String(date.getDate()).padStart(2,'0')}`;
const localDateTime = () => `${localDate(new Date())}T${String(new Date().getHours()).padStart(2,'0')}:${String(new Date().getMinutes()).padStart(2,'0')}`;
const cleanState = structuredClone(app.state);

Object.assign(app, {
    resetPrivateState() {
        this.pageAbort?.abort();
        this.clearCsvDraft?.();
        this.destroyCharts();
        this.state = structuredClone(cleanState);
    },

    currencyOptions(selected = '', all = false) {
        const values = [...new Set([...this.state.currencies.map(c => c.currency), 'USD', 'EUR', 'RON', 'GBP', selected].filter(Boolean))];
        return `${all ? '<option value="">All currencies</option>' : ''}${values.map(value => `<option value="${escapeHTML(value)}" ${selected === value ? 'selected' : ''}>${escapeHTML(value)}</option>`).join('')}`;
    },

    currencyControl(selected) {
        return `<label class="currency-control">Currency <select data-select="currency" aria-label="Display currency">${this.currencyOptions(selected)}</select></label>`;
    },

    renderInsightsPage(el) {
        const i = this.state.insights;
        const largest = i.largestExpense;
        el.innerHTML = `
            <div class="page-heading"><div><p class="eyebrow">Your money, in focus</p><h1>Spending insights</h1><p class="muted">A clearer view of ${escapeHTML(i.month)}, one currency at a time.</p></div>${this.currencyControl(i.currency)}</div>
            <div class="grid-3 metric-grid">
                <div class="card metric"><h3>Month-end estimate</h3><div class="value">${fmtMoney(i.projectedTotal)} <span class="unit">${escapeHTML(i.currency)}</span></div><p class="muted">Based on ${i.daysElapsed} calendar days</p></div>
                <div class="card metric"><h3>Daily average</h3><div class="value">${fmtMoney(i.dailyAverage)}</div><p class="muted">${fmtMoney(i.spentToDate)} spent so far</p></div>
                <div class="card metric"><h3>Same period last month</h3><div class="value">${i.changePercent === null ? '—' : (i.changePercent > 0 ? '+' : '') + i.changePercent + '%'}</div><p class="muted">Previous: ${fmtMoney(i.previousSamePeriod)} ${escapeHTML(i.currency)}</p></div>
                <div class="card metric"><h3>No-spend days</h3><div class="value">${i.noSpendingDays}<span class="unit"> / ${i.daysElapsed}</span></div><p class="muted">${i.daysRemaining} days left this month</p></div>
            </div>
            <div class="two-col insights-columns">
                <section class="card"><h2>Plan the rest of your month</h2><p class="muted">Try a monthly spending target and see the daily allowance for the days still ahead.</p>
                    <label for="spending-target">Monthly target (${escapeHTML(i.currency)})</label>
                    <input id="spending-target" type="number" min="0" max="99999999" step="10" value="${Math.ceil(i.projectedTotal || 1000)}" data-input="spending-target">
                    <div id="target-result" class="target-result" aria-live="polite"></div>
                    <p class="fine-print">Daily-pace estimate = spending through today ÷ elapsed calendar days × days in this month. The month-end estimate also respects imported payments scheduled through month-end. Future-dated expense entries are excluded. This is a planning aid based on your recorded data.</p>
                </section>
                <section class="card"><h2>Worth a closer look</h2>
                    ${largest ? `<p class="insight-highlight">${escapeHTML(largest.merchant)}</p><p>${fmtMoney(largest.amount)} ${escapeHTML(largest.currency)} · ${escapeHTML(largest.category)}</p><p class="muted">Largest recorded expense this month, on ${new Date(largest.date).toLocaleDateString()}.</p>` : '<p class="muted">Add your first expense this month to start seeing patterns here.</p>'}
                    <div class="section-actions"><button class="btn btn-outline" data-page="expenses">Explore expenses</button><button class="btn" data-page="import">Add expense</button></div>
                </section>
            </div>
            <section class="card daily-card"><div class="flex-between"><h2>Daily spending</h2><span class="muted">${escapeHTML(i.currency)} · through today</span></div><div class="daily-chart"><canvas id="dailyChart" role="img" aria-label="Daily expenses for the current month"></canvas></div>
                <details><summary>View chart data</summary><div class="table-container"><table><thead><tr><th>Day</th><th>Spent</th><th>Running total</th></tr></thead><tbody>${i.daily.map(d => `<tr><td>${d.day}</td><td>${fmtMoney(d.amount)}</td><td>${fmtMoney(d.cumulative)}</td></tr>`).join('')}</tbody></table></div></details>
            </section>
            <section class="card"><h2>Spending by weekday</h2><p class="muted">Totals for the current month through today.</p><div class="weekday-grid">${i.byWeekday.map(d => `<div><span>${escapeHTML(d.day.slice(0,3))}</span><strong>${fmtMoney(d.total)}</strong><small>${d.count} entries</small></div>`).join('')}</div></section>`;
        this.updateSpendingTarget(el.querySelector('#spending-target').value);
        const color = getComputedStyle(document.documentElement).getPropertyValue('--text-secondary');
        this.charts.push(new Chart(document.getElementById('dailyChart'), {
            type: 'bar', data: { labels: i.daily.map(d => d.day), datasets: [{ label: `Spent (${i.currency})`, data: i.daily.map(d => d.amount), backgroundColor: '#a78bfa', borderRadius: 4 }] },
            options: { responsive: true, maintainAspectRatio: false, plugins: { legend: { display: false } }, scales: { x: { ticks: { color } }, y: { beginAtZero: true, ticks: { color } } } }
        }));
    },

    updateSpendingTarget(value) {
        const i = this.state.insights;
        const result = document.getElementById('target-result');
        if (!result || !i) return;
        const target = Number(value);
        if (!Number.isFinite(target) || target < 0 || target > 99999999) { result.textContent = 'Enter a target between 0 and 99,999,999.'; return; }
        const remaining = target - i.spentToDate;
        const planned = Number(i.plannedRemainingThisMonth || 0);
        const flexible = remaining - planned;
        if (remaining < 0) result.textContent = `Already ${fmtMoney(-remaining)} ${i.currency} above this target in recorded spending.`;
        else if (flexible < 0) result.textContent = `Recorded spending and scheduled payments exceed this target by ${fmtMoney(-flexible)} ${i.currency}.`;
        else if (i.daysRemaining === 0) result.textContent = `Last day of this month: ${fmtMoney(flexible)} ${i.currency} unallocated after scheduled payments.`;
        else result.textContent = `${fmtMoney(flexible / i.daysRemaining)} ${i.currency} per remaining day · ${fmtMoney(flexible)} unallocated${planned > 0 ? ` after reserving ${fmtMoney(planned)} for scheduled payments` : ' in your target'}.`;

    },

    renderSubscriptionsPage(el) {
        const i = this.state.insights;
        el.innerHTML = `<div class="page-heading"><div><p class="eyebrow">Keep commitments visible</p><h1>Recurring payments</h1><p class="muted">Stable charges across at least three months. Recently active patterns only.</p></div>${this.currencyControl(i.currency)}</div>
            <div class="grid-3"><div class="card metric"><h3>Monthly estimate</h3><div class="value">${fmtMoney(i.recurringMonthly)} <span class="unit">${escapeHTML(i.currency)}</span></div></div><div class="card metric"><h3>Annualized estimate</h3><div class="value">${fmtMoney(i.recurringAnnual)}</div><p class="muted">Monthly estimate × 12</p></div><div class="card metric"><h3>Active patterns</h3><div class="value">${i.upcoming.length}</div><p class="muted">Seen within the last two months</p></div></div>
            <div class="subscription-grid">${i.upcoming.map(r => {
                const overdue = new Date(r.nextExpectedDate).getTime() < new Date(localDate(new Date())).getTime();
                return `<article class="card subscription-card"><div class="flex-between"><span class="merchant-avatar" aria-hidden="true">${escapeHTML(r.merchant.slice(0,1))}</span><span class="badge ${overdue ? 'medium' : 'low'}">${overdue ? 'Check payment' : 'Estimated'}</span></div><h2>${escapeHTML(r.merchant)}</h2><p class="muted">${escapeHTML(r.category)} · ${r.monthsActive} months of history</p><p class="subscription-amount">${fmtMoney(r.averageAmount)} <span class="unit">${escapeHTML(r.currency)} / month</span></p><p>Next expected: <strong>${new Date(r.nextExpectedDate).toLocaleDateString()}</strong></p><p class="fine-print">Last recorded ${new Date(r.lastDate).toLocaleDateString()}. Dates and amounts are estimates from your entries.</p><button class="btn btn-outline" data-action="merchant-expenses" data-merchant="${escapeHTML(r.merchant)}" data-currency="${escapeHTML(r.currency)}">View charges</button></article>`;
            }).join('') || '<div class="card empty-state"><h2>No recurring patterns yet</h2><p>Record stable charges from the same merchant in three different months. Your rent, subscriptions and utilities will appear here.</p><button class="btn" data-page="import">Add expenses</button></div>'}</div>`;
    },

    filterParams() {
        return new URLSearchParams(Object.entries(this.state.filters).filter(([,value]) => value !== ''));
    },

    renderExpensesPage(el) {
        const { expensePage: p, categories, filters: f } = this.state;
        const pages = Math.max(1, Math.ceil(p.total / p.pageSize));
        el.innerHTML = `<div class="page-heading"><div><p class="eyebrow">Every transaction, in one place</p><h1>Expenses <span class="count-pill">${p.total}</span></h1><p class="muted">Search, compare and keep your records in shape.</p></div><div class="section-actions"><a class="btn btn-outline" href="/api/expenses/export?${escapeHTML(this.filterParams().toString())}">Export filtered CSV</a><button class="btn" data-page="import">+ Add expense</button></div></div>
            <form class="card expense-filters" data-form="expense-filters"><div class="filter-grid">
                <label class="search-field">Search<input name="search" type="search" maxlength="200" placeholder="Merchant or description" value="${escapeHTML(f.search)}"></label>
                <label>Category<select name="category"><option value="">All categories</option>${categories.map(c => `<option value="${escapeHTML(c.category)}" ${c.category===f.category?'selected':''}>${escapeHTML(c.category)}</option>`).join('')}</select></label>
                <label>Currency<select name="currency">${this.currencyOptions(f.currency,true)}</select></label>
                <label>From<input type="date" name="from" value="${escapeHTML(f.from)}" min="1900-01-01" max="2100-12-31"></label>
                <label>Through<input type="date" name="to" value="${escapeHTML(f.to)}" min="1900-01-01" max="2100-12-31"></label>
                <label>Min amount<input type="number" step="0.01" name="minAmount" min="0" max="100000000" value="${escapeHTML(f.minAmount)}"></label>
                <label>Max amount<input type="number" step="0.01" name="maxAmount" min="0" max="100000000" value="${escapeHTML(f.maxAmount)}"></label>
                <label>Sort<select name="sort">${[['newest','Newest first'],['oldest','Oldest first'],['amount-desc','Amount: high to low'],['amount-asc','Amount: low to high']].map(([value,label]) => `<option value="${value}" ${f.sort===value?'selected':''}>${label}</option>`).join('')}</select></label>
            </div><div class="filter-actions"><div class="section-actions"><button type="submit" class="btn">Apply filters</button><button type="button" class="btn btn-outline" data-action="clear-filters">Reset</button></div><div class="section-actions"><button type="button" class="chip" data-action="period-month">This month</button><button type="button" class="chip" data-action="period-last30">Last 30 days</button><button type="button" class="chip" data-action="period-year">This year</button></div></div><p class="fine-print">Amounts are sorted numerically within the selected currency. Choose a currency before comparing values.</p></form>
            <div class="table-container"><table class="expense-table"><thead><tr><th>Date</th><th>Merchant</th><th>Category</th><th>Description</th><th>Amount</th><th>Actions</th></tr></thead><tbody>${p.items.map(e => `<tr><td>${new Date(e.date).toLocaleDateString()}</td><td><strong>${escapeHTML(e.merchant)}</strong></td><td><span class="category-tag">${escapeHTML(e.category)}</span></td><td class="description-cell">${escapeHTML(e.description)||'—'}</td><td class="money-cell">${fmtMoney(e.amount)} <span class="unit">${escapeHTML(e.currency)}</span></td><td><div class="row-actions"><button class="btn btn-small btn-outline" data-action="edit-expense" data-id="${e.id}">Edit</button><button class="btn btn-small btn-outline" data-action="copy-expense" data-id="${e.id}">Copy</button><button class="btn btn-small btn-danger" data-action="delete-expense" data-id="${e.id}">Delete</button></div></td></tr>`).join('') || '<tr><td colspan="6" class="empty-state">No expenses match these filters. Adjust your search or add an expense.</td></tr>'}</tbody></table></div>
            <div class="pagination"><button class="btn btn-outline" data-action="prev-page" ${p.page<=1?'disabled':''}>← Previous</button><span>Page ${p.page} of ${pages}</span><button class="btn btn-outline" data-action="next-page" ${p.page>=pages?'disabled':''}>Next →</button></div>`;
    },

    renderBudgetsPage(el) {
        const { budgets, categories } = this.state;
        const currency = this.state.currency || budgets[0]?.currency || this.state.currencies[0]?.currency || 'USD';
        el.innerHTML = `<div class="page-heading"><div><p class="eyebrow">Give every category a purpose</p><h1>Monthly budgets</h1><p class="muted">Limits repeat each month and stay separate by currency.</p></div>${this.currencyControl(currency)}</div>
            <div class="two-col budget-layout"><section class="card"><h2>Create or update a budget</h2><form data-form="budget"><div class="form-group"><label>Category<input name="category" list="budget-categories" required maxlength="100" placeholder="e.g. Groceries"></label><datalist id="budget-categories">${categories.map(c=>`<option value="${escapeHTML(c.category)}">`).join('')}</datalist></div><div class="form-group"><label>Currency<select name="currency">${this.currencyOptions(currency)}</select></label></div><div class="form-group"><label>Monthly limit<input type="number" name="limit" min="0.01" max="99999999.99" step="0.01" required></label></div><button type="submit" class="btn">Save budget</button></form></section>
            <section><h2>Your limits · ${escapeHTML(currency)}</h2><div class="budget-list">${budgets.map(b => `<article class="card"><div class="flex-between"><h3>${escapeHTML(b.category)}</h3><span class="badge ${b.percentage>=100?'high':b.percentage>=90?'medium':'low'}">${b.percentage}% used</span></div><p class="budget-amount">${fmtMoney(b.spent)} <span class="muted">/ ${fmtMoney(b.limit)} ${escapeHTML(b.currency)}</span></p><div class="progress-container" role="progressbar" aria-label="${escapeHTML(b.category)} budget used" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${Math.min(100,b.percentage)}"><div class="progress-bar ${b.percentage>=100?'over':''}" style="width:${Math.min(100,b.percentage)}%"></div></div><p class="muted">${b.limit>=b.spent?`${fmtMoney(b.limit-b.spent)} remaining`:`${fmtMoney(b.spent-b.limit)} over limit`}</p><button class="btn btn-small btn-danger" data-action="delete-budget" data-category="${escapeHTML(b.category)}" data-currency="${escapeHTML(b.currency)}">Remove</button></article>`).join('') || '<div class="card empty-state"><h3>Start with one category</h3><p>A limit for groceries or transport is a good place to begin. You can create a category before recording an expense.</p></div>'}</div></section></div>`;
    },

    applyPeriod(period) {
        const now = new Date();
        const first = period === 'month' ? new Date(now.getFullYear(),now.getMonth(),1) : period === 'year' ? new Date(now.getFullYear(),0,1) : new Date(now.getFullYear(),now.getMonth(),now.getDate()-29);
        Object.assign(this.state.filters, { from: localDate(first), to: localDate(now) });
        this.state.expensePage.page = 1;
        this.showPage('expenses');
    },

    copyExpense(id) {
        this.openEditModal(id);
        const form = document.querySelector('#modal form');
        if (!form) return;
        form.dataset.form = 'manual-expense';
        delete form.dataset.id;
        form.date.value = localDateTime();
        document.querySelector('#modal h3').textContent = 'Copy expense';
    },

    async revokeSessions() {
        if (!confirm('Sign out all devices, including this one?')) return;
        await this.guard(async () => {
            await this.fetchAPI('/api/account/revoke-sessions', { method: 'POST' });
            this.resetPrivateState();
            this.showPage('login');
            this.toast('All devices signed out.');
        });
    },

    downloadTemplate() {
        const data = 'Date,Amount,Currency,Category,Merchant,Description\r\n' + `${localDate(new Date())}T12:00:00,12.50,USD,Groceries,Sample shop,Replace this example\r\n`;
        const url = URL.createObjectURL(new Blob([data], { type: 'text/csv;charset=utf-8' }));
        const anchor = document.createElement('a'); anchor.href=url; anchor.download='expenses-template.csv'; anchor.click();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    }
});

document.addEventListener('input', event => {
    if (event.target.matches('[data-input="spending-target"]')) app.updateSpendingTarget(event.target.value);
});
document.addEventListener('click', event => {
    const link = event.target.closest('[data-action="merchant-expenses"]');
    if (!link) return;
    app.state.filters = { ...structuredClone(cleanState.filters), search: link.dataset.merchant, currency: link.dataset.currency };
    app.state.expensePage.page = 1;
    app.showPage('expenses');
});
