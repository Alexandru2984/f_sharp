'use strict';
// The public pages and the application as a person uses them, on a desktop and on two phones.
const { browserSuite, password, totp } = require('./browser_app.cjs');

const hostile = '<img src=x onerror="document.title=1">';
const pages = ['overview', 'expenses', 'alerts', 'alerts?tab=dismissed', 'plan', 'recurring', 'reports?tab=month', 'reports?tab=year', 'reports?tab=cashflow', 'reports?tab=merchants',
    'merchant?name=Lidl', 'import', 'settings?tab=account', 'settings?tab=security', 'settings?tab=detection', 'settings?tab=categories', 'settings?tab=connection', 'settings?tab=data'];

async function publicPages({ base, check, app, open, shot }) {
    const page = await open(), { sound } = app(page);
    for (const address of ['/', '/how-it-works', '/privacy', '/docs', '/404-please']) {
        await page.goto(base + address);
        await sound(address, true);
    }
    await page.goto(base + '/');
    await shot(page, 'landing');
    const verdict = page.locator('#verdict'), written = (await verdict.innerText()).trim();
    const example = async (name, expected) => {
        await page.locator(`[data-example="${name}"]`).click();
        await verdict.getByText(expected).first().waitFor();
    };
    await example('normal', 'Nothing odd');
    check(await page.locator('.sum.flagged').count() === 0, 'a normal charge is not marked');
    await example('spike', 'Unusual for the merchant');
    check((await verdict.innerText()).trim() === written, 'the verdict written into the page is what the engine says');
    await example('hike', 'Price increase');
    await example('twice', 'Charged twice');
    await example('night', 'Night charge');
    await example('first', 'Large first charge');
    await page.locator('#try [name="sum"]').fill('0');
    await verdict.getByText('Enter an amount').waitFor();
    await page.goto('about:blank');
    await page.goto(base + '/#budgets');
    await page.waitForURL(/\/app#budgets$/);
    check(await page.locator('h1').innerText() === 'Sign in', 'an old bookmark leads to the sign-in page');
}

async function openDemo({ base, app, open }) {
    const page = await open();
    await page.goto(base + '/');
    await page.locator('[data-demo]').first().click();
    await page.locator('.overview .chart svg').waitFor();
    await app(page).settled();
    return page;
}

async function everyPage(tools) {
    const page = await openDemo(tools), { go, sound } = tools.app(page);
    await tools.shot(page, 'overview');
    for (const address of pages) {
        await go(address);
        await sound(address, true);
    }
}

async function demo(tools) {
    const { width, check, app } = tools, page = await openDemo(tools), { go, settled, said } = app(page);

    // Text a person types is always shown as text.
    await go('overview');
    await page.keyboard.press('n');
    await page.locator('#entry-amount').fill('12.50');
    await page.locator('#entry-merchant').fill(hostile);
    await page.locator('#entry-category').fill(hostile);
    await page.locator('#entry-description').fill(hostile);
    await page.locator('dialog [type="submit"]').click();
    await said('Added 12.50');
    for (const address of ['overview', 'expenses', 'reports?tab=merchants', `merchant?name=${encodeURIComponent(hostile)}`, 'settings?tab=categories']) {
        await go(address);
        if (!address.startsWith('settings')) await page.locator('#main', { hasText: '<img src=x' }).waitFor();
        check(await page.locator('#main img').count() === 0, `${address} does not turn it into markup`);
    }

    // Quick entry knows the usual category and currency.
    await page.keyboard.press('Control+k');
    await page.locator('#search-text').fill('18.40 lidl');
    await page.keyboard.press('Enter');
    check(await page.locator('#entry-merchant').inputValue() === 'Lidl' && await page.locator('#entry-category').inputValue() === 'Groceries', 'quick entry fills in what is known');
    await page.locator('dialog [type="submit"]').click();
    await said('Added 18.40');
    await page.keyboard.press('Control+k');
    await page.locator('#search-text').fill('netfl');
    await page.keyboard.press('Enter');
    await page.locator('.page.merchant h1', { hasText: 'Netflix' }).waitFor();

    // Alerts can be dismissed, put back and stopped for a merchant.
    await go('alerts');
    const cards = page.locator('.alert'), before = await cards.count();
    check(before >= 5, 'the sample data contains surprises');
    await cards.first().locator('[data-act="resolve"]').click();
    await said('Dismissed');
    await page.waitForFunction(count => document.querySelectorAll('.alert').length === count, before - 1);
    await page.locator('.toast button').click();
    await page.waitForFunction(count => document.querySelectorAll('.alert').length === count, before);
    await page.locator('.alert', { hasText: 'Charged twice' }).locator('[data-act="mute"]').click();
    await said('is off for TechWorld');
    await go('settings?tab=detection');
    await page.locator('[data-unmute]').click();
    await said('on again');
    await page.locator('[name="SUB_HIKE"]').uncheck();
    await page.locator('[data-count="SUB_HIKE"]', { hasText: 'off' }).waitFor();
    await page.locator('#checks [type="submit"]').click();
    await said('Saved');
    await go('alerts');
    check(await page.locator('.alert', { hasText: 'Price increase' }).count() === 0, 'a check that is off finds nothing');

    // Filters, several expenses at once, and undo after deleting.
    await go('expenses');
    await page.locator('.search-line input').fill('lidl');
    await page.locator('.search-line button').click();
    await page.locator('.active-filters').waitFor();
    await settled();
    check((await page.locator('.entry strong').allInnerTexts()).every(name => name === 'Lidl'), 'search finds only the merchant');
    await page.locator('[data-select]').click();
    await page.locator('[name="pick"]').nth(0).check();
    await page.locator('[name="pick"]').nth(1).check();
    await page.locator('[data-bulk="categorize"]').click();
    await page.locator('#bulk-category').fill('Household');
    await page.locator('dialog [type="submit"]').click();
    await said('2 expenses moved to Household');
    await settled();
    const total = await page.locator('.list-head p').first().innerText();
    await page.locator('[data-expense]').first().click();
    await page.locator('dialog [data-delete]').click();
    await said('Deleted');
    await page.locator('.toast button').click();
    await page.waitForFunction(text => document.querySelector('.list-head p').innerText === text, total);

    // Planning and reports.
    await go('plan');
    await page.locator('[data-idea]').first().click();
    await page.locator('dialog [type="submit"]').click();
    await said('saved');
    await page.locator('[data-goal-act="add"]').first().click();
    await page.locator('#goal-amount').fill('50');
    await page.locator('dialog [type="submit"]').click();
    await said('updated');
    await go('reports?tab=year');
    const day = page.locator('[data-day]').last(), date = await day.getAttribute('data-day');
    await day.click();
    await page.waitForFunction(value => location.hash.includes(`from=${value}`), date);
    await settled();
    check(await page.locator('.entry').count() > 0, 'a day in the calendar opens its expenses');

    // The chosen theme stays after a reload.
    await go('settings?tab=account');
    await page.locator('[data-theme-choice="dark"]').click();
    await page.reload();
    await settled();
    check(await page.evaluate(() => document.documentElement.dataset.theme) === 'dark', 'the theme is remembered');
    if (width < 900) {
        await page.locator('.tabbar [data-do="menu"]').click();
        await page.locator('.menu a', { hasText: 'Recurring' }).click();
        await page.locator('.page.recurring').waitFor();
        check(await page.locator('dialog[open]').count() === 0, 'the menu closes after a choice');
    }
    return page;
}

async function account({ base, width, check, app, open }, page) {
    const { go, settled, said, sound } = app(page), name = `person.${width}`;
    await go('settings');
    await page.locator('#claim-name').fill(name);
    await page.locator('#claim-password').fill(password);
    await page.locator('#claim [type="submit"]').click();
    await page.locator('#codes-saved').waitFor();
    const codes = await page.locator('.codes code').allInnerTexts();
    check(codes.length === 8, 'eight recovery codes are shown');
    await page.keyboard.press('Escape');
    check(await page.locator('#codes-saved').isVisible(), 'the codes cannot be closed by accident');
    await sound('recovery codes');
    await page.locator('#codes-saved').check();
    await page.locator('[data-done]').click();
    check(await page.locator('h1').innerText() === 'Your statement is empty', 'the new account starts empty');

    await go('settings?tab=security');
    await page.locator('[data-act="second-step-on"]').click();
    await page.locator('#confirm-password').fill('not the password');
    await page.locator('dialog [type="submit"]').click();
    await page.locator('dialog .form-problem', { hasText: 'incorrect' }).waitFor();
    await page.locator('#confirm-password').fill(password);
    await page.locator('dialog [type="submit"]').click();
    const secret = (await page.locator('.secret').innerText()).replaceAll(' ', '');
    check(await page.locator('.qr path').count() === 1, 'the QR code is drawn');
    await page.locator('#first-code').fill(totp(secret));
    await page.locator('dialog:has(#first-code) [type="submit"]').click();
    await page.locator('#codes-saved').check();
    const [code, spare] = await page.locator('.codes code').allInnerTexts();
    await page.locator('[data-done]').click();
    await page.locator('[data-act="second-step-off"]').waitFor();
    await sound('security with two-step sign-in');

    // Signing in on another device needs a second step; a recovery code can stand in.
    const other = await open(), second = app(other);
    await other.goto(base + '/app');
    await second.sound('sign in', true);
    await other.locator('#username').fill(name);
    await other.locator('#password').fill(password);
    await other.locator('form [type="submit"]').click();
    await other.locator('#code').fill('000000');
    await other.locator('form [type="submit"]').click();
    await other.locator('.form-problem:not(:empty)').waitFor();
    await other.locator('#code').fill(code);
    await other.locator('form [type="submit"]').click();
    await other.locator('.page.overview').waitFor();
    await go('overview');
    await go('settings?tab=security');
    await page.locator('[data-session]').first().click();
    await said('signed out');
    await other.evaluate(() => { location.hash = '#expenses'; });
    await other.locator('h1', { hasText: 'Sign in' }).waitFor();
    check(await other.locator('.rail').isHidden(), 'a session ended elsewhere shows nothing more');

    // Deleting needs the password and a code again.
    await go('settings?tab=data');
    await page.locator('[data-delete]').click();
    await page.locator('#confirm-password').fill(password);
    await page.locator('#confirm-code').fill(spare);
    await page.locator('dialog [type="submit"]').click();
    await page.locator('h1', { hasText: 'Create an account' }).waitFor();
    await sound('create an account', true);
    await other.locator('#username').fill(name);
    await other.locator('#password').fill(password);
    await other.locator('form [type="submit"]').click();
    await other.locator('.form-problem:not(:empty)').waitFor();
    check(await other.locator('#code').count() === 0, 'a deleted account cannot sign in');
}

/** A virtual authenticator answers as a phone with a fingerprint would. */
async function passkeys({ base, width, check, app, open }) {
    const page = await open(), { go, said, sound } = app(page);
    const browser = await page.context().newCDPSession(page);
    await browser.send('WebAuthn.enable');
    const { authenticatorId } = await browser.send('WebAuthn.addVirtualAuthenticator', { options: {
        protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true } });
    const keys = async () => (await browser.send('WebAuthn.getCredentials', { authenticatorId })).credentials;
    const verified = isUserVerified => browser.send('WebAuthn.setUserVerified', { authenticatorId, isUserVerified });
    const signOut = async () => { await page.evaluate(() => fetch('/api/logout', { method: 'POST' })); await page.goto(base + '/app'); await page.locator('h1', { hasText: 'Sign in' }).waitFor(); };

    await page.goto(base + '/app#register');
    await page.locator('#username').fill(`keys.${width}`);
    await page.locator('#password').fill(password);
    await page.locator('form [type="submit"]').click();
    await page.locator('#codes-saved').check();
    await page.locator('[data-done]').click();

    // Adding one needs the password.
    await go('settings?tab=security');
    await page.locator('[data-act="add-passkey"]').click();
    check(await page.locator('[data-with-passkey]').count() === 0, 'an account without passkeys is asked for its password');
    await page.locator('#confirm-password').fill('not the password');
    await page.locator('dialog [type="submit"]').click();
    await page.locator('dialog .form-problem', { hasText: 'incorrect' }).waitFor();
    await page.locator('#passkey-name').fill('My <b>phone</b>');
    await page.locator('#confirm-password').fill(password);
    await page.locator('dialog [type="submit"]').click();
    await said('Passkey added');
    await page.locator('.entry strong', { hasText: 'My <b>phone</b>' }).waitFor();
    await page.locator('[data-passkey]').waitFor();
    check((await keys()).length === 1 && (await keys())[0].isResidentCredential, 'the device holds one discoverable key');
    await sound('security with a passkey', true);

    // It signs in without a name, a password or a code, but only for a person the device knows.
    await signOut();
    await verified(false);
    await page.locator('[data-passkey]').click();
    await page.locator('.form-problem', { hasText: 'No passkey was used' }).waitFor();
    await verified(true);
    await page.locator('[data-passkey]').click();
    await page.locator('h1', { hasText: 'Your statement is empty' }).waitFor();

    // It confirms in place of the password, also for a new one. The same device is not added twice.
    await go('settings?tab=security');
    await page.locator('[data-act="add-passkey"]').click();
    await sound('confirming with a passkey');
    await page.locator('[data-with-passkey]').click();
    await page.locator('dialog .form-problem', { hasText: 'already has a passkey' }).waitFor();
    await page.locator('dialog .button[data-close]').click();
    await page.locator('#new-password').fill('four calm green otters');
    await page.locator('#password [type="submit"]').click();
    await said('Password changed');
    await page.locator('.entry', { hasText: 'Signed in with a passkey' }).waitFor();

    // A removed key stops working even if the device still has it.
    const [key] = await keys();
    await page.locator('[data-passkey]').click();
    await page.locator('dialog [data-yes]').click();
    await said('Passkey removed');
    if ((await keys()).length === 0) await browser.send('WebAuthn.addCredential', { authenticatorId, credential: key });
    await signOut();
    await page.locator('[data-passkey]').click();
    await page.locator('.form-problem', { hasText: 'not accepted' }).waitFor();
    await page.locator('#username').fill(`keys.${width}`);
    await page.locator('#password').fill('four calm green otters');
    await page.locator('form [type="submit"]').click();
    await page.locator('h1', { hasText: 'Your statement is empty' }).waitFor();
}

/** The same pages in Romanian: chosen by the browser, kept by the person, with no English left. */
async function romanian({ base, check, open, app, shot }) {
    const page = await open({ locale: 'ro-RO' });
    const { go, settled, sound } = app(page);
    const inRomanian = async stage => {
        const english = await page.evaluate(() => {
            const word = /(?<!\p{L})(the|your|you|and|with|this|of|for|from|every|it|to|at|not|no|charges?|merchants?)(?!\p{L})/iu;
            const texts = [...document.querySelectorAll('[aria-label], [placeholder], [title]')].flatMap(e => ['aria-label', 'placeholder', 'title'].map(name => e.getAttribute(name)));
            const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
            while (walker.nextNode()) if (!walker.currentNode.parentElement.closest('datalist, [lang="en"]')) texts.push(walker.currentNode.data);
            return texts.filter(text => text && word.test(text)).map(text => text.trim());
        });
        check(english.length === 0, `${stage} has English text: ${english.slice(0, 5).join(' | ')}`);
    };
    await page.goto(base + '/ro');
    await page.locator('[data-example="twice"]').click();
    await page.locator('#verdict', { hasText: 'Luna Bistro a încasat 31,50 de două ori în 10 min.' }).waitFor();
    await inRomanian('presentation');
    await sound('Romanian presentation', true);
    for (const address of ['/ro/cum-verificam', '/ro/confidentialitate']) { await page.goto(base + address); await inRomanian(address); await sound(address); }

    await page.goto(base + '/app');
    await page.locator('h1', { hasText: 'Intră în cont' }).waitFor();
    await inRomanian('sign-in');
    await sound('Romanian sign-in');
    await page.locator('#username').fill('nimeni');
    await page.locator('#password').fill('parola gresita aici');
    await page.locator('form [type="submit"]').click();
    await page.locator('.form-problem', { hasText: 'Numele sau parola nu sunt corecte' }).waitFor();
    await page.locator('[data-demo]').click();
    await page.locator('.overview .chart svg').waitFor();
    check(/^\p{Lu}\p{Ll}+ până acum$/u.test(await page.locator('h1').textContent()), 'a month begins with a capital in a heading');
    check(/^\d(\.\d{3})?,\d\d RON$|^\d{1,3}(\.\d{3})*,\d\d RON$/.test((await page.locator('.figure').textContent()).trim()), 'amounts are written the Romanian way');
    for (const address of ['overview', 'expenses', 'alerts', 'plan', 'recurring', 'reports?tab=month', 'reports?tab=year', 'reports?tab=cashflow', 'reports?tab=merchants', 'merchant?name=Lidl', 'import',
        'settings?tab=security', 'settings?tab=detection', 'settings?tab=categories', 'settings?tab=connection', 'settings?tab=data', 'settings?tab=account']) {
        await go(address);
        await inRomanian(address);
        check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${address} in Romanian fits the screen`);
    }
    await shot(page, 'romanian');

    // The choice of a person is stronger than the browser and stays.
    await page.locator('[data-language="en"]').click();
    await page.locator('h1', { hasText: 'Settings' }).waitFor();
    await page.reload();
    await settled();
    check(await page.evaluate(() => document.documentElement.lang) === 'en' && await page.locator('h1').textContent() === 'Settings', 'the chosen language stays');
    await page.goto(base + '/');
    await page.locator('a[data-language="ro"]').click();
    await page.waitForURL(base + '/ro');
    await page.goto(base + '/app');
    await page.locator('h1', { hasText: 'până acum' }).waitFor();
}

browserSuite('product', async tools => {
    await Promise.all([publicPages(tools), everyPage(tools), romanian(tools), passkeys(tools), demo(tools).then(page => account(tools, page))]);
}).catch(error => { console.error(error); process.exitCode = 1; });
