// The signed-in application: navigation, session and the search box.
import { $, ApiError, api, attempt, closeDialogs, fill, html, icon, onSignedOut, openDialog, post, put } from './core.js';
import { connectRouter, link, loadLists, pageHead, session } from './shared.js';
import { expenseDialog, parseQuickEntry } from './entry.js';
import * as access from './access.js';
import * as overview from './overview.js';
import * as expenses from './expenses.js';
import * as alerts from './alerts.js';
import * as plan from './plan.js';
import * as recurring from './recurring.js';
import * as reports from './reports.js';
import * as merchant from './merchant.js';
import * as importer from './importer.js';
import * as settings from './settings.js';
import { chooseLanguage, language, plural, t, translatePage } from './i18n.js';

const pages = { overview, expenses, alerts, plan, recurring, reports, merchant, import: importer, settings };
const visitorPages = { login: access.login, register: access.register, recover: access.recover };
// Links and bookmarks from before the redesign.
const renamed = { dashboard: 'overview', insights: 'reports', subscriptions: 'recurring', budgets: 'plan', integrations: 'settings', account: 'settings' };

const destinations = [
    ['overview', t`Overview`, 'overview'], ['expenses', t`Expenses`, 'list'], ['alerts', t`Alerts`, 'flag'], ['plan', t`Budgets and goals`, 'plan'],
    ['recurring', t`Recurring`, 'loop'], ['reports', t`Reports`, 'bars'], ['import', t`Import`, 'import'], ['settings', t`Settings`, 'settings']
];

const main = $('#main');
let controller, current = '';

const signedOut = () => !session.me;

function address() {
    const [name, query] = location.hash.slice(1).split('?');
    return { name: renamed[name] ?? name, params: new URLSearchParams(query) };
}

function go(page, params) {
    const target = link(page, params);
    if (location.hash === target) return refresh();
    location.hash = target;
}

function markNavigation(name) {
    document.querySelectorAll('[data-nav]').forEach(item => {
        if (item.dataset.nav === name) item.setAttribute('aria-current', 'page'); else item.removeAttribute('aria-current');
    });
}

export function showAlertCount(count) {
    session.alertCount = count;
    document.querySelectorAll('[data-alert-count]').forEach(badge => {
        badge.textContent = count > 99 ? '99+' : count;
        badge.hidden = count === 0;
    });
}

async function show({ keepPosition = false } = {}) {
    let { name, params } = address();
    const set = signedOut() ? visitorPages : pages;
    if (!set[name]) { name = signedOut() ? 'login' : 'overview'; params = new URLSearchParams(); }
    const page = set[name];
    controller?.abort();
    const { signal } = controller = new AbortController();
    document.body.dataset.signedIn = !signedOut();
    markNavigation(name);
    main.setAttribute('aria-busy', 'true');
    const root = document.createElement('div');
    root.className = `page ${name}`;
    try {
        if (params.get('currency')) session.currency = params.get('currency');
        const data = await page.load?.(params, signal);
        if (signal.aborted) return;
        fill(root, page.view(data, params));
        main.replaceChildren(root);
        page.ready?.(root, data, params);
        $('#currency-picker', root)?.addEventListener('change', event => { session.currency = event.target.value; params.delete('currency'); refresh(); });
    } catch (error) {
        if (error.name === 'AbortError' || signal.aborted || signedOut()) return;
        if (!(error instanceof ApiError)) console.error(error);
        fill(root, html`${pageHead(t`This page did not load`)}<p>${error instanceof ApiError ? error.message : t`Something went wrong while showing this page.`}</p>
            <div class="actions"><button type="button" class="button" data-retry>Try again</button></div>`);
        main.replaceChildren(root);
        $('[data-retry]', root).addEventListener('click', () => show());
    } finally {
        if (!signal.aborted) main.setAttribute('aria-busy', 'false');
    }
    const heading = $('h1', root);
    document.title = `${heading?.textContent.trim() ?? 'Finance'} · Finance Anomaly Detector`;
    if (!keepPosition) {
        scrollTo(0, 0);
        // Screen readers announce the new page; the first load keeps the browser's own focus.
        if (current) heading?.focus({ preventScroll: true });
    }
    current = name;
}

const refresh = () => show({ keepPosition: true });
connectRouter({ go, refresh, showAlertCount, enter, leave });

// Replacing the address fires no hashchange, which would close a dialog opened
// right after, and Back does not return to the form or to a private page.
async function replacePage(target) {
    history.replaceState(null, '', '#' + target);
    await show();
}

/** After signing in, by whichever way. */
async function enter(target = 'overview') {
    await loadSession();
    await replacePage(target);
}

function leave(target = 'login') {
    Object.assign(session, { me: null, currency: '', currencies: [], merchants: [] });
    try { localStorage.removeItem('signed-in'); } catch { /* optional */ }
    importer.forget();
    closeDialogs();
    main.replaceChildren();
    replacePage(target);
}

async function loadSession() {
    session.me = await api('me');
    try { localStorage.setItem('signed-in', '1'); } catch { /* optional */ }
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    if (!session.me.timeZone && zone) {
        await put('preferences', { timeZone: zone, currency: session.me.currency }).then(saved => { session.me.timeZone = saved.timeZone; }, () => {});
    }
    fill($('#account-name'), html`${session.me.guest ? t`Demo visitor` : session.me.username}`);
    fill($('#demo-note'), session.me.guest ? html`<p>This is a demo with sample data. It is erased ${eraseTime(session.me.expiresAt)}.</p><a class="button small" href="#settings">Keep it with an account</a>` : html``);
    $('#demo-note').hidden = !session.me.guest;
    await loadLists();
    showAlertCount((await api('anomalies')).length);
}

