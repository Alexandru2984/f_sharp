// The account, its protection, how charges are checked, and the data itself.
import { $, amount, api, attempt, confirmDialog, dateTime, formProblem, fullDate, handleForm, html, openDialog, post, put, remove, roughly, ruleNames, toast } from './core.js';
import { categories, currencyOptions, dataChanged, enterApp, facts, languageSwitch, leaveApp, pageHead, refresh, session, tabs } from './shared.js';
import { showRecoveryCodes, wireReveal } from './access.js';
import { createPasskey, forgetPasskey, passkeysWork, usePasskey } from './passkeys.js';
import { fromServer, plural, t } from './i18n.js';

const sections = [['account', t`Account`], ['security', t`Security`], ['detection', t`Checks`], ['categories', t`Categories`], ['connection', t`Connection`], ['data', t`Your data`]];
const tabOf = params => sections.some(([id]) => id === params.get('tab')) ? params.get('tab') : 'account';

export async function load(params, signal) {
    session.me = await api('me', { signal });
    switch (tabOf(params)) {
        case 'security': {
            if (session.me.guest) return null;
            const [activity, passkeys] = await Promise.all([api('account/sessions', { signal }), api('account/passkeys', { signal })]);
            return { ...activity, passkeys };
        }
        case 'detection': return api('detection', { signal });
        case 'categories': return api('rules', { signal });
        case 'connection': return api('integrations/csharp', { signal });
        default: return null;
    }
}

const passwordField = (id, label, name, autocomplete, hint, optional = false) => html`<div class="field"><label for="${id}">${label}</label><div class="reveal">
    <input id="${id}" name="${name}" type="password" ${!optional && html`required`} maxlength="128" autocomplete="${autocomplete}" ${autocomplete === 'new-password' && html`minlength="12"`}><button type="button" data-reveal aria-pressed="false">Show</button></div>${hint && html`<small>${hint}</small>`}</div>`;

/** A signed answer that stands in for the password. */
const askPasskey = async () => usePasskey(await post('account/passkeys/confirm'));
const hasPasskey = () => session.me.passkeys > 0 && passkeysWork();

/** Asks for the password again, and for a code when the second step is on; or for a passkey. */
function confirmIdentity(title, text, action, work, { danger = false, fields } = {}) {
    const dialog = openDialog(title, html`${text}<form>${fields}${!session.me.guest && passwordField('confirm-password', t`Your password`, 'password', 'current-password')}
        ${session.me.secondStep && html`<div class="field"><label for="confirm-code">Code from your authenticator app, or a recovery code</label><input id="confirm-code" name="code" required maxlength="24" autocomplete="one-time-code"></div>`}
        ${formProblem}<div class="actions"><button type="submit" class="button ${danger && 'danger'}">${action}</button><button type="button" class="button plain" data-close>Cancel</button></div>
        ${hasPasskey() && html`<p class="aside">Or <button type="button" class="text-button" data-with-passkey>confirm with a passkey</button></p>`}</form>`);
    wireReveal(dialog);
    ($('input', dialog) ?? $('[type="submit"]', dialog)).focus();
    const confirm = async identity => {
        const result = await work(identity, new FormData($('form', dialog)));
        dialog.close();
        return result;
    };
    handleForm($('form', dialog), values => confirm({ password: values.password ?? '', code: values.code ?? '' }));
    $('[data-with-passkey]', dialog)?.addEventListener('click', event => attempt(event.currentTarget, async () => confirm({ passkey: await askPasskey() }),
        message => { $('.form-problem', dialog).textContent = message; }));
}

// ---- account ----

const claimForm = html`<section><h2>Keep this workspace</h2><p>Choose a username and a password, and the demo becomes your own account.</p>
    <form id="claim"><div class="field"><label for="claim-name">Username</label><input id="claim-name" name="username" required minlength="3" maxlength="50" autocomplete="username" autocapitalize="none" spellcheck="false"></div>
        ${passwordField('claim-password', t`Password`, 'password', 'new-password', t`At least 12 characters. A few unrelated words work well.`)}
        <label class="check"><input type="checkbox" name="fresh" checked> Start empty, without the sample data</label>
        ${formProblem}<div class="actions"><button type="submit" class="button">Create account</button></div></form></section>`;

