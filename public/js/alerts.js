// Charges the engine flagged, each with the reason and what it was compared with.
import { $, amount, api, attempt, confirmDialog, fullDate, html, money, patch, post, ruleNames, toast } from './core.js';
import { comparison } from './charts.js';
import { link, pageHead, refresh, session, severity, showAlertCount, tabs } from './shared.js';
import { expenseDialog } from './entry.js';
import { fromServer, plural, t } from './i18n.js';

const dismissed = params => params.get('tab') === 'dismissed';

export const load = (params, signal) => api('anomalies' + (dismissed(params) ? '?status=dismissed' : ''), { signal });

const card = (a, done) => html`<article class="alert" data-id="${a.id}">
    <div class="alert-what"><p class="alert-rule">${severity(a.severity)} ${ruleNames[a.ruleCode] ?? a.ruleCode}</p>
        <h2>${a.merchant}</h2><p class="alert-amount"><span class="flagged">${money(a.amount, a.currency)}</span></p>
        <p class="note">${fullDate(a.date)}, ${a.category}</p></div>
    <div class="alert-why"><p>${fromServer(a.reason)}</p>
        ${a.typical > 0 && html`<div class="usual-this"><div><small>Usually ${amount(a.typical)}</small><small>This time ${amount(a.amount)}</small></div>${comparison(a.typical, a.amount, a.currency)}</div>`}
        <p class="note">${fromServer(a.recommendation)}</p>
        <div class="actions">${done ? html`<button type="button" class="button small plain" data-act="reopen">Put back</button>`
            : html`<button type="button" class="button small" data-act="resolve">It is fine</button>${a.ruleCode !== 'LEGACY' && html`<button type="button" class="button small plain" data-act="mute">Stop this check for ${a.merchant}</button>`}`}
            <button type="button" class="text-button" data-act="open">Open expense</button></div></div></article>`;

export function view(items, params) {
    const done = dismissed(params);
    return html`${pageHead(t`Alerts`, html`<button type="button" class="button plain" data-check>Check again</button>`)}
        ${tabs('alerts', done ? 'dismissed' : 'open', [['open', t`Open`], ['dismissed', t`Dismissed`]])}
        ${items.length ? html`<div class="list-head"><p>${done ? t`Kept here so that you can put them back.` : t`${plural(items.length, 'charge')} worth a look, most unusual first.`}</p>
                ${!done && items.length > 1 && html`<button type="button" class="text-button" data-all>Dismiss all</button>`}</div>
                <div class="alerts">${items.map(a => card(a, done))}</div>`
            : html`<p class="quiet">${done ? t`You have not dismissed anything yet.` : session.merchants.length ? t`Nothing stands out right now. New expenses are checked as soon as they are saved.` : t`Add some expenses first. The checks compare each charge with your own history.`}</p>`}
        <p class="note">Too many or too few alerts? <a href="${link('settings', { tab: 'detection' })}">Adjust how sensitive each check is</a>, or read <a href="/how-it-works">how the checks work</a>.</p>`;
}

export function ready(root, items, params) {
    if (!dismissed(params)) showAlertCount(items.length);
    $('[data-check]', root).addEventListener('click', event => attempt(event.currentTarget, async () => {
        const { detected } = await post('anomalies/run');
        toast(detected ? t`Checked everything. ${plural(detected, 'finding')} in total.` : t`Checked everything. Nothing stands out.`);
        await refresh();
    }));
    $('[data-all]', root)?.addEventListener('click', async event => {
        const button = event.currentTarget;
        if (!await confirmDialog(t`Dismiss all alerts?`, t`They move to the dismissed list, where you can put each one back.`, t`Dismiss all`, { danger: false })) return;
        attempt(button, async () => { await post('anomalies/resolve-all'); await refresh(); });
    });
    root.addEventListener('click', event => {
        const button = event.target.closest('[data-act]');
        if (!button) return;
        const item = items.find(a => String(a.id) === button.closest('.alert').dataset.id);
        attempt(button, async () => {
            switch (button.dataset.act) {
                case 'open': expenseDialog(await api(`expenses/${item.expenseId}`)); return;
                case 'reopen': await patch(`anomalies/${item.id}/reopen`); toast(t`${item.merchant} is back on the list.`); break;
                case 'mute': await post(`anomalies/${item.id}/mute`); toast(t`“${ruleNames[item.ruleCode]}” is off for ${item.merchant}. You can turn it on again in the settings.`); break;
                default: await patch(`anomalies/${item.id}/resolve`);
                    toast(t`Dismissed ${item.merchant}.`, { action: t`Undo`, run: () => attempt(null, async () => { await patch(`anomalies/${item.id}/reopen`); await refresh(); }) });
            }
            await refresh();
        });
    });
}
