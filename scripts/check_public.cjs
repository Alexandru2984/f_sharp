'use strict';
const fs = require('node:fs');
const assert = require('node:assert/strict');
const SwaggerParser = require('@apidevtools/swagger-parser');
(async () => {
    await SwaggerParser.validate('public/openapi.yaml');
    const home=fs.readFileSync('public/index.html','utf8');
    assert.match(home,/<meta name="description" content="[^\"]{50,180}"/);
    assert.match(home,/<link rel="canonical" href="https:\/\/f\.micutu\.com\/"/);
    assert.match(home,/<noscript>[\s\S]*<h1>/);
    assert.match(fs.readFileSync('public/robots.txt','utf8'),/Disallow: \/api\//);
    assert.match(fs.readFileSync('public/sitemap.xml','utf8'),/https:\/\/f\.micutu\.com\/docs/);
    assert.equal(JSON.parse(fs.readFileSync('public/manifest.json')).start_url,'/');
    console.log('PASS: valid OpenAPI references/security schemes, public metadata, crawler rules and manifest');
})().catch(error=>{ console.error(error.message); process.exitCode=1; });