function account() {
    const me = session.me;
    const zones = Intl.supportedValuesOf?.('timeZone') ?? [];
    return html`${me.guest ? claimForm : html`<section>${facts([[t`Signed in as`, me.username]])}</section>`}
        <section><h2>Preferences</h2><form id="preferences">
            <div class="field"><label for="main-currency">Main currency</label><select id="main-currency" name="currency"><option value="">The one I use most</option>${currencyOptions(me.currency)}</select><small>Shown first on every page. Amounts are never converted.</small></div>
            <div class="field"><label for="time-zone">Time zone</label><input id="time-zone" name="timeZone" list="time-zones" value="${me.timeZone}" autocomplete="off" spellcheck="false"><datalist id="time-zones">${zones.map(z => html`<option value="${z}"></option>`)}</datalist><small>Decides when a day and a month end.</small></div>
            ${formProblem}<div class="actions"><button type="submit" class="button">Save</button></div></form></section>
        <section><h2>Language</h2>${languageSwitch}</section>
        <section><h2>Appearance</h2><div class="switch" role="group" aria-label="Theme">${[['', t`Like my device`], ['light', t`Light`], ['dark', t`Dark`]].map(([value, label]) => html`<button type="button" data-theme-choice="${value}">${label}</button>`)}</div></section>`;
}

function readyAccount(root) {
    const claim = $('#claim', root);
    if (claim) handleForm(claim, async values => {
        const { recoveryCodes } = await post('account/claim', { username: values.username, password: values.password, keepData: values.fresh !== 'on' });
        await enterApp();
        showRecoveryCodes(recoveryCodes);
    });
    handleForm($('#preferences', root), async values => {
        const saved = await put('preferences', { currency: values.currency, timeZone: values.timeZone });
        Object.assign(session.me, saved);
        session.currency = '';
        toast(t`Preferences saved.`);
    });
    const mark = () => root.querySelectorAll('[data-theme-choice]').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.themeChoice === (document.documentElement.dataset.theme ?? ''))));
    root.addEventListener('click', event => {
        const choice = event.target.closest('[data-theme-choice]')?.dataset.themeChoice;
        if (choice === undefined) return;
        if (choice) document.documentElement.dataset.theme = choice; else delete document.documentElement.dataset.theme;
        try { if (choice) localStorage.setItem('theme', choice); else localStorage.removeItem('theme'); } catch { /* applies to this visit only */ }
        mark();
    });
    mark();
}

// ---- security ----

const eventNames = {
    'signed-in': t`Signed in`, 'signed-in-passkey': t`Signed in with a passkey`, 'passkey-added': t`Passkey added`, 'passkey-removed': t`Passkey removed`, 'sign-in-failed': t`Failed sign-in`, 'account-created': t`Account created`, 'password-changed': t`Password changed`, 'password-recovered': t`Password reset with a recovery code`,
    'sessions-revoked': t`Signed out everywhere`, 'second-step-on': t`Two-step sign-in turned on`, 'second-step-off': t`Two-step sign-in turned off`, 'recovery-codes-renewed': t`New recovery codes`, 'records-erased': t`Records erased`
};

const device = client => {
    const [browser, system] = client.split(' on ');
    return system ? t`${browser} on ${system}` : fromServer(client);
};

