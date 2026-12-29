// Draws the icons, the share image and the screenshots in public/images from the
// running application. Usage: node scripts/render_images.cjs http://127.0.0.1:5188
'use strict';
const fs = require('node:fs');
const { chromium } = require('playwright');

const base = process.argv[2];
if (!base) throw new Error('Pass the address of a local instance.');
const target = 'public/images/';

(async () => {
    const browser = await chromium.launch();
    const page = async options => (await browser.newContext({ reducedMotion: 'reduce', ...options })).newPage();
    const converter = await page({});
    const webp = async (name, png) => {
        const data = await converter.evaluate(async source => {
            const image = new Image();
            image.src = source;
            await image.decode();
            const canvas = Object.assign(document.createElement('canvas'), { width: image.width, height: image.height });
            canvas.getContext('2d').drawImage(image, 0, 0);
            return canvas.toDataURL('image/webp', .86).split(',')[1];
        }, 'data:image/png;base64,' + png.toString('base64'));
        fs.writeFileSync(target + name, Buffer.from(data, 'base64'));
    };

    const logo = fs.readFileSync('public/favicon.svg', 'utf8');
    const icon = await page({});
    // iOS and Android cut their own corners, so their icons fill the square.
    for (const [name, size, background, share] of [['icon-180', 180, '#15171b', 1], ['icon-192', 192, '', 1], ['icon-512', 512, '', 1], ['icon-maskable', 512, '#15171b', .76]]) {
        await icon.setViewportSize({ width: size, height: size });
        await icon.setContent(`<body style="margin:0;height:100vh;display:grid;place-items:center;background:${background || 'transparent'}"><div style="width:${size * share}px;height:${size * share}px">${logo}</div>`);
        await icon.screenshot({ path: `${target}${name}.png`, omitBackground: true });
    }

    for (const { locale, address, folder, title } of [{ locale: 'en-GB', address: '/', folder: '', title: 'Statement, November' }, { locale: 'ro-RO', address: '/ro', folder: 'ro/', title: 'Extras, noiembrie' }]) {
        fs.mkdirSync(target + folder, { recursive: true });
        const card = await page({ viewport: { width: 1200, height: 630 }, bypassCSP: true, locale });
        await card.goto(base + address);
        await card.addStyleTag({ content: `.site-head nav, .actions, .fine, .adjust, .examples, #verdict li + li { display: none !important; }
            .site-head { padding-top: 1.75rem; } .opening { grid-template-columns: 1.1fr 1fr; padding-block: 2.5rem 8rem; } .opening h1 { font-size: 5rem; } .opening .pitch > p { font-size: 1.5rem; } .probe select { appearance: none; border-color: transparent; padding-left: 0; }` });
        await card.evaluate(text => { document.getElementById('sheet-title').textContent = text; return document.fonts.ready; }, title);
        await card.screenshot({ path: `${target}${folder}share.png` });

        for (const theme of ['light', 'dark']) {
            const suffix = theme === 'dark' ? '-dark' : '';
            const app = await page({ viewport: { width: 1280, height: 800 }, colorScheme: theme, locale });
            await app.goto(base + '/app');
            await app.locator('[data-demo]').click();
            await app.locator('.overview .chart svg').waitFor();
            await app.evaluate(() => { document.getElementById('demo-note').hidden = true; document.activeElement.blur(); });
            await app.waitForTimeout(300);
            await webp(`${folder}overview${suffix}.webp`, await app.screenshot());
            await app.setViewportSize({ width: 390, height: 844 });
            await app.evaluate(() => { location.hash = '#alerts'; });
            await app.locator('.alerts .alert').first().waitFor();
            await app.evaluate(() => document.activeElement.blur());
            await app.waitForTimeout(300);
            await webp(`${folder}phone${suffix}.webp`, await app.screenshot());
        }
    }
    await browser.close();
    for (const file of fs.readdirSync(target, { recursive: true })) if (fs.statSync(target + file).isFile()) console.log(file, Math.round(fs.statSync(target + file).size / 1024) + ' KB');
})().catch(error => { console.error(error); process.exitCode = 1; });
