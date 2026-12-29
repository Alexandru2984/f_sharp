// Bringing in a bank statement: read the columns, review every row, then save.
import { $, ApiError, api, attempt, clock, confirmDialog, dateTime, fill, formProblem, handleForm, html, isoDate, moneyText, post, remove, saveFile, shortDate, toast } from './core.js';
import { currencyOptions, dataChanged, defaultCurrency, pageHead } from './shared.js';
import { fromServer, plural, t } from './i18n.js';

const columns = [['date', t`Date`, true], ['amount', t`Amount`, true], ['merchant', t`Merchant`], ['currency', t`Currency`], ['category', t`Category`], ['description', t`Note`]];
const aliases = {
    date: ['date', 'data', 'bookingdate', 'transactiondate', 'completeddate', 'datatranzactiei'], amount: ['amount', 'suma', 'valoare', 'value', 'debit'],
    currency: ['currency', 'moneda', 'ccy', 'valuta'], category: ['category', 'categorie'],
    merchant: ['merchant', 'payee', 'magazin', 'beneficiar', 'comerciant', 'name', 'counterparty'], description: ['description', 'descriere', 'details', 'detalii', 'reference', 'note']
};
const dateFormats = [['iso', '2026-11-03'], ['dd/MM/yyyy', t`03/11/2026, day first`], ['MM/dd/yyyy', t`11/03/2026, month first`], ['dd.MM.yyyy', '03.11.2026']];

// The file and its preview live in memory only, never in browser storage.
let draft = null, timer = 0;

const plain = text => text.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^a-z]/g, '');

/** First guesses from the header names and the sample rows; the person confirms them. */
function guess({ headers, sample }) {
    const chosen = {}, taken = new Set();
    for (const [key] of columns) {
        const index = headers.findIndex((h, i) => !taken.has(i) && aliases[key].includes(plain(h)));
        chosen[key] = index;
        if (index >= 0) taken.add(index);
    }
    const values = index => index < 0 ? [] : sample.map(row => row[index]?.trim()).filter(Boolean);
    const dates = values(chosen.date), sums = values(chosen.amount);
    const parts = dates.map(d => d.split('/').map(Number));
    return {
        columns: chosen,
        dateFormat: dates.some(d => /^\d\d\.\d\d\.\d{4}/.test(d)) ? 'dd.MM.yyyy'
            : dates.some(d => d.includes('/')) ? (parts.some(p => p[1] > 12) ? 'MM/dd/yyyy' : 'dd/MM/yyyy') : 'iso',
        decimalSeparator: sums.some(s => /,\d{1,2}$/.test(s)) ? ',' : '.',
        expenseSign: sums.length && sums.filter(s => s.startsWith('-')).length * 2 >= sums.length ? 'negative' : 'positive',
        defaultCurrency: defaultCurrency(), defaultCategory: t`Imported`
    };
}

const chooseFile = () => html`<p class="lead">Export a CSV from your bank and drop it here. You see every row before anything is saved, and you can undo a whole import later.</p>
    <form data-step="file"><label class="drop" for="csv-file"><strong>Choose a CSV file</strong><span>or drop it here. UTF-8, up to 5 MB and 10,000 rows.</span><input id="csv-file" type="file" name="file" accept=".csv,text/csv" required></label>
        ${formProblem}</form>
    <p class="note">No bank export at hand? <button type="button" class="text-button" data-template>Download an example file</button></p>`;

const option = (value, label, selected) => html`<option value="${value}" ${value === selected && html`selected`}>${label}</option>`;