function security(data) {
    const me = session.me;
    if (me.guest) return html`<p class="quiet">The demo has no password. <a href="#settings">Create an account</a> to protect your own data with one.</p>`;
    return html`<section><h2>Passkeys</h2><p>Sign in with your fingerprint, your face or the PIN of your device. A passkey cannot be guessed or entered on a fake site, and it needs no password or code.</p>
            ${data.passkeys.length > 0 && html`<ul class="entries">${data.passkeys.map(k => html`<li class="entry"><div class="entry-main plain"><span class="entry-name"><strong>${k.name}</strong><small>${t`Added ${fullDate(new Date(k.createdAt))}`}, ${k.lastUsedAt ? t`last used ${dateTime(new Date(k.lastUsedAt))}` : t`not used yet`}</small></span></div><button type="button" class="text-button" data-passkey="${k.id}">Remove</button></li>`)}</ul>`}
            ${passkeysWork() ? html`<div class="actions"><button type="button" class="button ${data.passkeys.length > 0 && 'plain'}" data-act="add-passkey">Add a passkey</button></div>` : html`<p class="quiet">This browser does not support passkeys.</p>`}</section>
        <section><h2>Two-step sign-in</h2><p>${me.secondStep ? t`On. Signing in needs your password and a code from your authenticator app.` : t`Off. Turn it on and a stolen password alone is not enough to get in.`}</p>
            <div class="actions"><button type="button" class="button ${me.secondStep && 'plain'}" data-act="${me.secondStep ? 'second-step-off' : 'second-step-on'}">${me.secondStep ? t`Turn off` : t`Turn on`}</button></div></section>
        <section><h2>Recovery codes</h2><p>${me.recoveryCodesLeft ? t`${plural(me.recoveryCodesLeft, 'unused code')} left.` : t`You have none.`} Each one lets you set a new password if you forget yours.</p>
            <div class="actions"><button type="button" class="button ${me.recoveryCodesLeft > 2 && 'plain'}" data-act="codes">Create new codes</button></div></section>
        <section><h2>Password</h2><form id="password">${passwordField('old-password', t`Current password`, 'oldPassword', 'current-password', hasPasskey() && t`Forgotten? Leave it empty and confirm with a passkey.`, hasPasskey())}${passwordField('new-password', t`New password`, 'newPassword', 'new-password', t`At least 12 characters. Every other device is signed out; passkeys keep working.`)}
            ${formProblem}<div class="actions"><button type="submit" class="button">Change password</button></div></form></section>
        <section><div class="section-head"><h2>Signed in on</h2><button type="button" class="text-button" data-act="sign-out-all">Sign out everywhere</button></div>
            <ul class="entries">${data.sessions.map(s => html`<li class="entry"><div class="entry-main plain"><span class="entry-name"><strong>${device(s.client)}</strong><small>${s.current ? t`This device` : t`Last used ${dateTime(new Date(s.lastSeenAt))}`}, network ${s.network}</small></span></div>${!s.current && html`<button type="button" class="text-button" data-session="${s.id}">Sign out</button>`}</li>`)}</ul></section>
        <section><h2>Recent activity</h2><ul class="entries">${data.events.map(e => html`<li class="entry"><div class="entry-main"><time datetime="${e.at}">${dateTime(new Date(e.at))}</time><span class="entry-name"><strong class="${e.kind === 'sign-in-failed' ? 'bad' : ''}">${eventNames[e.kind] ?? e.kind}${e.times > 1 && t` (${plural(e.times, 'time')})`}</strong><small>${device(e.client)}, network ${e.network}</small></span></div></li>`)}</ul></section>`;
}

function addPasskey(sessions) {
    const thisDevice = device(sessions.find(s => s.current)?.client ?? '');
    confirmIdentity(t`Add a passkey`, html`<p>Your device or password manager keeps the passkey. Only the public half of it is stored here.</p>`, t`Continue`, async (identity, form) => {
        const passkey = await createPasskey(await post('account/passkeys/start', identity));
        await post('account/passkeys', { passkey, name: form.get('name').trim() || thisDevice });
        toast(t`Passkey added. You can sign in with it from now on.`);
        await refresh();
    }, { fields: html`<div class="field"><label for="passkey-name">Name (optional)</label><input id="passkey-name" name="name" maxlength="60" autocomplete="off" placeholder="${thisDevice}"></div>` });
}

async function removePasskey(button) {
    if (!await confirmDialog(t`Remove this passkey?`, t`It can no longer be used to sign in. Your password keeps working.`, t`Remove`)) return;
    attempt(button, async () => {
        forgetPasskey((await remove(`account/passkeys/${button.dataset.passkey}`)).credentialId);
        toast(t`Passkey removed.`);
        await refresh();
    });
}

