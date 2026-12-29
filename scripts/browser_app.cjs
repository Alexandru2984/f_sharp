'use strict';
// A throwaway server and one browser context per screen size, shared by the browser suites.
const { chromium } = require('playwright');
const AxeBuilder = require('@axe-core/playwright').default;
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');

const root = path.resolve(__dirname, '..');
const screens = [{ width: 1440, height: 1000 }, { width: 390, height: 844 }, { width: 320, height: 740 }];
const password = 'three quiet otters';

/** What an authenticator app shows for this secret (RFC 6238), computed apart from the server. */
function totp(secret) {
    const bits = [...secret].map(c => 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'.indexOf(c).toString(2).padStart(5, '0')).join('');
    const key = Buffer.from(bits.match(/.{8}/g).map(byte => parseInt(byte, 2)));
    const step = Buffer.alloc(8);
    step.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)));
    const digest = crypto.createHmac('sha1', key).update(step).digest(), offset = digest[19] & 15;
    return String((digest.readUInt32BE(offset) & 0x7fffffff) % 1000000).padStart(6, '0');
}

/** Runs the scenario once per screen size, all at the same time. */
async function browserSuite(name, scenario) {
    const assembly = path.resolve(process.argv[2] || 'src/FinanceAnomalyDetector/bin/Debug/net10.0/FinanceAnomalyDetector.dll');
    const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'finance-browser-'));
    const port = await new Promise(resolve => { const socket = net.createServer(); socket.listen(0, '127.0.0.1', () => { const { port } = socket.address(); socket.close(() => resolve(port)); }); });
    // A name instead of an address, because passkeys belong to a name.
    const base = `http://localhost:${port}`;
    const service = spawn(process.env.DOTNET_BIN || 'dotnet', [assembly], {
        cwd: temp, stdio: 'ignore',
        env: { ...process.env, DB_PATH: path.join(temp, 'test.db'), KEYS_DIR: path.join(temp, 'keys'), PUBLIC_DIR: path.join(root, 'public'), ALLOWED_ORIGINS: base, ASPNETCORE_URLS: base, ADMIN_USERNAME: '', ADMIN_PASSWORD: '', CSHARP_INTEGRATION_ENABLED: 'false' }
    });
    const artifacts = path.join(root, '.artifacts');
    fs.mkdirSync(artifacts, { recursive: true });
    const browsers = [];
    let checks = 0;
    try {
        for (let attempt = 0; ; attempt++) {
            try { if ((await fetch(base + '/health')).ok) break; } catch { /* not listening yet */ }
            if (attempt === 300) throw new Error('The isolated server did not start');
            await new Promise(resolve => setTimeout(resolve, 100));
        }
        const results = await Promise.allSettled(screens.map(async (viewport, index) => {
            const { width } = viewport, errors = [], browser = await chromium.launch();
            browsers.push(browser);
            const check = (value, message) => { assert.ok(value, `${width}px: ${message}`); checks++; };
            const open = async (options = {}) => {
                // Each visitor has an address of its own, so the sign-in limits do not mix.
                const context = await browser.newContext({ viewport, reducedMotion: 'reduce', extraHTTPHeaders: { 'X-Forwarded-For': `203.0.113.${10 + index}` }, ...options });
                context.setDefaultTimeout(45000);
                const page = await context.newPage();
                page.on('pageerror', error => errors.push(error.message));
                // Security policy violations arrive here too. Refused requests are part of the scenarios.
                page.on('console', message => { if (message.type() === 'error' && !/status of 4\d\d/.test(message.text())) errors.push(message.text()); });
                return page;
            };
            const app = page => ({
                settled: () => page.waitForFunction(() => document.getElementById('main').getAttribute('aria-busy') === 'false'),
                async go(address) {
                    await page.evaluate(target => { location.hash = target; }, '#' + address);
                    await page.locator(`.page.${address.split('?')[0]}`).waitFor();
                    await page.waitForFunction(() => document.getElementById('main').getAttribute('aria-busy') === 'false');
                },
                said: text => page.locator('.toast', { hasText: text }).waitFor(),
                async sound(stage, dark = false) {
                    check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${stage} fits the screen`);
                    check(await page.locator('h1').count() === 1, `${stage} has one main heading`);
                    for (const colorScheme of dark ? ['light', 'dark'] : ['light']) {
                        await page.emulateMedia({ colorScheme });
                        const axe = new AxeBuilder({ page });
                        // Only colours differ between the themes.
                        if (colorScheme === 'dark') axe.withRules(['color-contrast']); else axe.withTags(['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa', 'best-practice']);
                        const { violations } = await axe.analyze();
                        check(violations.length === 0, `${stage} (${colorScheme}): ${violations.map(v => `${v.id} at ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`);
                    }
                    await page.emulateMedia({ colorScheme: 'light' });
                }
            });
            const shot = (page, label) => page.screenshot({ path: path.join(artifacts, `${name}-${label}-${width}.png`), fullPage: true });
            const pages = [];
            try {
                await scenario({ base, width, check, app, shot, open: async options => { const page = await open(options); pages.push(page); return page; } });
            } catch (error) {
                await Promise.all(pages.map((page, i) => shot(page, `failure-${i}`).catch(() => {})));
                throw error;
            }
            check(errors.length === 0, 'browser errors: ' + errors.join(' | '));
        }));
        const failed = results.filter(r => r.status === 'rejected');
        if (failed.length) throw new Error(failed.map(r => r.reason.message).join('\n'));
        console.log(`PASS: ${checks} ${name} browser checks at ${screens.map(s => s.width + 'px').join(', ')}`);
    } finally {
        await Promise.all(browsers.map(browser => browser.close()));
        const stopped = new Promise(resolve => service.once('exit', resolve));
        service.kill();
        await stopped;
        fs.rmSync(temp, { recursive: true, force: true });
    }
}

module.exports = { browserSuite, password, totp };
