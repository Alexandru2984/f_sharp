'use strict';

const escapeHTML = str => (str === null || str === undefined) ? '' : String(str).replace(/[&<>'"]/g, tag => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', "'": '&#39;', '"': '&quot;'
}[tag]));

const fmtMoney = v => Number(v).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });

const RULE_LABELS = {
    CAT_OUTLIER: 'Category outlier',
    MERCHANT_SPIKE: 'Merchant spike',
    CAT_CHANGE: 'Category change',
    DUPLICATE: 'Duplicate charge',
    SUB_HIKE: 'Subscription hike',
    NIGHT: 'Night spending',
    LEGACY: 'Legacy'
};

const app = {
    state: {
        stats: null,
        anomalies: [],
        expensePage: { items: [], total: 0, page: 1, pageSize: 10 },
        categories: [],
        trends: [],
        budgets: [],
        recurring: [],
        currencies: [],
        currency: '',
        report: null,
        reportMonth: new Date().toISOString().slice(0, 7),
        filters: { search: '', category: '', from: '', to: '', currency: '', minAmount: '', maxAmount: '', sort: 'newest' },
        insights: null,
        integrationView: null,
        anomalySeverity: '',
        isRegistering: false,
        username: null
    },
    charts: [],

    // ---- infrastructure ----

    toast(message, type = 'success') {
        const container = document.getElementById('toast-container');
        const el = document.createElement('div');
        el.className = `toast ${type}`;
        el.textContent = message;
        container.appendChild(el);
        setTimeout(() => el.classList.add('visible'), 10);
        setTimeout(() => { el.classList.remove('visible'); setTimeout(() => el.remove(), 300); }, 3500);
    },

    async fetchAPI(url, options = {}) {
        const isRead = !options.method || options.method === 'GET';
        const res = await fetch(url, { credentials: 'same-origin', cache: 'no-store', ...(isRead ? { signal: this.pageAbort?.signal } : {}), ...options });
        if (res.status === 401 && url !== '/api/login') {
            this.resetPrivateState?.();
            this.showPage('login');
            throw new Error('Unauthorized');
        }
        if (!res.ok) {
            let message = `Request failed (${res.status})`;
            try {
                const body = await res.json();
                if (body.error) message = body.error;
                else if (body.errors) message = body.errors.join(' ');
            } catch { /* non-JSON body */ }
            throw new Error(message);
        }
        return res.json();
    },

    async guard(fn) {
        try {
            return await fn();
        } catch (e) {
            if (e.message !== 'Unauthorized' && e.name !== 'AbortError') this.toast(e.message, 'error');
        }
    },

    openModal(html) {
        document.getElementById('modal').innerHTML = html;
        document.getElementById('modal-backdrop').classList.remove('hidden');
    },

    closeModal() {
        document.getElementById('modal-backdrop').classList.add('hidden');
        document.getElementById('modal').innerHTML = '';
    },

    destroyCharts() {
        this.charts.forEach(c => c.destroy());
        this.charts = [];
    },

    setNavVisible(visible) {
        document.querySelector('.links').hidden = !visible;
        const menu = document.getElementById('menu-toggle');
        if (menu) menu.hidden = !visible;
    },

    setActiveNav(page) {
        document.querySelectorAll('.links a[data-page]').forEach(a => {
            a.classList.toggle('active', a.dataset.page === page);
        });
    },

    // ---- init & routing ----

    async init() {
        try {
            const me = await this.fetchAPI('/api/me');
            this.state.username = me.username;
            const target = location.hash.slice(1);
            this.showPage(['dashboard','expenses','import','reports','budgets','insights','subscriptions','integrations','account'].includes(target) ? target : 'dashboard');
        } catch {
            this.showPage('login');
        }
    },

    async showPage(page) {
        const content = document.getElementById('app-content');
        if (!['dashboard','expenses','import','reports','budgets','insights','subscriptions','integrations','account','login'].includes(page)) page = 'dashboard';
        this.pageAbort?.abort();
        this.pageAbort = new AbortController();
        const navigationId = this.navigationId = (this.navigationId || 0) + 1;
        if (page !== 'login' && location.hash !== '#' + page) history.pushState(null, '', '#' + page);
        this.currentPage = page;
        document.querySelector('.navbar').classList.remove('menu-open');
        document.getElementById('menu-toggle')?.setAttribute('aria-expanded', 'false');
        this.destroyCharts();
        this.closeModal();
        content.setAttribute('aria-busy', 'true');
        content.innerHTML = '<div class="loading-state" role="status">Loading your workspace…</div>';
        this.setNavVisible(page !== 'login');
        this.setActiveNav(page);
        const titles = {
            dashboard: 'Dashboard', expenses: 'Expenses', import: 'Add Data',
            budgets: 'Budgets', reports: 'Reports', insights: 'Insights', subscriptions: 'Subscriptions', integrations: 'Integrations', account: 'Account', login: 'Sign In'
        };
        document.title = `${titles[page] || 'App'} · Finance Anomaly Detector`;

        try {
            if (page === 'dashboard') {
                await this.loadDashboardData();
                if (navigationId !== this.navigationId) return;
                this.renderDashboard(content);
            } else if (page === 'expenses') {
                await this.loadExpenses();
                if (navigationId !== this.navigationId) return;
                this.renderExpensesPage(content);
            } else if (page === 'import') {
                this.renderImportPage(content);
            } else if (page === 'budgets') {
                const [budgets, categories, currencies] = await Promise.all([
                    this.fetchAPI('/api/budgets' + this.currencyQS()), this.fetchAPI('/api/categories' + this.currencyQS()), this.fetchAPI('/api/currencies')
                ]);
                if (navigationId !== this.navigationId) return;
                Object.assign(this.state, { budgets, categories, currencies });
                this.renderBudgetsPage(content);
            } else if (page === 'insights' || page === 'subscriptions') {
                const [insights, currencies] = await Promise.all([this.fetchAPI('/api/insights' + this.currencyQS()), this.fetchAPI('/api/currencies')]);
                if (navigationId !== this.navigationId) return;
                Object.assign(this.state, { insights, currencies });
                if (page === 'insights') this.renderInsightsPage(content);
                else this.renderSubscriptionsPage(content);
            } else if (page === 'reports') {
                await this.loadReport();
                if (navigationId !== this.navigationId) return;
                this.renderReportsPage(content);
            } else if (page === 'integrations') {
                const [integrationView, currencies] = await Promise.all([this.fetchAPI('/api/integrations/csharp' + this.currencyQS()),this.fetchAPI('/api/currencies')]);
                if (navigationId !== this.navigationId) return;
                Object.assign(this.state,{ integrationView, currencies });
                this.renderIntegrationsPage(content);
            } else if (page === 'account') {
                this.renderAccountPage(content);
            } else if (page === 'login') {
                this.renderLoginPage(content);
            }
            if (navigationId === this.navigationId) this.enhancePage?.();
        } catch (e) {
            if (navigationId !== this.navigationId || e.name === 'AbortError') return;
            if (e.message !== 'Unauthorized') {
                content.innerHTML = `<p style="color:var(--error-color)">Failed to load page: ${escapeHTML(e.message)}</p>`;
            }
        } finally {
            if (navigationId === this.navigationId) content.setAttribute('aria-busy', 'false');
        }
    },

    // ---- data loading ----

    currencyQS(prefix = '?') {
        return this.state.currency ? `${prefix}currency=${encodeURIComponent(this.state.currency)}` : '';
    },

    async loadDashboardData() {
        const cur = this.currencyQS();
        const [stats, anomalies, expensePage, categories, trends, budgets, currencies, integrationView] = await Promise.all([
            this.fetchAPI('/api/stats' + cur),
            this.fetchAPI('/api/anomalies'),
            this.fetchAPI('/api/expenses?page=1&pageSize=10'),
            this.fetchAPI('/api/categories' + cur),
            this.fetchAPI('/api/trends' + cur),
            this.fetchAPI('/api/budgets' + cur),
            this.fetchAPI('/api/currencies'),
            this.fetchAPI('/api/integrations/csharp' + cur)
        ]);
        Object.assign(this.state, { stats, anomalies, expensePage, categories, trends, budgets, currencies, integrationView });
    },

    async loadExpenses() {
        const f = this.state.filters;
        const params = new URLSearchParams({ page: this.state.expensePage.page, pageSize: 20 });
        if (f.search) params.set('search', f.search);
        if (f.category) params.set('category', f.category);
        if (f.from) params.set('from', f.from);
        if (f.to) params.set('to', f.to);
        for (const key of ['currency','minAmount','maxAmount','sort']) if (f[key]) params.set(key, f[key]);
        const [expensePage, categories] = await Promise.all([
            this.fetchAPI('/api/expenses?' + params.toString()),
            this.fetchAPI('/api/categories')
        ]);
        this.state.expensePage = expensePage;
        this.state.categories = categories;
    },

    async loadReport() {
        const [report, recurring, currencies] = await Promise.all([
            this.fetchAPI('/api/reports/monthly?month=' + encodeURIComponent(this.state.reportMonth) + this.currencyQS('&')),
            this.fetchAPI('/api/recurring'),
            this.fetchAPI('/api/currencies')
        ]);
        this.state.report = report;
        this.state.recurring = recurring;
        this.state.currencies = currencies;
    },

    // ---- actions ----

    async loadDemoData() {
        await this.guard(async () => {
            const res = await this.fetchAPI('/api/demo-data', { method: 'POST' });
            this.toast(`Loaded ${res.expenses} expenses, ${res.budgets} budgets — ${res.anomalies} anomalies detected.`);
            await this.showPage('dashboard');
        });
    },

    async runAnomalyEngine() {
        await this.guard(async () => {
            const res = await this.fetchAPI('/api/anomalies/run', { method: 'POST' });
            this.toast(res.message);
            await this.showPage('dashboard');
        });
    },

    async resolveAnomaly(id) {
        await this.guard(async () => {
            await this.fetchAPI(`/api/anomalies/${id}/resolve`, { method: 'PATCH' });
            this.toast('Anomaly dismissed.');
            await this.showPage('dashboard');
        });
    },

    async deleteExpense(id) {
        if (!confirm('Delete this expense? Linked anomalies are removed too.')) return;
        await this.guard(async () => {
            await this.fetchAPI(`/api/expenses/${id}`, { method: 'DELETE' });
            this.toast('Expense deleted.');
            await this.showPage('expenses');
        });
    },

    async deleteBudget(category, currency) {
        if (!confirm(`Remove the budget for "${category}"?`)) return;
        await this.guard(async () => {
            await this.fetchAPI(`/api/budgets/${encodeURIComponent(category)}?currency=${encodeURIComponent(currency)}`, { method: 'DELETE' });
            this.toast('Budget removed.');
            await this.showPage('budgets');
        });
    },

    openEditModal(id) {
        const e = this.state.expensePage.items.find(x => x.id === id);
        if (!e) return;
        this.openModal(`
            <h3>Edit Expense</h3>
            <form data-form="edit-expense" data-id="${e.id}">
                <div class="form-group"><label>Amount</label><input type="number" step="0.01" name="amount" value="${e.amount}" required></div>
                <div class="form-group"><label>Currency</label><input type="text" name="currency" value="${escapeHTML(e.currency)}" required></div>
                <div class="form-group"><label>Category</label><input type="text" name="category" value="${escapeHTML(e.category)}" required></div>
                <div class="form-group"><label>Merchant</label><input type="text" name="merchant" value="${escapeHTML(e.merchant)}" required></div>
                <div class="form-group"><label>Description</label><input type="text" name="description" value="${escapeHTML(e.description)}"></div>
                <div class="form-group"><label>Date</label><input type="datetime-local" name="date" value="${e.date.slice(0, 16)}" required></div>
                <div style="display:flex; gap:1rem;">
                    <button type="submit" class="btn">Save</button>
                    <button type="button" class="btn btn-outline" data-action="close-modal">Cancel</button>
                </div>
            </form>
        `);
    },

    async submitEditExpense(form) {
        const id = form.dataset.id;
        const data = {
            amount: parseFloat(form.amount.value),
            currency: form.currency.value,
            category: form.category.value,
            merchant: form.merchant.value,
            description: form.description.value,
            date: form.date.value
        };
        await this.guard(async () => {
            await this.fetchAPI(`/api/expenses/${id}`, {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(data)
            });
            this.toast('Expense updated.');
            this.closeModal();
            await this.showPage('expenses');
        });
    },

    async submitManual(form) {
        const data = {
            amount: parseFloat(form.amount.value),
            currency: form.currency.value,
            category: form.category.value,
            merchant: form.merchant.value,
            description: form.description.value,
            date: form.date.value
        };
        await this.guard(async () => {
            await this.fetchAPI('/api/expenses', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(data)
            });
            this.toast('Expense saved.');
            if (!document.getElementById('modal-backdrop').classList.contains('hidden')) { this.closeModal(); await this.showPage('expenses'); }
            else { form.reset(); this.enhancePage?.(); }
        });
    },

    async submitCsv(form) {
        const file = form.querySelector('input[type=file]').files[0];
        if (!file) return;
        if (file.size > 5 * 1024 * 1024) { this.toast('File exceeds the 5 MB limit.', 'error'); return; }
        const formData = new FormData();
        formData.append('file', file);
        const resultEl = document.getElementById('csvResult');
        try {
            const res = await this.fetchAPI('/api/expenses/import-csv', { method: 'POST', body: formData });
            resultEl.innerHTML = `
                <p style="color:var(--success-color)">Imported: ${res.importedRows}</p>
                <p style="color:var(--error-color)">Skipped: ${res.skippedRows}</p>
                ${res.validationErrors.slice(0, 5).map(e => `<p style="color:var(--text-secondary); font-size:0.8rem;">${escapeHTML(e)}</p>`).join('')}
            `;
        } catch (err) {
            resultEl.textContent = 'Import failed: ' + err.message;
        }
    },

    async saveBudget(form) {
        const data = {
            userId: 0,
            category: form.category.value,
            limitAmount: parseFloat(form.limit.value),
            currency: form.currency.value
        };
        await this.guard(async () => {
            await this.fetchAPI('/api/budgets', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(data)
            });
            this.toast('Budget saved.');
            await this.showPage('budgets');
        });
    },

    async submitPasswordChange(form) {
        if (form.newPassword.value !== form.confirmPassword.value) {
            this.toast('New passwords do not match.', 'error');
            return;
        }
        await this.guard(async () => {
            await this.fetchAPI('/api/account/change-password', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ oldPassword: form.oldPassword.value, newPassword: form.newPassword.value })
            });
            this.toast('Password changed.');
            form.reset();
        });
    },

    async submitLogin(form) {
        try {
            const res = await fetch('/api/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ username: form.username.value, password: form.password.value })
            });
            if (!res.ok) throw new Error(res.status === 429 ? 'Too many attempts; wait a minute.' : 'Invalid credentials.');
            await this.init();
        } catch (err) {
            this.toast('Login failed. ' + err.message, 'error');
        }
    },

    async submitRegister(form) {
        try {
            const res = await fetch('/api/register', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ username: form.username.value, password: form.password.value })
            });
            if (!res.ok) {
                const body = await res.json().catch(() => ({}));
                throw new Error(body.error || (body.errors || []).join(' ') || 'Registration failed.');
            }
            this.state.isRegistering = false;
            await this.init();
        } catch (err) {
            this.toast(err.message, 'error');
        }
    },

    async logout() {
        await this.guard(async () => {
            await this.fetchAPI('/api/logout', { method: 'POST' });
            this.resetPrivateState();
            history.replaceState(null, '', location.pathname);
            this.showPage('login');
        });
    },

    // ---- rendering ----

    renderDashboard(el) {
        const { stats, anomalies: allAnomalies, expensePage, categories, trends, budgets } = this.state;
        const anomalies = allAnomalies.filter(a => !this.state.anomalySeverity || a.severity.toLowerCase() === this.state.anomalySeverity);

        if (expensePage.total === 0) {
            el.innerHTML = `
                <div style="display:flex; justify-content:center; margin-top:3rem;">
                    <div class="card" style="max-width:560px; text-align:center; padding:2.5rem;">
                        <h2 style="color:var(--primary-color); margin-bottom:1rem;">Welcome 👋</h2>
                        <p style="color:var(--text-secondary); margin-bottom:1.5rem;">
                            Your account is empty. Load a realistic sample dataset — five months of
                            spending with subscriptions, a duplicate charge, a night purchase and a
                            price hike for the anomaly engine to find — or start adding your own data.
                        </p>
                        <div style="display:flex; gap:1rem; justify-content:center;">
                            <button class="btn" data-action="load-demo">Load demo data</button>
                            <button class="btn btn-outline" data-page="import">Add my own</button>
                        </div>
                    </div>
                </div>
            `;
            return;
        }

        const currencySelector = this.state.currencies.length > 1 ? `
            <select data-select="currency" title="Currency">
                ${this.state.currencies.map(c => `<option value="${escapeHTML(c.currency)}" ${c.currency === stats.currency ? 'selected' : ''}>${escapeHTML(c.currency)} (${c.count})</option>`).join('')}
            </select>` : '';

        const overBudget = budgets.filter(b => b.percentage >= 100);
        const nearBudget = budgets.filter(b => b.percentage >= 90 && b.percentage < 100);
        const budgetBanner = overBudget.length > 0
            ? `<div class="banner danger">Over budget: ${overBudget.map(b => `${escapeHTML(b.category)} (${b.percentage}%)`).join(', ')}</div>`
            : nearBudget.length > 0
                ? `<div class="banner warning">Approaching budget limit: ${nearBudget.map(b => `${escapeHTML(b.category)} (${b.percentage}%)`).join(', ')}</div>`
                : '';

        el.innerHTML = `
            <div class="flex-between">
                <div><p class="eyebrow">Your financial pulse</p><h1>Dashboard overview</h1></div>
                <div style="display:flex; gap: 1rem; align-items:center;">
                    ${currencySelector}
                    <button class="btn btn-outline" data-page="budgets">Budgets</button>
                    <button class="btn" data-action="run-engine">Run Engine</button>
                </div>
            </div>

            ${budgetBanner}
            ${this.renderPlanningNotice ? this.renderPlanningNotice() : ''}

            <div class="grid-3">
                <div class="card"><h3>Total Expenses</h3><div class="value">${fmtMoney(stats.totalExpenses)} <span class="unit">${escapeHTML(stats.currency)}</span></div></div>
                <div class="card"><h3>Current Month</h3><div class="value">${fmtMoney(stats.currentMonthSpending)} <span class="unit">${escapeHTML(stats.currency)}</span></div></div>
                <div class="card"><h3>Avg Monthly</h3><div class="value">${fmtMoney(stats.averageMonthlySpending)} <span class="unit">${escapeHTML(stats.currency)}</span></div></div>
                <div class="card"><h3>Anomalies</h3><div class="value">${stats.anomalyCount}</div></div>
                <div class="card"><h3>Highest Risk Category</h3><div class="value">${escapeHTML(stats.highestRiskCategory)}</div></div>
            </div>

            ${budgets.length > 0 ? `
            <h3>Budget Status (Current Month)</h3>
            <div class="grid-3" style="margin-bottom: 2rem;">
                ${budgets.map(b => `
                    <div class="card">
                        <div class="flex-between">
                            <h3 style="margin-bottom:0">${escapeHTML(b.category)}</h3>
                            <span style="font-size:0.8rem; color:var(--text-secondary)">${fmtMoney(b.spent)} / ${fmtMoney(b.limit)}</span>
                        </div>
                        <div class="progress-container">
                            <div class="progress-bar ${b.percentage > 100 ? 'over' : ''}" style="width: ${Math.min(100, b.percentage)}%"></div>
                        </div>
                    </div>
                `).join('')}
            </div>
            ` : ''}

            <div class="grid-3 chart-grid">
                <div class="chart-container"><canvas id="trendChart"></canvas></div>
                <div class="chart-container"><canvas id="catChart"></canvas></div>
            </div>

            <div class="flex-between"><h2>Open anomalies</h2><label class="currency-control">Severity<select data-select="severity" aria-label="Filter anomalies by severity"><option value="">All severities</option>${['critical','high','medium','low'].map(severity => `<option value="${severity}" ${this.state.anomalySeverity===severity?'selected':''}>${severity}</option>`).join('')}</select></label></div>
            <p class="fine-print">Showing the latest ${allAnomalies.length} of ${stats.anomalyCount} open alerts. The severity filter applies to this list.</p>
            <div class="table-container">
                <table>
                    <thead><tr><th>Detected</th><th>Rule</th><th>Score</th><th>Severity</th><th>Reason</th><th>Recommendation</th><th></th></tr></thead>
                    <tbody>
                        ${anomalies.map(a => `
                            <tr>
                                <td>${new Date(a.detectedAt).toLocaleString()}</td>
                                <td><span class="badge rule">${escapeHTML(RULE_LABELS[a.ruleCode] || a.ruleCode)}</span></td>
                                <td>${a.score}</td>
                                <td><span class="badge ${escapeHTML(a.severity.toLowerCase())}">${escapeHTML(a.severity)}</span></td>
                                <td>${escapeHTML(a.reason)}</td>
                                <td>${escapeHTML(a.recommendation)}</td>
                                <td><button class="btn btn-small" data-action="resolve-anomaly" data-id="${a.id}">Dismiss</button></td>
                            </tr>
                        `).join('')}
                        ${anomalies.length === 0 ? '<tr><td colspan="7">No anomalies detected.</td></tr>' : ''}
                    </tbody>
                </table>
            </div>

            <div class="flex-between">
                <h3>Recent Expenses</h3>
                <a href="#" data-page="expenses">View all →</a>
            </div>
            <div class="table-container">
                <table>
                    <thead><tr><th>Date</th><th>Merchant</th><th>Category</th><th>Amount</th><th>Currency</th></tr></thead>
                    <tbody>
                        ${expensePage.items.map(e => `
                            <tr>
                                <td>${new Date(e.date).toLocaleDateString()}</td>
                                <td>${escapeHTML(e.merchant)}</td>
                                <td>${escapeHTML(e.category)}</td>
                                <td>${fmtMoney(e.amount)}</td>
                                <td>${escapeHTML(e.currency)}</td>
                            </tr>
                        `).join('')}
                        ${expensePage.items.length === 0 ? '<tr><td colspan="5">No expenses yet. <a href="#" data-page="import">Add some data</a>.</td></tr>' : ''}
                    </tbody>
                </table>
            </div>
        `;

        this.renderCharts(trends, categories);
    },

    renderCharts(trends, categories) {
        if (trends.length > 0) {
            this.charts.push(new Chart(document.getElementById('trendChart'), {
                type: 'line',
                data: {
                    labels: trends.map(t => t.month),
                    datasets: [{
                        label: 'Monthly Spending',
                        data: trends.map(t => t.total),
                        borderColor: '#bb86fc',
                        tension: 0.1,
                        fill: false
                    }]
                },
                options: { responsive: true, plugins: { title: { display: true, text: 'Spending Trends', color: getComputedStyle(document.documentElement).getPropertyValue('--text-secondary') }, legend: { labels: { color: getComputedStyle(document.documentElement).getPropertyValue('--text-secondary') } } }, scales: { y: { ticks: { color: getComputedStyle(document.documentElement).getPropertyValue('--text-secondary') } }, x: { ticks: { color: getComputedStyle(document.documentElement).getPropertyValue('--text-secondary') } } } }
            }));
        }
        if (categories.length > 0) {
            this.charts.push(new Chart(document.getElementById('catChart'), {
                type: 'doughnut',
                data: {
                    labels: categories.map(c => c.category),
                    datasets: [{
                        data: categories.map(c => c.total),
                        backgroundColor: ['#bb86fc', '#03dac6', '#cf6679', '#f2c94c', '#4a148c', '#3700b3']
                    }]
                },
                options: { responsive: true, plugins: { title: { display: true, text: 'Expenses by Category', color: getComputedStyle(document.documentElement).getPropertyValue('--text-secondary') }, legend: { labels: { color: getComputedStyle(document.documentElement).getPropertyValue('--text-secondary') } } } }
            }));
        }
    },

    renderExpensesPage(el) {
        const { expensePage, categories, filters } = this.state;
        const totalPages = Math.max(1, Math.ceil(expensePage.total / expensePage.pageSize));

        el.innerHTML = `
            <div class="flex-between">
                <h2>Expenses <span style="color:var(--text-secondary); font-size:1rem;">(${expensePage.total} total)</span></h2>
                <a class="btn btn-outline" href="/api/expenses/export">Export CSV</a>
            </div>

            <form class="card filter-bar" data-form="expense-filters">
                <input type="text" name="search" placeholder="Search merchant or description" value="${escapeHTML(filters.search)}">
                <select name="category">
                    <option value="">All categories</option>
                    ${categories.map(c => `<option value="${escapeHTML(c.category)}" ${c.category === filters.category ? 'selected' : ''}>${escapeHTML(c.category)}</option>`).join('')}
                </select>
                <input type="date" name="from" value="${escapeHTML(filters.from)}">
                <input type="date" name="to" value="${escapeHTML(filters.to)}">
                <button type="submit" class="btn">Filter</button>
                <button type="button" class="btn btn-outline" data-action="clear-filters">Clear</button>
            </form>

            <div class="table-container">
                <table>
                    <thead><tr><th>Date</th><th>Merchant</th><th>Category</th><th>Description</th><th>Amount</th><th>Currency</th><th></th></tr></thead>
                    <tbody>
                        ${expensePage.items.map(e => `
                            <tr>
                                <td>${new Date(e.date).toLocaleString()}</td>
                                <td>${escapeHTML(e.merchant)}</td>
                                <td>${escapeHTML(e.category)}</td>
                                <td>${escapeHTML(e.description)}</td>
                                <td>${fmtMoney(e.amount)}</td>
                                <td>${escapeHTML(e.currency)}</td>
                                <td style="white-space:nowrap;">
                                    <button class="btn btn-small btn-outline" data-action="edit-expense" data-id="${e.id}">Edit</button>
                                    <button class="btn btn-small btn-danger" data-action="delete-expense" data-id="${e.id}">Delete</button>
                                </td>
                            </tr>
                        `).join('')}
                        ${expensePage.items.length === 0 ? '<tr><td colspan="7">No expenses match.</td></tr>' : ''}
                    </tbody>
                </table>
            </div>

            <div class="pagination">
                <button class="btn btn-small btn-outline" data-action="prev-page" ${expensePage.page <= 1 ? 'disabled' : ''}>← Prev</button>
                <span>Page ${expensePage.page} / ${totalPages}</span>
                <button class="btn btn-small btn-outline" data-action="next-page" ${expensePage.page >= totalPages ? 'disabled' : ''}>Next →</button>
            </div>
        `;
    },

    renderImportPage(el) {
        el.innerHTML = `
            <h1>Add an expense</h1>
            <div class="two-col">
                <div class="card">
                    <h3 style="margin-bottom:1rem;">Manual Entry</h3>
                    <form data-form="manual-expense">
                        <div class="form-group"><label>Amount</label><input type="number" step="0.01" name="amount" required></div>
                        <div class="form-group"><label>Currency</label><input type="text" name="currency" value="${escapeHTML(this.state.currency || this.state.stats?.currency || 'USD')}" minlength="3" maxlength="3" pattern="[A-Za-z]{3}" required></div>
                        <div class="form-group"><label>Category</label><input type="text" name="category" required></div>
                        <div class="form-group"><label>Merchant</label><input type="text" name="merchant" required></div>
                        <div class="form-group"><label>Description</label><input type="text" name="description"></div>
                        <div class="form-group"><label>Date</label><input type="datetime-local" name="date" required></div>
                        <button type="submit" class="btn">Save Expense</button>
                    </form>
                </div>
                <div class="card">
                    <h3 style="margin-bottom:1rem;">CSV Import</h3>
                    <p style="color:var(--text-secondary); margin-bottom:1rem;">CSV must have headers: Date, Amount, Currency, Category, Merchant, Description. Max 5 MB / 10,000 rows.</p>
                    <form data-form="csv-import">
                        <div class="form-group">
                            <input type="file" name="file" accept=".csv" required>
                        </div>
                        <button type="submit" class="btn">Upload CSV</button>
                        <button type="button" class="btn btn-outline" data-action="download-template">Download template</button>
                    </form>
                    <div id="csvResult" style="margin-top: 1rem;"></div>
                </div>
            </div>
        `;
    },

    renderBudgetsPage(el) {
        const { budgets, categories } = this.state;
        el.innerHTML = `
            <h2>Manage Category Budgets</h2>
            <div class="card" style="margin-top:2rem; max-width: 600px;">
                <form data-form="budget">
                    <div class="form-group">
                        <label>Category</label>
                        <select name="category" required>
                            <option value="">Select a category</option>
                            ${categories.map(c => `<option value="${escapeHTML(c.category)}">${escapeHTML(c.category)}</option>`).join('')}
                        </select>
                    </div>
                    <div class="form-group">
                        <label>Monthly Limit</label>
                        <input type="number" step="0.01" name="limit" required>
                    </div>
                    <button type="submit" class="btn">Save Budget</button>
                    <button type="button" class="btn btn-outline" data-page="dashboard" style="margin-left:1rem;">Back</button>
                </form>
            </div>

            <h3 style="margin-top:2rem;">Active Budgets</h3>
            <div class="table-container" style="margin-top:1rem;">
                <table>
                    <thead><tr><th>Category</th><th>Monthly Limit</th><th>Spent</th><th></th></tr></thead>
                    <tbody>
                        ${budgets.map(b => `
                            <tr>
                                <td>${escapeHTML(b.category)}</td>
                                <td>${fmtMoney(b.limit)}</td>
                                <td>${fmtMoney(b.spent)} (${b.percentage}%)</td>
                                <td><button class="btn btn-small btn-danger" data-action="delete-budget" data-category="${escapeHTML(b.category)}">Remove</button></td>
                            </tr>
                        `).join('')}
                        ${budgets.length === 0 ? '<tr><td colspan="4">No budgets set.</td></tr>' : ''}
                    </tbody>
                </table>
            </div>
        `;
    },

    renderReportsPage(el) {
        const { report, recurring, reportMonth } = this.state;
        const changeColor = report.changePercent > 0 ? 'var(--error-color)' : 'var(--success-color)';
        const changeSign = report.changePercent > 0 ? '+' : '';

        const currencySelector = this.state.currencies.length > 1 ? `
            <select data-select="currency" title="Currency">
                ${this.state.currencies.map(c => `<option value="${escapeHTML(c.currency)}" ${c.currency === report.currency ? 'selected' : ''}>${escapeHTML(c.currency)}</option>`).join('')}
            </select>` : '';

        el.innerHTML = `
            <div class="flex-between">
                <h1>Monthly report</h1>
                <form data-form="report-month" style="display:flex; gap:0.5rem; align-items:center;">
                    ${currencySelector}
                    <input type="month" name="month" value="${escapeHTML(reportMonth)}">
                    <button type="submit" class="btn btn-small">Load</button>
                </form>
            </div>

            <div class="grid-3">
                <div class="card"><h3>Total (${escapeHTML(report.month)})</h3><div class="value">${fmtMoney(report.total)} <span class="unit">${escapeHTML(report.currency)}</span></div></div>
                <div class="card"><h3>Transactions</h3><div class="value">${report.expenseCount}</div></div>
                <div class="card"><h3>vs Previous Month</h3><div class="value" style="color:${changeColor}">${report.previousMonthTotal > 0 ? changeSign + report.changePercent + '%' : 'n/a'}</div></div>
                <div class="card"><h3>Anomalies</h3><div class="value">${report.anomalyCount}</div></div>
            </div>

            <div class="two-col">
                <div>
                    <h3>Spending by Category</h3>
                    <div class="table-container">
                        <table>
                            <thead><tr><th>Category</th><th>Total</th><th>Share</th></tr></thead>
                            <tbody>
                                ${report.byCategory.map(c => `
                                    <tr>
                                        <td>${escapeHTML(c.category)}</td>
                                        <td>${fmtMoney(c.total)}</td>
                                        <td>
                                            <div style="display:flex; align-items:center; gap:0.5rem;">
                                                <div class="progress-container" style="margin:0; flex:1;"><div class="progress-bar" style="width:${Math.min(100, c.share)}%"></div></div>
                                                <span style="font-size:0.8rem;">${c.share}%</span>
                                            </div>
                                        </td>
                                    </tr>
                                `).join('')}
                                ${report.byCategory.length === 0 ? '<tr><td colspan="3">No expenses this month.</td></tr>' : ''}
                            </tbody>
                        </table>
                    </div>
                </div>
                <div>
                    <h3>Top Merchants</h3>
                    <div class="table-container">
                        <table>
                            <thead><tr><th>Merchant</th><th>Charges</th><th>Total</th></tr></thead>
                            <tbody>
                                ${report.topMerchants.map(m => `
                                    <tr><td>${escapeHTML(m.merchant)}</td><td>${m.count}</td><td>${fmtMoney(m.total)}</td></tr>
                                `).join('')}
                                ${report.topMerchants.length === 0 ? '<tr><td colspan="3">No merchants this month.</td></tr>' : ''}
                            </tbody>
                        </table>
                    </div>
                </div>
            </div>

            <h3>Detected Recurring Charges</h3>
            <p style="color:var(--text-secondary); margin-bottom:1rem;">Stable charges detected across 3+ months — your subscriptions, rent and utilities.</p>
            <div class="table-container">
                <table>
                    <thead><tr><th>Merchant</th><th>Category</th><th>Avg Amount / Currency</th><th>Charges</th><th>Months</th><th>Last Seen</th></tr></thead>
                    <tbody>
                        ${recurring.map(r => `
                            <tr>
                                <td>${escapeHTML(r.merchant)}</td>
                                <td>${escapeHTML(r.category)}</td>
                                <td>${fmtMoney(r.averageAmount)} ${escapeHTML(r.currency)}</td>
                                <td>${r.occurrences}</td>
                                <td>${r.monthsActive}</td>
                                <td>${new Date(r.lastDate).toLocaleDateString()}</td>
                            </tr>
                        `).join('')}
                        ${recurring.length === 0 ? '<tr><td colspan="6">No recurring charges detected yet.</td></tr>' : ''}
                    </tbody>
                </table>
            </div>
        `;
    },

    renderAccountPage(el) {
        el.innerHTML = `
            <h1>Account &amp; security</h1>
            <div class="card" style="margin-top:2rem; max-width:500px;"><h3>Connected subscriptions</h3><p>Bring planned subscriptions from C# Expense Tracker into your forecasts and alerts.</p><button class="btn" data-page="integrations">Manage integrations</button></div>
            <div class="card" style="margin-top:2rem; max-width:500px;"><h3>Sessions</h3><p>Changing your password signs out your other devices. You can also revoke every active session immediately.</p><button class="btn btn-danger" data-action="revoke-sessions">Sign out all devices</button></div>
            <div class="card" style="margin-top:2rem; max-width:500px;">
                <h3 style="margin-bottom:1rem;">Signed in as</h3>
                <p style="font-size:1.25rem; font-weight:bold;">${escapeHTML(this.state.username)}</p>
            </div>
            <div class="card" style="margin-top:2rem; max-width:500px;">
                <h3 style="margin-bottom:1rem;">Change Password</h3>
                <form data-form="change-password">
                    <div class="form-group"><label>Current password</label><input type="password" name="oldPassword" autocomplete="current-password" required></div>
                    <div class="form-group"><label>New password (min 12 chars)</label><input type="password" name="newPassword" autocomplete="new-password" minlength="12" required></div>
                    <div class="form-group"><label>Confirm new password</label><input type="password" name="confirmPassword" autocomplete="new-password" minlength="12" required></div>
                    <button type="submit" class="btn">Change Password</button>
                </form>
            </div>
        `;
    },

    renderLoginPage(el) {
        const isRegistering = this.state.isRegistering;
        el.innerHTML = `
            <div style="display:flex; justify-content:center; margin-top: 4rem;">
                <div class="card" style="width: 100%; max-width: 400px; padding: 2rem;">
                    <h2 style="text-align:center; margin-bottom:1.5rem; color:var(--primary-color)">${isRegistering ? 'Create Account' : 'Sign In'}</h2>
                    <form data-form="${isRegistering ? 'register' : 'login'}">
                        <div class="form-group">
                            <label>Username</label>
                            <input type="text" name="username" autocomplete="username" required>
                        </div>
                        <div class="form-group">
                            <label>Password</label>
                            <input type="password" name="password" autocomplete="${isRegistering ? 'new-password' : 'current-password'}" required>
                        </div>
                        <button type="submit" class="btn" style="width:100%; margin-top:1rem;">${isRegistering ? 'Register' : 'Login'}</button>
                        <div style="text-align:center; margin-top:1rem;">
                            <a href="#" data-action="toggle-register" style="color:var(--text-secondary); font-size:0.875rem;">
                                ${isRegistering ? 'Already have an account? Sign In' : 'Need an account? Register'}
                            </a>
                        </div>
                    </form>
                </div>
            </div>
        `;
    }
};