function matchColumns({ file, found, options }) {
    const choice = (name, label, values) => html`<label>${label}<select name="${name}">${values.map(([value, text]) => option(value, text, options[name]))}</select></label>`;
    return html`<p class="lead"><strong>${file.name}</strong> has ${plural(found.totalRows, 'row')}. ${found.remembered ? t`These are the settings you used for this layout last time.` : t`Check that the columns are matched correctly.`}</p>
        <form data-step="columns"><fieldset><legend>Columns</legend><div class="filter-grid">${columns.map(([key, label, required]) => html`<label>${label}${required && t` (required)`}<select name="${key}">
                ${option(-1, required ? t`Choose a column` : t`Not in this file`, options.columns[key])}${found.headers.map((h, i) => option(i, h || t`Column ${i + 1}`, options.columns[key]))}</select></label>`)}</div></fieldset>
            <fieldset><legend>How to read them</legend><div class="filter-grid">${choice('dateFormat', t`Dates look like`, dateFormats)}${choice('decimalSeparator', t`Amounts look like`, [['.', '1,234.56'], [',', '1.234,56']])}
                ${choice('expenseSign', t`Money you spent is`, [['positive', t`a positive amount`], ['negative', t`a negative amount`]])}
                <label>Currency if missing<select name="defaultCurrency">${currencyOptions(options.defaultCurrency)}</select></label>
                <label>Category if missing<input name="defaultCategory" required maxlength="100" value="${options.defaultCategory}"></label></div></fieldset>
            <h2>First rows of the file</h2><div class="scroll" tabindex="0" role="region" aria-label="First rows of the file"><table class="sample-rows"><thead><tr>${found.headers.map((h, i) => html`<th scope="col">${h || t`Column ${i + 1}`}</th>`)}</tr></thead><tbody>${found.sample.map(row => html`<tr>${row.map(cell => html`<td>${cell}</td>`)}</tr>`)}</tbody></table></div>
            ${formProblem}<div class="actions"><button type="submit" class="button">Review the rows</button><button type="button" class="button plain" data-restart>Choose another file</button></div></form>`;
}

const statusNames = { ready: t`New`, duplicate: t`Possible duplicate`, invalid: t`Cannot be read`, ignored: t`Not an expense` };
const rowList = (preview, filter) => {
    const rows = preview.rows.filter(r => filter === 'all' || r.status === filter);
    return html`<table class="stack"><thead><tr><th scope="col">Row</th><th scope="col">Result</th><th scope="col">Expense</th><th scope="col">Amount</th></tr></thead><tbody>${rows.length ? rows.map(r => html`<tr class="is-${r.status}"><th scope="row">${r.rowNumber}</th>
        <td>${statusNames[r.status]}${r.errors.length > 0 && html`<small>${r.errors.map(fromServer).join(' ')}</small>`}</td><td>${r.expense && html`${r.expense.merchant}<small>${shortDate(r.expense.date)}, ${r.expense.category}</small>`}</td><td>${r.expense && moneyText(r.expense.amount, r.expense.currency)}</td></tr>`)
        : html`<tr><td colspan="4">No such rows.</td></tr>`}</tbody></table>`;
};

const selection = (p, skip) => html`<strong>${plural(skip ? p.readyRows : p.batch.validRows, 'expense')}</strong> ${p.totals.map(t => moneyText(skip ? t.readyAmount : t.allAmount, t.currency)).join(', ')}`;

const review = ({ preview: p, file }) => html`<p class="lead">Nothing is saved yet. This is what ${p.batch.fileName} contains.</p>
    <ul class="counts"><li><strong>${p.readyRows}</strong> new</li><li><strong>${p.duplicateRows}</strong> possible duplicates</li><li><strong>${p.batch.invalidRows}</strong> cannot be read</li><li><strong>${p.batch.ignoredRows}</strong> not expenses</li></ul>
    <form data-step="commit"><label class="check"><input type="checkbox" name="skip" checked> Leave out possible duplicates</label>
        <p class="note">A duplicate has the same day, amount, currency, merchant and note as an expense you already have, or as another row.</p>
        <p class="selected" id="csv-selection" aria-live="polite">${selection(p, true)}</p>${formProblem}
        <div class="actions"><button type="submit" class="button">Save these expenses</button>${file && html`<button type="button" class="button plain" data-back>Back to the columns</button>`}<button type="button" class="button plain" data-restart>Cancel</button></div>
        <p class="note" id="csv-expiry" role="status"></p></form>
    <div class="section-head"><h2>Rows</h2><label class="picker">Show<select id="csv-filter">${option('all', t`All`)}${Object.entries(statusNames).map(([value, label]) => option(value, label))}</select></label></div>
    <div id="csv-rows">${rowList(p, 'all')}</div>${p.batch.validRows + p.batch.invalidRows + p.batch.ignoredRows > p.rows.length && html`<p class="note">Showing the first ${p.displayLimit} rows. The counts cover the whole file.</p>`}`;

