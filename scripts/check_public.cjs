'use strict';
// Static checks of the public files: metadata, links, scripts, translations and the API reference.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const SwaggerParser = require('@apidevtools/swagger-parser');
const { interfaceTexts, serverTexts } = require('./texts.cjs');

const read = file => fs.readFileSync(file, 'utf8');
const site = 'https://f.micutu.com';
const indexed = { '/': 'index.html', '/how-it-works': 'how-it-works.html', '/privacy': 'privacy.html', '/docs': 'docs.html',
    '/ro': 'ro/index.html', '/ro/cum-verificam': 'ro/how-it-works.html', '/ro/confidentialitate': 'ro/privacy.html' };
const documents = [...Object.values(indexed), 'app.html', '404.html'];

function served(address) {
    const file = { ...indexed, '/app': 'app.html' }[address] ?? address.slice(1);
    return fs.existsSync(path.join('public', file));
}

(async () => {
    const spec = await SwaggerParser.validate('public/openapi.yaml');
    // Every route of the application is documented, and nothing else is.
    const source = read('src/FinanceAnomalyDetector/Program.fs');
    const names = route => route.replace(/%[is]|\{[^}]+\}/g, '{}');
    const routes = [...source.matchAll(/routef? "(\/(?:api\/|health)[^"]*)"/g)].map(match => names(match[1]));
    assert.ok(routes.length > 60, 'the route list was not found');
    assert.deepEqual([...new Set(routes)].sort(), Object.keys(spec.paths).map(names).sort());

    const titles = new Set(), descriptions = new Set();
    for (const file of documents) {
        const text = read('public/' + file);
        assert.doesNotMatch(text, /\sstyle="|<style|\son[a-z]+="|<script(?![^>]*\ssrc=|\stype="application\/ld\+json")/, `${file} has inline code, which the security policy blocks`);
        assert.equal((text.match(/<h1/g) ?? []).length, 1, `${file} needs exactly one h1`);
        for (const [, address] of text.matchAll(/(?:href|src|srcset)="(\/[^"#?]*)/g)) assert.ok(served(address), `${file} links to ${address}`);
        const title = text.match(/<title>([^<]+)</)[1];
        assert.ok(!titles.has(title), `duplicate title: ${title}`);
        titles.add(title);
    }
    for (const [address, file] of Object.entries(indexed)) {
        const text = read('public/' + file), description = text.match(/<meta name="description" content="([^"]+)"/)[1];
        assert.ok(description.length >= 50 && description.length <= 165, `${file}: description has ${description.length} characters`);
        assert.ok(!descriptions.has(description));
        descriptions.add(description);
        assert.ok(text.includes(`<link rel="canonical" href="${site}${address}">`), `${file}: canonical address`);
        assert.ok(text.includes(`<meta property="og:image" content="${site}/images/${file.startsWith('ro/') ? 'ro/' : ''}share.png">`), `${file}: share image`);
        // Both versions name each other and themselves.
        const other = file.startsWith('ro/') ? file.slice(3) : 'ro/' + file;
        if (Object.values(indexed).includes(other)) {
            const versions = { en: file.startsWith('ro/') ? other : file, ro: file.startsWith('ro/') ? file : other };
            for (const [code, own] of Object.entries({ ...versions, 'x-default': versions.en })) {
                const target = Object.keys(indexed).find(key => indexed[key] === own);
                assert.ok(text.includes(`<link rel="alternate" hreflang="${code}" href="${site}${target}">`), `${file}: ${code} version`);
            }
            assert.match(text, file.startsWith('ro/') ? /<html lang="ro">/ : /<html lang="en">/);
        }
        assert.ok(read('public/sitemap.xml').includes(`<loc>${site}${address}</loc>`), `${file} is missing from the sitemap`);
    }
    for (const file of ['app.html', '404.html']) assert.match(read('public/' + file), /<meta name="robots" content="noindex">/);
    for (const [address, file] of [['/', 'index.html'], ['/ro', 'ro/index.html']]) {
        const structured = read('public/' + file).match(/<script type="application\/ld\+json"[^>]*>([\s\S]*?)<\/script>/);
        assert.equal(JSON.parse(structured[1]).url, site + address);
    }

    const manifest = JSON.parse(read('public/manifest.json'));
    assert.ok(served(manifest.start_url));
    for (const icon of manifest.icons) assert.ok(served(icon.src), icon.src);
    assert.match(read('public/robots.txt'), /Disallow: \/api\//);

    // Every text people can see has a translation with the same values, and nothing is left over.
    globalThis.document = { documentElement: { lang: 'en' } };
    const load = file => import('data:text/javascript;charset=utf-8,' + encodeURIComponent(read(file)));
    const { eachText, keyOf } = await load('public/js/i18n.js'), romanian = await load('public/js/ro.js');
    const values = text => (text.match(/\{\d\}/g) ?? []).sort().join();
    const scripts = fs.readdirSync('public/js').filter(file => !['i18n.js', 'ro.js', 'theme.js'].includes(file)).map(file => read('public/js/' + file));
    const { texts, nouns } = interfaceTexts(scripts, read('public/app.html'), eachText, keyOf);
    const answers = serverTexts(fs.readdirSync('src/FinanceAnomalyDetector').filter(file => file.endsWith('.fs')).map(file => read('src/FinanceAnomalyDetector/' + file)));
    for (const [name, needed, own] of [['texts', texts, romanian.texts], ['nouns', nouns, romanian.nouns], ['server', answers, romanian.server]]) {
        assert.deepEqual([...needed].filter(text => !Object.hasOwn(own, text)), [], `ro.js, ${name}: missing`);
        assert.deepEqual(Object.keys(own).filter(text => !needed.has(text) && !text.startsWith('/')), [], `ro.js, ${name}: not used`);
        if (name !== 'nouns') for (const [text, translation] of Object.entries(own)) assert.equal(values(translation), text === '{0} not found' ? '' : values(text), `ro.js: ${text}`);
    }
    for (const [address, own] of Object.entries(romanian.texts)) if (address.startsWith('/')) assert.ok(served(address) && served(own), `ro.js: ${address}`);

    // Reporters ignore an expired security.txt. The weekly run fails a month before that.
    const expires = Date.parse(read('public/security.txt').match(/^Expires: (.+)$/m)[1]);
    assert.ok(expires > Date.now() + 30 * 86400e3, 'move the Expires date in public/security.txt forward');

    for (const file of fs.readdirSync('public/js')) execFileSync(process.execPath, ['--check', 'public/js/' + file]);
    console.log(`PASS: ${documents.length} pages with unique metadata, no broken links or inline code; ${texts.size + answers.size} texts in 2 languages; ${Object.keys(spec.paths).length} documented paths match the application`);
})().catch(error => { console.error(error.message); process.exitCode = 1; });
