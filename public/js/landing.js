// The presentation page: a statement to try the checks on, and the way into the demo.
import { $, amount, attempt, fill, html, post, ruleNames } from './core.js';
import { severity } from './shared.js';
import { fromServer, t } from './i18n.js';

// Bookmarks from when the application lived on this address.
if (/^#(dashboard|expenses|insights|subscriptions|budgets|import|reports|account|integrations|login|register)\b/.test(location.hash)) location.replace('/app' + location.hash);

try {
    if (localStorage.getItem('signed-in')) document.querySelectorAll('[data-visitor], [data-member]').forEach(item => { item.hidden = 'visitor' in item.dataset; });
} catch { /* Storage can be blocked; the page then greets everybody as a visitor. */ }

document.querySelectorAll('[data-demo]').forEach(button => button.addEventListener('click', () => attempt(button, async () => {
    try {
        await post('guest', { timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone });
    } catch (error) {
        // Somebody already signed in goes straight to their own pages.
        if (error.status !== 409) throw error;
    }
    location.href = '/app';
})));

const form = $('#try'), verdict = $('#verdict');
const { merchant, sum, slider, hour, twice } = form.elements;
const examples = {
    normal: ['Corner Market', 54.2, 18], spike: ['Corner Market', 389, 18], hike: ['Streamly', 15.99, 9],
    twice: ['Luna Bistro', 31.5, 20, true], night: ['Luna Bistro', 31.5, 2], first: ['Nordlicht Audio', 749, 14]
};
let timer, latest = 0;

// The statement is invented, so its categories may be translated too.
const categories = { Groceries: t`Groceries`, 'Eating out': t`Eating out`, Subscriptions: t`Subscriptions`, Shopping: t`Shopping` };
const reason = finding => fromServer(finding.reason.replace(/'([^']+)'/g, (all, name) => `'${categories[name] ?? name}'`));

function show(findings) {
    $('.sum', form).classList.toggle('flagged', findings.length > 0);
    fill(verdict, findings.length
        ? html`<ul>${findings.slice(0, 2).map(f => html`<li>${severity(f.severity)} <strong>${ruleNames[f.ruleCode]}</strong><p>${reason(f)}</p></li>`)}</ul>`
        : html`<p><strong>Nothing odd.</strong> ${amount(sum.valueAsNumber)} at ${merchant.value} fits the rest of this statement.</p>`);
}

async function check() {
    if (!form.checkValidity()) { $('.sum', form).classList.remove('flagged'); fill(verdict, html`<p>Enter an amount between 1 and 5,000.</p>`); return; }
    const request = ++latest;
    verdict.setAttribute('aria-busy', 'true');
    try {
        const { findings } = await post('playground', { merchant: merchant.value, amount: sum.valueAsNumber, hour: Number(hour.value), twice: twice.checked });
        if (request === latest) show(findings);
    } catch (error) {
        if (request === latest) fill(verdict, html`<p>${error.message}</p>`);
    } finally {
        if (request === latest) verdict.removeAttribute('aria-busy');
    }
}

form.addEventListener('submit', event => { event.preventDefault(); check(); });
form.addEventListener('input', event => {
    if (event.target === slider) sum.value = slider.value;
    if (event.target === sum) slider.value = sum.value;
    clearTimeout(timer);
    timer = setTimeout(check, 250);
});
$('.examples').addEventListener('click', event => {
    const example = examples[event.target.closest('[data-example]')?.dataset.example];
    if (!example) return;
    merchant.value = example[0];
    sum.value = example[1];
    slider.value = example[1];
    hour.value = example[2];
    twice.checked = example[3] ?? false;
    clearTimeout(timer);
    check();
});
