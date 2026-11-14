'use strict';

Object.assign(app, {
    renderPlanningNotice() {
        const view=this.state.integrationView;
        if (!view?.connection.connected) return '';
        const alerts=view.summary.alerts;
        return `<section class="card planning-notice"><div class="flex-between"><div><p class="eyebrow">Connected from C#</p><h2>Planned subscriptions</h2><p class="muted">${fmtMoney(view.summary.remainingThisMonth)} ${escapeHTML(view.summary.currency)} scheduled through month-end · ${view.summary.activeCount} active plans.</p></div><button class="btn btn-outline" data-page="integrations">View plans &amp; alerts (${alerts.length})</button></div>${view.connection.state!=='ok'?'<p class="banner warning">The saved snapshot needs a refresh. Open Integrations to check the connection.</p>':''}${alerts.slice(0,3).map(a=>`<p class="planning-alert"><span class="badge ${escapeHTML(a.severity)}">${escapeHTML(a.kind)}</span> ${escapeHTML(a.message)}</p>`).join('')}<p class="fine-print">These are planned commitments, separate from recorded expenses.</p></section>`;
    },

    renderIntegrationsPage(el) {
        const view=this.state.integrationView;
        const connection=view.connection;
        const summary=view.summary;
        const connected=connection.connected;
        const ok=connection.state==='ok';
        el.innerHTML=`<div class="page-heading"><div><p class="eyebrow">Connect your financial picture</p><h1>Integrations</h1><p class="muted">Planned subscriptions from C# Expense Tracker, alongside your actual spending.</p></div>${this.currencyControl(summary.currency)}</div>
            <section class="card integration-connection"><div class="flex-between"><div><h2>C# Expense Tracker</h2><p class="muted">Read-only access to the subscriptions of the account that issued your token.</p></div><span class="badge ${connected?(ok?'low':'medium'):'rule'}">${escapeHTML(connected?(ok?'Connected':connection.state):'Not connected')}</span></div>
                ${connected?`<p class="muted">Last successful sync: ${new Date(connection.lastSyncedAt).toLocaleString()} · ${connection.subscriptionCount} imported records.<br>Token expires ${new Date(connection.tokenExpiresAt).toLocaleString()}.</p><div class="section-actions"><button class="btn" data-action="csharp-sync" ${!connection.available?'disabled':''}>Sync now</button><button class="btn btn-danger" data-action="csharp-disconnect">Disconnect &amp; remove copied plans</button><a class="btn btn-outline" href="https://expenses.micutu.com/" target="_blank" rel="noopener noreferrer">Manage in C# ↗</a></div>${!ok?'<p class="banner warning">The last saved snapshot is still shown. Renew or revoke the token in C# if needed, then reconnect. Estimates may be out of date.</p>':''}`:''}
                ${!connection.available?'<p class="banner warning">This connector is not enabled on the server yet.</p>':`<details ${!connected?'open':''}><summary>${connected?'Replace or renew the connection token':'Connect your C# account'}</summary><ol class="integration-steps"><li>Open <a href="https://expenses.micutu.com/" target="_blank" rel="noopener noreferrer">C# Expense Tracker</a>, sign in and open account settings.</li><li>Under “Conectează Finance”, create a read-only token by confirming your password.</li><li>Paste the token below. It is encrypted on this server and never saved in your browser.</li></ol><form data-form="csharp-connect" class="integration-form"><label for="csharp-token">Personal Finance token<input id="csharp-token" name="token" type="password" autocomplete="off" spellcheck="false" required pattern="fin_[A-Za-z0-9_-]{43}" minlength="47" maxlength="47" aria-describedby="csharp-token-help" placeholder="fin_…"></label><p id="csharp-token-help" class="fine-print">Only subscriptions are read. Account credentials and email are not shared between apps. Synchronization does not create actual expenses.</p><button class="btn" type="submit">${connected?'Replace connection':'Connect and sync'}</button></form></details>`}
            </section>
            ${connected?`<div class="grid-3"><div class="card metric"><h3>Monthly equivalent</h3><div class="value">${fmtMoney(summary.monthlyEquivalent)} <span class="unit">${escapeHTML(summary.currency)}</span></div><p class="muted">Annual plans divided by 12</p></div><div class="card metric"><h3>Annual equivalent</h3><div class="value">${fmtMoney(summary.annualEquivalent)}</div><p class="muted">Active commitments in this currency</p></div><div class="card metric"><h3>Scheduled through month-end</h3><div class="value">${fmtMoney(summary.remainingThisMonth)}</div><p class="muted">Full payments due, excluding exact recorded matches</p></div><div class="card metric"><h3>Active plans</h3><div class="value">${summary.activeCount}</div></div></div>
            <section class="card"><div class="flex-between"><h2>Subscription alerts</h2><span class="count-pill">${summary.alerts.length}</span></div>${summary.alerts.slice(0,100).map(a=>`<article class="integration-alert"><span class="badge ${escapeHTML(a.severity)}">${escapeHTML(a.kind.replaceAll('-',' '))}</span><p>${escapeHTML(a.message)}</p>${a.kind==='price-increase'?`<button class="btn btn-small btn-outline" data-action="csharp-dismiss-price" data-source-id="${escapeHTML(a.sourceId)}">Dismiss price alert</button>`:''}</article>`).join('')||'<p class="muted">No upcoming, overdue or price-change alerts in this currency.</p>'}</section>
            <section class="card"><h2>Next 30 days</h2><p class="fine-print">Dates repeat from the original schedule. A match means the same merchant, currency, amount and day already appear in your recorded expenses; review your records if a payment differs.</p><div class="table-container"><table><thead><tr><th>Due</th><th>Subscription</th><th>Payment</th><th>Status</th></tr></thead><tbody>${summary.upcoming.slice(0,100).map(p=>`<tr><td>${new Date(p.dueDate).toLocaleDateString()}</td><td>${escapeHTML(p.name)}</td><td>${fmtMoney(p.cost)} ${escapeHTML(p.currency)}</td><td>${p.matchedExpenseId!==null?'Matches a recorded expense':'Planned'}</td></tr>`).join('')||'<tr><td colspan="4">No payments scheduled in the next 30 days for this currency.</td></tr>'}</tbody></table></div></section>
            <section><h2>Imported subscription snapshot</h2><p class="fine-print">Showing up to 100 records. Changes are made in C# and appear after a successful sync.</p><div class="table-container"><table><thead><tr><th>Name</th><th>Cost</th><th>Period</th><th>Next date in C#</th><th>Category</th><th>Status</th></tr></thead><tbody>${view.subscriptions.filter(s=>s.currency===summary.currency).slice(0,100).map(s=>`<tr><td>${escapeHTML(s.name)}</td><td>${fmtMoney(s.cost)} ${escapeHTML(s.currency)}</td><td>${escapeHTML(s.billingPeriod)}</td><td>${new Date(s.nextBillingDate).toLocaleDateString()}</td><td>${escapeHTML(s.category)}</td><td>${s.isActive?'Active':'Inactive'}</td></tr>`).join('')||'<tr><td colspan="6">No subscriptions in this currency.</td></tr>'}</tbody></table></div></section>`:'<section class="card empty-state"><h2>From subscriptions to a clearer forecast</h2><p>See upcoming renewals, detect price increases between syncs and compare planned commitments with your actual expenses. RON, EUR and USD stay separate.</p></section>'}`;
    },

    async connectCSharp(form) {
        await this.guard(async()=>{
            await this.fetchAPI('/api/integrations/csharp/connect',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({token:form.token.value.trim()})});
            form.token.value=''; this.toast('C# subscriptions connected.'); await this.showPage('integrations');
        });
    },

    async syncCSharp() {
        if (this.integrationBusy) return;
        this.integrationBusy=true;
        const button=document.querySelector('[data-action="csharp-sync"]'); if(button) button.disabled=true;
        try { await this.guard(async()=>{ await this.fetchAPI('/api/integrations/csharp/sync',{method:'POST'}); this.toast('Subscription snapshot refreshed.'); await this.showPage('integrations'); }); }
        finally { this.integrationBusy=false; if(button?.isConnected) button.disabled=false; }
    },

    async disconnectCSharp() {
        if(!confirm('Disconnect C# and remove its copied plans from Finance? Revoke the token in C# to invalidate other copies too.')) return;
        await this.guard(async()=>{ await this.fetchAPI('/api/integrations/csharp',{method:'DELETE'}); this.toast('Connection and copied plans removed.'); await this.showPage('integrations'); });
    },

    async dismissCSharpPrice(sourceId) {
        await this.guard(async()=>{ await this.fetchAPI(`/api/integrations/csharp/alerts/${encodeURIComponent(sourceId)}`,{method:'DELETE'}); await this.showPage('integrations'); });
    }
});

const existingInsightsView=app.renderInsightsPage.bind(app);
app.renderInsightsPage=function(el) {
    existingInsightsView(el);
    const i=this.state.insights;
    const planning=document.createElement('section'); planning.className='card planning-notice';
    planning.innerHTML=`<div class="flex-between"><div><p class="eyebrow">Planned alongside actual</p><h2>C# subscription commitments</h2></div><button class="btn btn-outline" data-page="integrations">Manage integration</button></div><p>${fmtMoney(i.plannedRemainingThisMonth)} ${escapeHTML(i.currency)} scheduled through month-end · ${i.planningAlertCount} planning alerts.</p><p class="fine-print">Daily-pace estimate: ${fmtMoney(i.baselineProjectedTotal)}. Recorded spending plus remaining scheduled payments: ${fmtMoney(i.expectedMinimumMonthTotal)}. The month-end estimate uses the higher value to avoid adding overlapping estimates. Connection status: ${escapeHTML(i.planningState)}.</p>`;
    el.querySelector('.metric-grid').after(planning);
};
const existingRecurringView=app.renderSubscriptionsPage.bind(app);
app.renderSubscriptionsPage=function(el) {
    existingRecurringView(el);
    const action=document.createElement('div');action.className='section-actions';action.innerHTML='<button class="btn btn-outline connect-plans-action" data-page="integrations">Connect C# subscriptions →</button>';
    el.querySelector('.page-heading').after(action);
};