const receipt = r => html`<p class="figure">${plural(r.importedRows, 'expense')}</p><p class="lead">saved from ${r.fileName}. ${r.skippedDuplicates > 0 && t`${plural(r.skippedDuplicates, 'possible duplicate')} left out.`} Every new charge is being checked now.</p>
    <div class="actions"><a class="button" href="#overview">See the overview</a><a class="button plain" href="#alerts">See the alerts</a><button type="button" class="button plain" data-restart>Import another file</button></div>`;

const wizard = () => draft?.receipt ? receipt(draft.receipt) : draft?.preview ? review(draft) : draft?.found ? matchColumns(draft) : chooseFile();
const stage = () => draft?.receipt ? 3 : draft?.preview ? 2 : draft?.found ? 1 : 0;

const historyItem = b => html`<li class="entry"><div class="entry-main"><time datetime="${b.createdAt}">${shortDate(b.createdAt)}</time><span class="entry-name"><strong>${b.fileName}</strong><small>${
    b.status === 'preview' ? t`${plural(b.validRows, 'expense')} waiting for your decision` : b.status === 'undone' ? t`Undone: ${b.undoDeletedRows} removed, ${b.undoPreservedRows} edited ones kept`
        : t`${plural(b.importedRows, 'expense')} saved, ${b.skippedDuplicates} left out`}</small></span></div>
    ${b.status === 'preview' ? html`<button type="button" class="text-button" data-resume="${b.id}">Continue</button>` : b.status === 'imported' && html`<button type="button" class="text-button" data-undo="${b.id}">Undo</button>`}</li>`;

export const load = (params, signal) => api('imports', { signal });

export function view(history) {
    return html`${pageHead(t`Import a statement`)}
        <ol class="steps">${[t`Choose a file`, t`Match the columns`, t`Review and save`].map(name => html`<li>${name}</li>`)}</ol>
        <div id="csv-wizard">${wizard()}</div>
        <section><h2>Earlier imports</h2><div id="csv-history">${historyList(history)}</div></section>`;
}

const historyList = history => history.length ? html`<ul class="entries">${history.map(historyItem)}</ul>` : html`<p class="quiet">None yet.</p>`;