function setUpSecondStep() {
    confirmIdentity(t`Turn on two-step sign-in`, html`<p>You need an authenticator app, such as Aegis, 2FAS, Google Authenticator or your password manager.</p>`, t`Continue`, async identity => {
        const { secret, qrSize, qrPath } = await post('account/second-step/start', identity);
        const dialog = openDialog(t`Scan this code`, html`<svg class="qr" viewBox="0 0 ${qrSize} ${qrSize}" role="img" aria-label="QR code for your authenticator app"><rect width="100%" height="100%" fill="#fff"></rect><path d="${qrPath}" fill="#000"></path></svg>
            <p>Cannot scan? Enter this key by hand: <code class="secret">${secret.match(/.{1,4}/g).join(' ')}</code></p>
            <form><div class="field"><label for="first-code">Code shown in the app</label><input id="first-code" name="code" required inputmode="numeric" maxlength="8" autocomplete="one-time-code"></div>
                ${formProblem}<div class="actions"><button type="submit" class="button">Turn on</button><button type="button" class="button plain" data-close>Cancel</button></div></form>`);
        $('#first-code', dialog).focus();
        handleForm($('form', dialog), async ({ code }) => {
            const { recoveryCodes } = await post('account/second-step/enable', { code });
            dialog.close();
            toast(t`Two-step sign-in is on.`);
            showRecoveryCodes(recoveryCodes, refresh);
        });
    });
}

function readySecurity(root, data) {
    if (session.me.guest) return;
    handleForm($('#password', root), async (values, form) => {
        await post('account/change-password', values.oldPassword ? values : { newPassword: values.newPassword, passkey: await askPasskey() });
        form.reset();
        toast(t`Password changed. Other devices were signed out.`);
        await refresh();
    });
    const acts = {
        'add-passkey': () => addPasskey(data.sessions),
        'second-step-on': setUpSecondStep,
        'second-step-off': () => confirmIdentity(t`Turn off two-step sign-in?`, html`<p>Your password alone will be enough to sign in.</p>`, t`Turn off`, async identity => { await post('account/second-step/disable', identity); toast(t`Two-step sign-in is off.`); await refresh(); }, { danger: true }),
        codes: () => confirmIdentity(t`Create new recovery codes`, html`<p>The codes you saved before stop working.</p>`, t`Create codes`, async identity => { const { recoveryCodes } = await post('account/recovery-codes', identity); showRecoveryCodes(recoveryCodes, refresh); }),
        'sign-out-all': async () => { if (await confirmDialog(t`Sign out everywhere?`, t`Every device is signed out, including this one.`, t`Sign out everywhere`)) attempt(null, async () => { await post('account/revoke-sessions'); leaveApp(); }); }
    };
    root.addEventListener('click', event => {
        const button = event.target.closest('button');
        if (button?.dataset.act) acts[button.dataset.act]();
        if (button?.dataset.passkey) removePasskey(button);
        if (button?.dataset.session) attempt(button, async () => { await remove(`account/sessions/${button.dataset.session}`); toast(t`That device is signed out.`); await refresh(); });
    });
}

// ---- checks ----

const controls = [
    ['CAT_OUTLIER', 'outlierDeviations', t`Flags a charge far above the others in its category.`, [2, 6, .5], v => t`more than ${roughly(v)} standard deviations above the average`],
    ['MERCHANT_SPIKE', 'merchantMultiple', t`Flags a charge far above what you usually pay at the same merchant.`, [1.5, 10, .5], v => t`more than ${roughly(v)} times the usual amount`],
    ['SUB_HIKE', 'hikePercent', t`Flags a recurring payment that got more expensive.`, [5, 100, 5], v => t`more than ${v}% above its usual price`],
    ['DUPLICATE', 'duplicateMinutes', t`Flags the same amount charged twice by the same merchant.`, [5, 120, 5], v => t`within ${plural(Number(v), 'minute')}`],
    ['BURST', 'burstCount', t`Flags many charges at one merchant in an hour, as when a stolen card is tested.`, [3, 10, 1], v => t`${v} or more within an hour`],
    ['NEW_MERCHANT', 'newMerchantMultiple', t`Flags a large first charge at a merchant you have never used.`, [2, 20, 1], v => t`more than ${v} times your typical charge`],
    ['NIGHT', null, t`Flags charges made while you usually sleep. Rows without a time are left alone.`],
    ['CAT_CHANGE', null, t`Flags a merchant that suddenly appears in a different category.`]
];
const hours = selected => Array.from({ length: 24 }, (_, h) => html`<option value="${h}" ${h === selected && html`selected`}>${String(h).padStart(2, '0')}:00</option>`);