// ---- event delegation ----

document.addEventListener('click', async e => {
    const pageLink = e.target.closest('[data-page]');
    if (pageLink) {
        e.preventDefault();
        if (pageLink.dataset.page === 'expenses') app.state.expensePage.page = 1;
        app.showPage(pageLink.dataset.page);
        return;
    }
    const actionEl = e.target.closest('[data-action]');
    if (!actionEl) return;
    e.preventDefault();
    const id = parseInt(actionEl.dataset.id, 10);
    switch (actionEl.dataset.action) {
        case 'logout': app.logout(); break;
        case 'load-demo': app.loadDemoData(); break;
        case 'run-engine': app.runAnomalyEngine(); break;
        case 'resolve-anomaly': app.resolveAnomaly(id); break;
        case 'edit-expense': app.openEditModal(id); break;
        case 'delete-expense': app.deleteExpense(id); break;
        case 'delete-budget': app.deleteBudget(actionEl.dataset.category, actionEl.dataset.currency); break;
        case 'copy-expense': app.copyExpense(id); break;
        case 'revoke-sessions': app.revokeSessions(); break;
        case 'download-template': app.downloadTemplate(); break;
        case 'period-month': app.applyPeriod('month'); break;
        case 'period-last30': app.applyPeriod('last30'); break;
        case 'period-year': app.applyPeriod('year'); break;
        case 'toggle-theme': app.toggleTheme(); break;
        case 'toggle-menu': app.toggleMenu(); break;
        case 'csharp-sync': app.syncCSharp(); break;
        case 'csharp-disconnect': app.disconnectCSharp(); break;
        case 'csharp-dismiss-price': app.dismissCSharpPrice(actionEl.dataset.sourceId); break;
        case 'close-modal': app.closeModal(); break;
        case 'toggle-register':
            app.state.isRegistering = !app.state.isRegistering;
            app.showPage('login');
            break;
        case 'clear-filters':
            app.state.filters = { search: '', category: '', from: '', to: '', currency: '', minAmount: '', maxAmount: '', sort: 'newest' };
            app.state.expensePage.page = 1;
            app.showPage('expenses');
            break;
        case 'prev-page':
            app.state.expensePage.page = Math.max(1, app.state.expensePage.page - 1);
            app.showPage('expenses');
            break;
        case 'next-page':
            app.state.expensePage.page += 1;
            app.showPage('expenses');
            break;
    }
});

