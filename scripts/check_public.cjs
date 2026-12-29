'use strict';
// Static checks of the public files: metadata, links, scripts and the API reference.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const SwaggerParser = require('@apidevtools/swagger-parser');

const read = file => fs.readFileSync(file, 'utf8');
const site = 'https://f.micutu.com';
const indexed = { '/': 'index.html', '/how-it-works': 'how-it-works.html', '/privacy': 'privacy.html', '/docs': 'docs.html' };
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
        assert.ok(text.includes(`<meta property="og:image" content="${site}/images/share.png">`), `${file}: share image`);
        assert.ok(read('public/sitemap.xml').includes(`<loc>${site}${address}</loc>`), `${file} is missing from the sitemap`);
    }
    for (const file of ['app.html', '404.html']) assert.match(read('public/' + file), /<meta name="robots" content="noindex">/);
    const structured = read('public/index.html').match(/<script type="application\/ld\+json"[^>]*>([\s\S]*?)<\/script>/);
    assert.equal(JSON.parse(structured[1]).url, site + '/');

    const manifest = JSON.parse(read('public/manifest.json'));
    assert.ok(served(manifest.start_url));
    for (const icon of manifest.icons) assert.ok(served(icon.src), icon.src);
    assert.match(read('public/robots.txt'), /Disallow: \/api\//);

    // Reporters ignore an expired security.txt. The weekly run fails a month before that.
    const expires = Date.parse(read('public/security.txt').match(/^Expires: (.+)$/m)[1]);
    assert.ok(expires > Date.now() + 30 * 86400e3, 'move the Expires date in public/security.txt forward');

    for (const file of fs.readdirSync('public/js')) execFileSync(process.execPath, ['--check', 'public/js/' + file]);
    console.log(`PASS: ${documents.length} pages with unique metadata, no broken links or inline code; ${Object.keys(spec.paths).length} documented paths match the application`);
})().catch(error => { console.error(error.message); process.exitCode = 1; });