function detection({ settings: s, mutes }) {
    return html`<p class="lead">Each check compares a charge with your own history. Move a control to see at once how many of your expenses it would flag.</p>
        <form id="checks">${controls.map(([code, key, text, range, phrase]) => html`<fieldset class="check-setting"><legend class="hidden">${ruleNames[code]}</legend>
            <label class="toggle"><input type="checkbox" name="${code}" ${!s.disabledRules.includes(code) && html`checked`}><strong>${ruleNames[code]}</strong></label><output data-count="${code}"></output>
            <p>${text}</p>
            ${key && html`<label class="range"><span data-phrase="${key}">${phrase(s[key])}</span><input type="range" name="${key}" min="${range[0]}" max="${Math.max(range[1], s[key])}" step="${range[2]}" value="${s[key]}" aria-label="${ruleNames[code]}, sensitivity"></label>`}
            ${code === 'NIGHT' && html`<div class="hours"><label>From<select name="nightStart">${hours(s.nightStart)}</select></label><label>to the end of<select name="nightEnd">${hours(s.nightEnd)}</select></label></div>`}</fieldset>`)}
            ${formProblem}<div class="selection-bar shown"><span id="check-total" aria-live="polite"></span><button type="submit" class="button small">Save</button><button type="button" class="button small plain" data-defaults>Defaults</button></div></form>
        <section><h2>Checks you stopped</h2>${mutes.length ? html`<ul class="entries">${mutes.map(m => html`<li class="entry"><div class="entry-main plain"><span class="entry-name"><strong>${m.merchant}</strong><small>${ruleNames[m.ruleCode]}</small></span></div><button type="button" class="text-button" data-unmute="${m.id}">Turn on again</button></li>`)}</ul>`
            : html`<p class="quiet">None. On an alert, “Stop this check” turns one check off for one merchant.</p>`}</section>`;
}

function readyDetection(root, data) {
    const form = $('#checks', root);
    const read = () => {
        const settings = { ...data.settings, nightStart: Number(form.elements.nightStart.value), nightEnd: Number(form.elements.nightEnd.value), disabledRules: controls.map(([code]) => code).filter(code => !form.elements[code].checked) };
        for (const [, key] of controls) if (key) settings[key] = Number(form.elements[key].value);
        return settings;
    };
    let timer, request;
    const preview = async () => {
        request?.abort();
        request = new AbortController();
        const result = await api('detection/preview', { method: 'POST', body: read(), signal: request.signal });
        const counts = Object.fromEntries(result.rules.map(r => [r.ruleCode, r.count]));
        form.querySelectorAll('[data-count]').forEach(o => { o.textContent = form.elements[o.dataset.count].checked ? plural(counts[o.dataset.count] ?? 0, 'charge') : t`off`; });
        $('#check-total', form).textContent = t`Flags ${plural(result.total, 'expense')}`;
    };
    const update = () => {
        for (const [, key, , , phrase] of controls) if (key) $(`[data-phrase="${key}"]`, form).textContent = phrase(form.elements[key].value);
        clearTimeout(timer);
        timer = setTimeout(() => attempt(null, preview), 350);
    };
    form.addEventListener('input', update);
    $('[data-defaults]', form).addEventListener('click', () => {
        for (const [code, key] of controls) { form.elements[code].checked = true; if (key) form.elements[key].value = data.defaults[key]; }
        form.elements.nightStart.value = data.defaults.nightStart;
        form.elements.nightEnd.value = data.defaults.nightEnd;
        update();
    });
    handleForm(form, async () => {
        await put('detection', read());
        toast(t`Saved. Your history was checked again.`);
        await dataChanged();
    });
    root.addEventListener('click', event => {
        const button = event.target.closest('[data-unmute]');
        if (button) attempt(button, async () => { await remove(`detection/mutes/${button.dataset.unmute}`); toast(t`That check is on again.`); await refresh(); });
    });
    attempt(null, preview);
}

// ---- categories ----

const kinds = { contains: t`contains`, starts: t`starts with`, exact: t`is exactly` };

