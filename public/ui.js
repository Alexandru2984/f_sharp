'use strict';

Object.assign(app, {
    enhancePage() {
        const content = document.getElementById('app-content');
        content.querySelectorAll('input, select, textarea').forEach((field, index) => {
            field.id ||= `field-${this.currentPage}-${index}`;
            const label = field.previousElementSibling;
            if (label?.tagName === 'LABEL' && !label.htmlFor) label.htmlFor = field.id;
            if (field.type === 'password' && ['newPassword','confirmPassword'].includes(field.name)) {
                field.minLength = 12; field.maxLength = 72;
            }
            if (field.name === 'date' && field.type === 'datetime-local') {
                field.min = '1900-01-01T00:00'; field.max = '2100-12-31T23:59';
                if (!field.value) field.value = localDateTime();
            }
            if (field.name === 'amount' || field.name === 'limit') { field.min = '0.01'; field.max = '99999999.99'; }
            if (field.name === 'currency' && field.tagName === 'INPUT') { field.maxLength=3; field.minLength=3; field.pattern='[A-Za-z]{3}'; }
            if (field.name === 'category') field.maxLength=100;
            if (field.name === 'merchant') field.maxLength=200;
            if (field.name === 'description') field.maxLength=500;
            if (field.type === 'month') field.setAttribute('aria-label', 'Report month');
            if (field.dataset.select === 'currency') field.setAttribute('aria-label', 'Display currency');
            if (field.type === 'file') field.setAttribute('aria-label','CSV file to import');
        });
        content.querySelectorAll('table').forEach((table, index) => {
            table.classList.add('responsive-table');
            const headings = [...table.querySelectorAll('thead th')];
            headings.forEach(th => th.setAttribute('scope','col'));
            table.querySelectorAll('tbody tr').forEach(row => [...row.children].forEach((cell,i) => {
                if (!cell.colSpan || cell.colSpan === 1) cell.dataset.label = headings[i]?.textContent.trim() || 'Actions';
            }));
            const wrapper = table.closest('.table-container');
            if (wrapper) { wrapper.tabIndex=0; wrapper.setAttribute('role','region'); wrapper.setAttribute('aria-label',`Scrollable data table ${index+1}`); }
        });
        content.querySelectorAll('canvas').forEach(canvas => { canvas.setAttribute('role','img'); canvas.setAttribute('aria-label',canvas.id === 'catChart' ? 'Expense distribution by category. Details are available in Reports.' : canvas.id === 'trendChart' ? 'Monthly spending trend. Details are available in Reports.' : canvas.getAttribute('aria-label') || 'Spending chart'); });
        document.querySelectorAll('[data-page]').forEach(link => {
            if (link.tagName === 'A') link.href = '#' + link.dataset.page;
            if (link.closest('.links')) {
                if (link.dataset.page === this.currentPage) link.setAttribute('aria-current','page');
                else link.removeAttribute('aria-current');
            }
        });
        content.focus({ preventScroll: true });
    },

    openModal(html) {
        this.modalReturnFocus = document.activeElement;
        const modal = document.getElementById('modal');
        modal.innerHTML = html;
        document.getElementById('modal-backdrop').classList.remove('hidden');
        document.getElementById('app-content').inert = true;
        document.querySelector('.navbar').inert = true;
        document.body.style.overflow = 'hidden';
        modal.querySelectorAll('input').forEach((field,index) => {
            field.id = `modal-field-${index}`;
            const label = field.previousElementSibling;
            if (label?.tagName === 'LABEL') label.htmlFor=field.id;
            if (field.name==='currency') { field.maxLength=3; field.minLength=3; field.pattern='[A-Za-z]{3}'; }
            if (field.name==='amount') { field.min='0.01'; field.max='99999999.99'; }
            if (field.name==='category') field.maxLength=100;
            if (field.name==='merchant') field.maxLength=200;
            if (field.name==='description') field.maxLength=500;
            if (field.name==='date') { field.min='1900-01-01T00:00'; field.max='2100-12-31T23:59'; }
        });
        modal.querySelector('input,button')?.focus();
    },

    closeModal() {
        document.getElementById('modal-backdrop').classList.add('hidden');
        document.getElementById('modal').innerHTML='';
        document.getElementById('app-content').inert=false;
        document.querySelector('.navbar').inert=false;
        document.body.style.overflow='';
        if (this.modalReturnFocus?.isConnected) this.modalReturnFocus.focus({preventScroll:true});
        this.modalReturnFocus=null;
    },

    toggleMenu() {
        const expanded = document.querySelector('.navbar').classList.toggle('menu-open');
        document.getElementById('menu-toggle').setAttribute('aria-expanded',String(expanded));
    },

    toggleTheme() {
        const light = document.documentElement.dataset.theme !== 'light';
        document.documentElement.dataset.theme = light ? 'light' : 'dark';
        try { localStorage.setItem('finance-theme', light ? 'light' : 'dark'); } catch { /* Storage may be unavailable. */ }
        document.getElementById('theme-toggle').setAttribute('aria-pressed',String(light));
        if (this.currentPage) this.showPage(this.currentPage);
    },

    renderLoginPage(el) {
        const registering = this.state.isRegistering;
        el.innerHTML = `<section class="auth-layout"><div class="auth-story"><p class="eyebrow">A clearer picture of your finances</p><h1>Know your spending.<br><span>Spot the unexpected.</span></h1><p class="auth-description">Track everyday expenses, understand recurring payments and catch unusual charges before they get lost in the noise.</p><ul class="benefit-list"><li><span aria-hidden="true">↗</span><div><strong>See what comes next</strong><p>Monthly forecasts and a daily spending planner.</p></div></li><li><span aria-hidden="true">◎</span><div><strong>Keep the surprises visible</strong><p>Duplicate charges, unusual amounts and subscription price changes.</p></div></li><li><span aria-hidden="true">≋</span><div><strong>Keep currencies separate</strong><p>Budgets and reports for RON, EUR, USD and more.</p></div></li></ul><p class="fine-print">Manual entry or CSV import. No bank connection required.</p></div>
            <section class="card auth-card"><p class="eyebrow">Your personal workspace</p><h2>${registering?'Create your account':'Welcome back'}</h2><p class="muted">${registering?'Start with your own data or try the demo dataset.':'Sign in to see your spending clearly.'}</p><form data-form="${registering?'register':'login'}"><div class="form-group"><label for="auth-username">Username</label><input id="auth-username" name="username" autocomplete="username" minlength="3" maxlength="50" pattern="[a-zA-Z0-9._-]{3,50}" required></div><div class="form-group"><label for="auth-password">Password</label><input id="auth-password" type="password" name="password" autocomplete="${registering?'new-password':'current-password'}" ${registering?'minlength="12" maxlength="72" aria-describedby="password-hint"':''} required></div>${registering?'<p id="password-hint" class="fine-print">At least 12 characters, up to 72 UTF-8 bytes. Use a unique passphrase.</p>':''}<button type="submit" class="btn auth-submit">${registering?'Create account':'Sign in'} <span aria-hidden="true">→</span></button><p class="auth-switch"><a href="#" data-action="toggle-register">${registering?'Already have an account? Sign in':'New here? Create an account'}</a></p></form><div class="auth-note">Your dashboard and transactions are private to your account.</div></section></section>`;
    }
});