export function ready(root, initial) {
    let history = initial;
    const place = $('#csv-wizard', root);

    const showHistory = async () => {
        history = await api('imports');
        fill($('#csv-history', root), historyList(history));
    };
    const draw = (focus = true) => {
        clearInterval(timer);
        fill(place, wizard());
        root.querySelectorAll('.steps li').forEach((li, i) => { if (i === stage()) li.setAttribute('aria-current', 'step'); else li.removeAttribute('aria-current'); });
        if (draft?.preview) { expiry(); timer = setInterval(expiry, 15000); }
        wire();
        if (focus) { scrollTo(0, 0); $('h1', root).focus({ preventScroll: true }); }
    };
    const expiry = () => {
        if (!place.isConnected) return clearInterval(timer);
        const left = Date.parse(draft.preview.batch.expiresAt) - Date.now(), skip = $('[name="skip"]', place).checked;
        $('#csv-expiry', place).textContent = left > 0 ? t`This review is kept until ${clock(new Date(draft.preview.batch.expiresAt))}.` : t`This review has expired. Choose the file again.`;
        $('[type="submit"]', place).disabled = left <= 0 || (skip ? draft.preview.readyRows : draft.preview.batch.validRows) === 0;
    };
    const inspect = async file => {
        if (file.size > 5 * 1024 * 1024) throw new ApiError(0, { error: t`This file is larger than 5 MB.` });
        const body = new FormData();
        body.append('file', file);
        body.append('delimiter', 'auto');
        const found = await api('imports/inspect', { method: 'POST', body });
        draft = { file, found, options: found.remembered ?? guess(found) };
        draw();
    };

    function wire() {
        const input = $('#csv-file', place);
        const problem = message => { $('.form-problem', place).textContent = message; };
        input?.addEventListener('change', () => { if (input.files[0]) attempt(input, () => inspect(input.files[0]), problem); });
        const drop = $('.drop', place);
        drop?.addEventListener('dragover', event => { event.preventDefault(); drop.classList.add('over'); });
        drop?.addEventListener('dragleave', () => drop.classList.remove('over'));
        drop?.addEventListener('drop', event => {
            event.preventDefault();
            drop.classList.remove('over');
            if (event.dataTransfer.files[0]) attempt(input, () => inspect(event.dataTransfer.files[0]), problem);
        });
        const matching = $('[data-step="columns"]', place);
        if (matching) handleForm(matching, async values => {
            const chosen = Object.fromEntries(columns.map(([key]) => [key, Number(values[key])]));
            if (chosen.date < 0 || chosen.amount < 0) throw new ApiError(0, { error: t`Choose the date and the amount column.` });
            draft.options = { columns: chosen, delimiter: draft.found.delimiter, dateFormat: values.dateFormat, decimalSeparator: values.decimalSeparator,
                expenseSign: values.expenseSign, defaultCurrency: values.defaultCurrency, defaultCategory: values.defaultCategory.trim() };
            const body = new FormData();
            body.append('file', draft.file);
            body.append('options', JSON.stringify(draft.options));
            draft.preview = await api('imports/preview', { method: 'POST', body });
            draw();
            await showHistory();
        });
        const commit = $('[data-step="commit"]', place);
        if (commit) {
            handleForm(commit, async () => {
                const saved = await post(`imports/${draft.preview.batch.id}/commit`, { skipDuplicates: commit.elements.skip.checked });
                draft = { receipt: saved };
                draw();
                await dataChanged();
            });
            commit.elements.skip.addEventListener('change', () => { fill($('#csv-selection', place), selection(draft.preview, commit.elements.skip.checked)); expiry(); });
            $('#csv-filter', place).addEventListener('change', event => fill($('#csv-rows', place), rowList(draft.preview, event.target.value)));
        }
    }

    root.addEventListener('click', event => {
        const button = event.target.closest('button');
        if (!button) return;
        if (button.matches('[data-template]')) {
            saveFile('expenses-example.csv', 'text/csv;charset=utf-8', `Date,Amount,Currency,Category,Merchant,Description\r\n${isoDate(new Date())},12.50,${defaultCurrency()},Groceries,Sample shop,Replace this example\r\n`);
        }
        if (button.matches('[data-back]')) { draft.preview = null; draw(); }
        if (button.matches('[data-restart]')) attempt(button, async () => {
            const id = draft?.preview?.batch.id;
            draft = null;
            draw();
            if (id) { await remove(`imports/${id}`).catch(error => { if (![404, 410].includes(error.status)) throw error; }); await showHistory(); }
        });
        const { resume, undo } = button.dataset;
        if (resume) attempt(button, async () => { draft = { preview: await api(`imports/${resume}`) }; draw(); });
        if (undo) (async () => {
            const batch = history.find(b => b.id === undo);
            if (!await confirmDialog(t`Undo this import?`, t`The expenses from ${batch.fileName} (${dateTime(batch.createdAt)}) are removed again. The ones you edited since then stay.`, t`Undo import`)) return;
            attempt(button, async () => {
                const result = await post(`imports/${undo}/undo`);
                if (draft?.receipt?.id === undo) draft = null;
                toast(t`${plural(result.undoDeletedRows, 'expense')} removed${result.undoPreservedRows ? t`, ${result.undoPreservedRows} edited kept` : ''}.`);
                await dataChanged();
            });
        })();
    });
    draw(false);
}

/** Nothing of a statement stays behind for the next person on this device. */
export const forget = () => { clearInterval(timer); draft = null; };