function categoryPage(rules) {
    return html`<section><h2>Rules</h2><p>Imported charges get their category from the first rule that fits. The more specific rule wins.</p>
            ${rules.length > 0 && html`<ul class="entries">${rules.map(r => html`<li class="entry"><div class="entry-main plain"><span class="entry-name">Merchant ${kinds[r.matchKind]} <strong>${r.pattern}</strong><small>goes to ${r.category}</small></span></div>
                <button type="button" class="text-button" data-apply="${r.id}">Apply to past charges</button><button type="button" class="text-button" data-remove="${r.id}" aria-label="Delete the rule for ${r.pattern}">Delete</button></li>`)}</ul>`}
            <form id="rule" class="rule-form"><label>Merchant<select name="matchKind">${Object.entries(kinds).map(([value, label]) => html`<option value="${value}">${label}</option>`)}</select></label>
                <label>Text<input name="pattern" required minlength="2" maxlength="200" autocomplete="off" placeholder="uber"></label>
                <label>Category<input name="category" list="rule-categories" required maxlength="100" autocomplete="off"></label><datalist id="rule-categories">${categories().map(c => html`<option value="${c}"></option>`)}</datalist>
                <button type="submit" class="button">Add rule</button>${formProblem}</form></section>
        <section><h2>Rename or merge</h2><p>Changes the category on every expense, limit and rule. Use an existing name to merge the two.</p>
            ${categories().length ? html`<form id="rename" class="rule-form"><label>Category<select name="from">${categories().map(c => html`<option>${c}</option>`)}</select></label><label>New name<input name="to" required maxlength="100" autocomplete="off" list="rule-categories"></label><button type="submit" class="button">Rename</button>${formProblem}</form>`
                : html`<p class="quiet">You have no categories yet.</p>`}</section>`;
}

function readyCategories(root) {
    handleForm($('#rule', root), async values => {
        const { rule, matching } = await post('rules', values);
        toast(matching ? t`Rule added. It fits ${plural(matching, 'past charge')}.` : t`Rule added.`, matching ? { action: t`Apply now`, run: () => attempt(null, () => apply(rule.id)) } : {});
        await refresh();
    });
    const apply = async id => {
        const { changed } = await post(`rules/${id}/apply`);
        toast(changed ? t`${plural(changed, 'charge')} changed.` : t`Every matching charge already has this category.`);
        await dataChanged();
    };
    const rename = $('#rename', root);
    if (rename) handleForm(rename, async values => {
        const { changed } = await post('categories/rename', values);
        toast(t`${plural(changed, 'expense')} now in ${values.to}.`);
        await dataChanged();
    });
    root.addEventListener('click', event => {
        const button = event.target.closest('button');
        if (button?.dataset.apply) attempt(button, () => apply(button.dataset.apply));
        if (button?.dataset.remove) attempt(button, async () => { await remove(`rules/${button.dataset.remove}`); toast(t`Rule deleted.`); await refresh(); });
    });
}

// ---- connection ----

const states = { ok: t`Up to date`, 'token-expired': t`The token has expired`, 'token-rejected': t`The token was refused`, 'upstream-unavailable': t`The other service did not answer`, 'invalid-snapshot': t`The other service sent unreadable data` };