const eraseTime = expires => {
    const hours = Math.round((new Date(expires) - Date.now()) / 36e5);
    return hours > 1 ? t`in ${plural(hours, 'hour')}` : t`within the hour`;
};

// ---- search and quick actions ----

function openSearch() {
    if (signedOut() || $('dialog[open]')) return;
    const dialog = openDialog(t`Search or add`, html`<input id="search-text" type="search" autocomplete="off" spellcheck="false" role="combobox" aria-expanded="true" aria-controls="search-results"
        aria-label="Search pages and merchants, or type an amount and a merchant" placeholder="Try “12.50 Lidl” or a merchant">
        <ul id="search-results" role="listbox" aria-label="Results"></ul>`);
    dialog.classList.add('search');
    const input = $('input', dialog), list = $('ul', dialog);
    let results = [], active = 0;
    const update = () => {
        const text = input.value.trim(), needle = text.toLowerCase();
        const quick = parseQuickEntry(text);
        results = [
            quick && { icon: 'plus', name: t`Add ${quick.amount} ${quick.currency} at ${quick.merchant}`, note: quick.category, run: () => expenseDialog(quick, { focus: quick.category ? 'entry-amount' : 'entry-category' }) },
            ...destinations.filter(([, label]) => label.toLowerCase().includes(needle)).map(([id, label, symbol]) => ({ icon: symbol, name: label, run: () => go(id) })),
            ...(needle ? session.merchants.filter(m => m.merchant.toLowerCase().includes(needle)).slice(0, 6) : [])
                .map(m => ({ icon: 'list', name: m.merchant, note: plural(m.count, 'charge'), run: () => go('merchant', { name: m.merchant }) })),
            needle && !quick && { icon: 'search', name: t`Find “${text}” in expenses`, run: () => go('expenses', { search: text }) }
        ].filter(Boolean);
        active = 0;
        draw();
    };
    const draw = () => {
        fill(list, html`${results.map((r, i) => html`<li role="option" id="result-${i}" data-index="${i}" aria-selected="${String(i === active)}">${icon(r.icon)}<span>${r.name}</span><small>${r.note}</small></li>`)}`);
        input.setAttribute('aria-activedescendant', results.length ? `result-${active}` : '');
        $(`#result-${active}`, list)?.scrollIntoView({ block: 'nearest' });
    };
    const choose = index => { const result = results[index]; if (result) { dialog.close(); result.run(); } };
    input.addEventListener('input', update);
    input.addEventListener('keydown', event => {
        if (event.key === 'Enter') { event.preventDefault(); choose(active); }
        const move = { ArrowDown: 1, ArrowUp: -1 }[event.key];
        if (move && results.length) { event.preventDefault(); active = (active + move + results.length) % results.length; draw(); }
    });
    list.addEventListener('click', event => choose(Number(event.target.closest('li')?.dataset.index ?? -1)));
    update();
    input.focus();
}

function openMenu() {
    const dialog = openDialog(t`Menu`, html`<ul class="menu">${destinations.filter(([id]) => !['overview', 'expenses', 'alerts'].includes(id))
        .map(([id, label, symbol]) => html`<li><a href="#${id}" data-close>${icon(symbol)}${label}</a></li>`)}
        <li><button type="button" data-do="theme">${icon('theme')}Switch light and dark</button></li>
        <li><button type="button" data-do="sign-out">${icon('leave')}Sign out</button></li></ul>`);
    dialog.classList.add('from-below');
}

function switchTheme() {
    const root = document.documentElement;
    const dark = root.dataset.theme ? root.dataset.theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
    root.dataset.theme = dark ? 'light' : 'dark';
    try { localStorage.setItem('theme', root.dataset.theme); } catch { /* applies to this visit only */ }
}

const commands = {
    add: () => expenseDialog(),
    search: openSearch,
    menu: openMenu,
    theme: switchTheme,
    'sign-out': button => attempt(button, async () => { await post('logout'); leave(); }),
    skip: () => { main.focus(); main.scrollIntoView(); }
};

document.addEventListener('click', event => {
    const button = event.target.closest('[data-do]');
    if (!button || !commands[button.dataset.do]) return;
    event.preventDefault();
    commands[button.dataset.do](button);
});

document.addEventListener('click', event => {
    const wanted = event.target.closest('[data-language]')?.dataset.language;
    if (wanted && wanted !== language) chooseLanguage(wanted);
});

document.addEventListener('keydown', event => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') { event.preventDefault(); openSearch(); return; }
    const typing = event.target.closest('input, select, textarea, dialog, [contenteditable]');
    if (typing || event.ctrlKey || event.metaKey || event.altKey || signedOut()) return;
    if (event.key === 'n') { event.preventDefault(); expenseDialog(); }
    if (event.key === '/') { event.preventDefault(); openSearch(); }
});

addEventListener('hashchange', () => { closeDialogs(); show(); });
onSignedOut(() => { if (session.me) leave(); });

// ---- start ----

translatePage(document.body);

try {
    await loadSession();
} catch (error) {
    if (error.status !== 401) {
        fill(main, html`<div class="page">${pageHead(t`The service cannot be reached`)}<p>${error.message}</p><div class="actions"><a class="button" href="/app">Try again</a></div></div>`);
        throw error;
    }
}
await show();
document.documentElement.dataset.ready = 'true';