try {
    document.documentElement.dataset.theme = localStorage.getItem('finance-theme') === 'light' ? 'light' : 'dark';
} catch { document.documentElement.dataset.theme='dark'; }
document.getElementById('theme-toggle').setAttribute('aria-pressed',String(document.documentElement.dataset.theme==='light'));

window.addEventListener('popstate', () => { if (app.state.username) app.showPage(location.hash.slice(1) || 'dashboard'); });
document.addEventListener('keydown', event => {
    const backdrop = document.getElementById('modal-backdrop');
    if (!backdrop.classList.contains('hidden')) {
        if (event.key === 'Escape') { event.preventDefault(); app.closeModal(); return; }
        if (event.key === 'Tab') {
            const fields = [...document.getElementById('modal').querySelectorAll('input,select,textarea,button,a[href]')].filter(el => !el.disabled && el.offsetParent !== null);
            const first=fields[0], last=fields.at(-1);
            if (event.shiftKey && document.activeElement===first) { event.preventDefault(); last?.focus(); }
            else if (!event.shiftKey && document.activeElement===last) { event.preventDefault(); first?.focus(); }
        }
    } else if (event.key === 'Escape') {
        document.querySelector('.navbar').classList.remove('menu-open');
        document.getElementById('menu-toggle').setAttribute('aria-expanded','false');
    }
});
document.addEventListener('change', event => {
    if (event.target.matches('[data-select="severity"]')) {
        app.state.anomalySeverity=event.target.value;
        app.destroyCharts();
        app.renderDashboard(document.getElementById('app-content'));
        app.enhancePage();
    }
});
