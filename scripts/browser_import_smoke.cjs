'use strict';
// Importing a statement: columns, review, duplicates, undo and what a hostile file can do.
const { browserSuite, password } = require('./browser_app.cjs');

const hostile = '"<img src=x onerror=""document.title=1"">"';
const statement = `Data;Suma;Moneda;Beneficiar;Detalii
03.12.2026;-12,50;RON;${hostile};bon
03.12.2026;-12,50;RON;${hostile};bon
04.12.2026;-1.020,00;EUR;Train;seat
nu e o data;-5,00;RON;Broken;x
05.12.2026;3000,00;RON;Salary;credit
`;
const file = (name, text) => ({ name, mimeType: 'text/csv', buffer: Buffer.from(text) });

browserSuite('import', async ({ base, width, check, app, open, shot }) => {
    const page = await open(), { go, settled, said, sound } = app(page);
    await page.goto(base + '/app#register');
    await page.locator('#username').fill(`import.${width}`);
    await page.locator('#password').fill(password);
    await page.locator('form [type="submit"]').click();
    await page.locator('#codes-saved').check();
    await page.locator('[data-done]').click();
    await go('import');
    await sound('choosing a file', true);

    await page.locator('#csv-file').setInputFiles(file('empty.csv', ''));
    await page.locator('.form-problem:not(:empty)').waitFor();
    await page.locator('#csv-file').setInputFiles(file('statement-<b>.csv', statement));
    await page.locator('[data-step="columns"]').waitFor();
    await sound('matching the columns', true);
    const chosen = name => page.locator(`[data-step="columns"] [name="${name}"]`).inputValue();
    check(await chosen('date') === '0' && await chosen('amount') === '1' && await chosen('currency') === '2' && await chosen('merchant') === '3', 'columns are matched from Romanian headers');
    check(await chosen('dateFormat') === 'dd.MM.yyyy' && await chosen('decimalSeparator') === ',' && await chosen('expenseSign') === 'negative', 'formats are recognised from the rows');
    check(await page.locator('#main img, #main b').count() === 0, 'the file name and its cells stay text');
    await page.locator('[name="defaultCategory"]').fill('Bank');
    await page.locator('[data-step="columns"] [type="submit"]').click();

    await page.locator('[data-step="commit"]').waitFor();
    await sound('reviewing the rows', true);
    await shot(page, 'review');
    const counts = (await page.locator('.counts li').allInnerTexts()).join().replace(/\s+/g, ' ');
    check(counts === '2 new,1 possible duplicates,1 cannot be read,1 not expenses', `every row is accounted for, got: ${counts}`);
    check((await page.locator('#csv-selection').innerText()).startsWith('2 expenses'), 'duplicates are left out at first');
    await page.locator('[name="skip"]').uncheck();
    check((await page.locator('#csv-selection').innerText()).startsWith('3 expenses'), 'and can be included');
    await page.locator('[name="skip"]').check();
    await page.locator('#csv-filter').selectOption('invalid');
    check(await page.locator('#csv-rows tbody tr').count() === 1, 'rows can be filtered by result');
    await page.locator('[data-back]').click();
    check(await chosen('defaultCategory') === 'Bank', 'going back keeps the choices');
    await page.locator('[data-step="columns"] [type="submit"]').click();
    await page.locator('[data-step="commit"] [type="submit"]').click();
    await page.locator('.lead', { hasText: 'saved from' }).waitFor();
    // The page is drawn once more when the new expenses have arrived.
    await page.locator('#csv-history .entry', { hasText: 'left out' }).first().waitFor();
    await settled();
    await sound('the receipt', true);

    await go('expenses');
    check(await page.locator('.entry').count() === 2 && (await page.locator('#main').innerText()).includes('1,020.00'), 'the expenses are there with the right amounts');

    // The layout is remembered, and a file already imported is recognised.
    await go('import');
    await page.locator('[data-restart]').click();
    await page.locator('#csv-file').setInputFiles(file('again.csv', statement));
    await page.locator('.lead', { hasText: 'last time' }).waitFor();
    check(await chosen('defaultCategory') === 'Bank', 'the last choices for this layout are back');
    await page.locator('[data-step="columns"] [type="submit"]').click();
    await page.locator('[data-step="commit"]').waitFor();
    check(await page.locator('[data-step="commit"] [type="submit"]').isDisabled(), 'nothing is left to save a second time');
    await page.locator('[data-restart]').click();
    await page.locator('#csv-file').waitFor();

    // Undo keeps what was edited in the meantime.
    await go('expenses');
    await page.locator('[data-expense]', { hasText: 'Train' }).click();
    await page.locator('#entry-description').fill('edited');
    await page.locator('dialog [type="submit"]').click();
    await said('Changes saved');
    await go('import');
    await page.locator('[data-undo]').click();
    await page.locator('dialog [data-yes]').click();
    await said('1 expense removed, 1 edited kept');
    await settled();
    await sound('earlier imports');

    // A review does not survive signing out on a shared device.
    await page.locator('#csv-file').setInputFiles(file('private.csv', statement));
    await page.locator('[data-step="columns"]').waitFor();
    if (width < 900) { await page.locator('.tabbar [data-do="menu"]').click(); await page.locator('.menu [data-do="sign-out"]').click(); }
    else await page.locator('.rail [data-do="sign-out"]').click();
    await page.locator('h1', { hasText: 'Sign in' }).waitFor();
    check(!(await page.content()).includes('private.csv'), 'nothing of the file stays on the page');
    await page.locator('#username').fill(`import.${width}`);
    await page.locator('#password').fill(password);
    await page.locator('form [type="submit"]').click();
    await page.locator('.page.overview').waitFor();
    await go('import');
    check(await page.locator('#csv-file').count() === 1, 'the next visit starts with a new file');
}).catch(error => { console.error(error); process.exitCode = 1; });