document.addEventListener('change', e => {
    const select = e.target.closest('[data-select="currency"]');
    if (!select) return;
    app.state.currency = select.value;
    app.showPage(app.currentPage || 'dashboard');
});

document.addEventListener('submit', async e => {
    const form = e.target.closest('[data-form]');
    if (!form) return;
    e.preventDefault();
    if (form.dataset.busy) return;
    form.dataset.busy = 'true';
    const buttons = [...form.querySelectorAll('button[type="submit"]')];
    buttons.forEach(button => button.disabled = true);
    try {
        switch (form.dataset.form) {
            case 'login': await app.submitLogin(form); break;
            case 'register': await app.submitRegister(form); break;
            case 'manual-expense': await app.submitManual(form); break;
            case 'csv-import': await app.submitCsv(form); break;
            case 'budget': await app.saveBudget(form); break;
            case 'edit-expense': await app.submitEditExpense(form); break;
            case 'change-password': await app.submitPasswordChange(form); break;
            case 'csharp-connect': await app.connectCSharp(form); break;
            case 'expense-filters':
                app.state.filters = Object.fromEntries(['search','category','from','to','currency','minAmount','maxAmount','sort'].map(key => [key, form.elements.namedItem(key).value.trim()]));
                app.state.expensePage.page = 1;
                await app.showPage('expenses');
                break;
            case 'report-month':
                app.state.reportMonth = form.month.value || app.state.reportMonth;
                await app.showPage('reports');
                break;
        }
    } catch (error) {
        if (error.name !== 'AbortError' && error.message !== 'Unauthorized') app.toast(error.message, 'error');
    } finally {
        delete form.dataset.busy;
        buttons.forEach(button => button.disabled = false);
    }
});

document.getElementById('modal-backdrop').addEventListener('click', e => {
    if (e.target.id === 'modal-backdrop') app.closeModal();
});

window.addEventListener('load', () => app.init());