function connectionPage({ connection: c, summary }) {
    const source = html`<a href="https://expenses.micutu.com/" target="_blank" rel="noopener noreferrer">C# Expense Tracker</a>`;
    return html`<section><h2>C# Expense Tracker</h2><p>Reads your planned subscriptions from ${source}, so that they count towards the month-end estimate. Nothing is written there and no expense is created here.</p>
            ${c.connected && html`${facts([[t`Status`, states[c.state] ?? t`Needs a refresh`], [t`Subscriptions`, c.subscriptionCount], [t`Last updated`, c.lastSyncedAt ? dateTime(new Date(c.lastSyncedAt)) : t`never`], [t`Token valid until`, c.tokenExpiresAt ? fullDate(new Date(c.tokenExpiresAt)) : t`unknown`], [t`Per month`, `${amount(summary.monthlyEquivalent)} ${summary.currency}`]])}
                ${summary.alerts.length > 0 && html`<ul class="notices">${summary.alerts.slice(0, 50).map(a => html`<li>${fromServer(a.message)}${a.kind === 'price-increase' && html` <button type="button" class="text-button" data-price="${a.sourceId}">Got it</button>`}</li>`)}</ul>`}
                <div class="actions"><button type="button" class="button" data-sync ${!c.available && html`disabled`}>Update now</button><button type="button" class="button plain danger-text" data-disconnect>Disconnect</button></div>`}</section>
        ${c.available ? html`<section><h2>${c.connected ? t`Replace the token` : t`Connect`}</h2><ol class="plain-list"><li>Open ${source}, sign in and go to the account settings.</li><li>Under “Conectează Finance”, create a read-only token.</li><li>Paste it here. It is stored encrypted and never shown again.</li></ol>
            <form id="connect"><div class="field"><label for="token">Token</label><input id="token" name="token" type="password" autocomplete="off" spellcheck="false" required pattern="fin_[A-Za-z0-9_\\-]{43}" title="It starts with fin_ and has 47 characters" placeholder="fin_…"></div>${formProblem}<div class="actions"><button type="submit" class="button">${c.connected ? t`Replace token` : t`Connect`}</button></div></form></section>`
            : html`<p class="quiet">This connection is not enabled on this server.</p>`}`;
}

function readyConnection(root) {
    const form = $('#connect', root);
    if (form) handleForm(form, async ({ token }) => { await post('integrations/csharp/connect', { token: token.trim() }); toast(t`Connected.`); await refresh(); });
    $('[data-sync]', root)?.addEventListener('click', event => attempt(event.currentTarget, async () => { await post('integrations/csharp/sync'); toast(t`Subscriptions updated.`); await refresh(); }));
    $('[data-disconnect]', root)?.addEventListener('click', async () => {
        if (!await confirmDialog(t`Disconnect?`, t`The copied subscriptions are removed from this account. Revoke the token in C# Expense Tracker as well.`, t`Disconnect`)) return;
        attempt(null, async () => { await remove('integrations/csharp'); toast(t`Disconnected.`); await refresh(); });
    });
    root.addEventListener('click', event => {
        const button = event.target.closest('[data-price]');
        if (button) attempt(button, async () => { await remove(`integrations/csharp/alerts/${encodeURIComponent(button.dataset.price)}`); await refresh(); });
    });
}

// ---- data ----

const dataPage = () => html`<section><h2>Take it with you</h2><p>Everything this account holds, in one JSON file: expenses, income, budgets, goals, alerts, rules and activity. For a spreadsheet, use the CSV export on the <a href="#expenses">expenses page</a>.</p><div class="actions"><a class="button" href="/api/account/export" download>Download everything</a></div></section>
    <section><h2>Start over</h2><p>Erases expenses, income, budgets, goals and alerts. The account, its password and preferences stay.</p><div class="actions"><button type="button" class="button plain danger-text" data-clear>Erase all records</button></div></section>
    <section><h2>Close the account</h2><p>Removes the account and everything in it from the live database at once. Read about backups in the <a href="/privacy">privacy notes</a>.</p><div class="actions"><button type="button" class="button danger" data-delete>Delete account</button></div></section>`;

function readyData(root) {
    $('[data-clear]', root).addEventListener('click', () => confirmIdentity(t`Erase all records?`, html`<p>This cannot be undone. Download your data first if you may need it.</p>`, t`Erase records`, async identity => {
        await post('account/clear', identity); toast(t`All records erased.`); await dataChanged();
    }, { danger: true }));
    $('[data-delete]', root).addEventListener('click', () => confirmIdentity(t`Delete this account?`, html`<p>This cannot be undone. Download your data first if you may need it.</p>`, t`Delete account`, async identity => {
        await post('account/delete', identity); leaveApp('register'); toast(t`The account is gone.`);
    }, { danger: true }));
}

// ---- page ----

const views = { account, security, detection, categories: categoryPage, connection: connectionPage, data: dataPage };
const wiring = { account: readyAccount, security: readySecurity, detection: readyDetection, categories: readyCategories, connection: readyConnection, data: readyData };

export const view = (data, params) => html`${pageHead(t`Settings`)}${tabs('settings', tabOf(params), sections)}${views[tabOf(params)](data)}`;

export function ready(root, data, params) {
    wireReveal(root);
    wiring[tabOf(params)](root, data);
}
