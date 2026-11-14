'use strict';
// Synthetic files/accounts and disposable database; never the public deployment.
const { chromium }=require('playwright');
const AxeBuilder=require('@axe-core/playwright').default;
const fs=require('node:fs'),os=require('node:os'),path=require('node:path'),net=require('node:net');
const {spawn}=require('node:child_process');
const assert=require('node:assert/strict');

(async()=>{
    const root=path.resolve(__dirname,'..'),temp=fs.mkdtempSync(path.join(os.tmpdir(),'finance-import-browser-'));
    const port=await new Promise(resolve=>{const socket=net.createServer();socket.listen(0,'127.0.0.1',()=>{const p=socket.address().port;socket.close(()=>resolve(p));});});
    const base=`http://127.0.0.1:${port}`,assembly=path.resolve(process.argv[2]);
    const service=spawn(process.env.DOTNET_BIN||'dotnet',[assembly],{cwd:temp,env:{...process.env,DB_PATH:path.join(temp,'test.db'),KEYS_DIR:path.join(temp,'keys'),PUBLIC_DIR:path.join(root,'public'),ALLOWED_ORIGINS:base,ASPNETCORE_URLS:base,ADMIN_USERNAME:'',ADMIN_PASSWORD:'',CSHARP_INTEGRATION_ENABLED:'false'},stdio:'ignore'});
    let browser,checks=0;
    const check=(value,message)=>{assert.ok(value,message);checks++;};
    try {
        for(let i=0;i<100;i++) {try{if((await fetch(base+'/health')).ok)break;}catch{}if(i===99)throw new Error('Synthetic server not ready');await new Promise(r=>setTimeout(r,100));}
        browser=await chromium.launch({headless:true});
        for(const width of [1440,390,320]) {
            const context=await browser.newContext({viewport:{width,height:900},reducedMotion:'reduce'}),page=await context.newPage(),errors=[];
            page.on('pageerror',e=>errors.push(e.message));
            const verify=async stage=>{
                check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),`${stage} fits ${width}px`);
                const result=await new AxeBuilder({page}).withTags(['wcag2a','wcag2aa','wcag21aa']).analyze();
                check(result.violations.length===0,`${stage} WCAG: ${result.violations.map(v=>v.id+': '+v.nodes.map(n=>n.target.join(' ')).join(', ')).join('; ')}`);
            };
            await page.goto(base);
            await page.locator('[data-action="toggle-register"]').click();
            await page.locator('[name="username"]').fill('csv_browser_'+width);
            await page.locator('[name="password"]').fill('synthetic-import-password');
            await page.locator('[data-form="register"] button[type="submit"]').click();
            await page.waitForFunction(()=>app.currentPage==='dashboard' && document.getElementById('app-content').getAttribute('aria-busy')==='false');
            await page.evaluate(()=>app.showPage('import'));
            await page.locator('#csv-file').waitFor();await verify('choose file');
            const merchant='<img src=x onerror=alert(1)>';
            const csv=`Date,Amount,Currency,Category,Merchant,Description\n2026-11-03,12.50,RON,Food,${merchant},receipt\n2026-11-03,12.50,RON,Food,${merchant},receipt\n2026-11-04,20,EUR,Travel,Train,seat\nbad,5,RON,Food,Invalid,x\n2026-11-04,-30,RON,Income,Salary,credit`;
            await page.locator('#csv-file').setInputFiles({name:'statement-<script>.csv',mimeType:'text/csv',buffer:Buffer.from(csv)});
            await page.locator('[data-form="csv-inspect"] button[type="submit"]').click();
            await page.locator('[data-form="csv-preview"]').waitFor();await verify('mapping');
            check(await page.locator('#csv-map-merchant').inputValue()==='4','merchant column mapped by header');
            await page.locator('.import-sample summary').click();
            check(await page.locator('#csv-workflow img, #csv-workflow script').count()===0,'source sample is escaped');
            await page.locator('[data-form="csv-preview"] button[type="submit"]').click();
            await page.locator('[data-form="csv-commit"]').waitFor();await verify('preview');
            check((await page.locator('#csv-import-selection').innerText()).includes('2 expenses'),'default selection excludes duplicates');
            const deadline=await page.evaluate(()=>app.csvDraft.preview.batch.expiresAt);
            await page.evaluate(()=>{app.csvDraft.preview.batch.expiresAt='2000-01-01T00:00:00Z';app.updateCsvSelection();});
            check(await page.locator('[data-form="csv-commit"] button[type="submit"]').isDisabled(),'expired preview cannot be submitted');
            await page.evaluate(deadline=>{app.csvDraft.preview.batch.expiresAt=deadline;app.updateCsvSelection();},deadline);
            const before=await page.evaluate(async()=>(await app.fetchAPI('/api/expenses')).total);
            check(before===0,'preview creates no expenses');
            await page.locator('#csv-skip-duplicates').uncheck();
            check((await page.locator('#csv-import-selection').innerText()).includes('3 expenses'),'duplicate inclusion is explicit and interactive');
            await page.locator('#csv-skip-duplicates').check();
            await page.locator('#csv-row-filter').selectOption('duplicate');
            check(await page.locator('#csv-preview-rows tbody tr').count()===1,'duplicate filter narrows preview');
            await page.locator('#csv-row-filter').selectOption('all');
            check(await page.locator('#csv-workflow img, #csv-workflow script').count()===0,'preview merchant and filename are escaped');
            check((await page.locator('#csv-import-selection').innerText()).includes('RON') && (await page.locator('#csv-import-selection').innerText()).includes('EUR'),'currency totals remain separate');
            fs.mkdirSync(path.join(root,'.artifacts'),{recursive:true});
            await page.evaluate(()=>window.scrollTo(0,0));
            await page.screenshot({path:path.join(root,'.artifacts',`import-review-${width}.png`),fullPage:true});
            // File references disappear on reload; the owned server preview can be resumed.
            await page.reload();
            await page.locator('[data-action="csv-resume"]').waitFor();
            await page.locator('[data-action="csv-resume"]').click();
            await page.locator('[data-form="csv-commit"]').waitFor();
            check(await page.locator('[data-action="csv-back"]').isHidden(),'resumed preview does not retain a browser file');
            await page.locator('[data-form="csv-commit"] button[type="submit"]').click();
            await page.getByRole('heading',{name:'Import complete'}).waitFor();
            await page.locator('[data-action="csv-undo"]').waitFor();await verify('receipt');
            const imported=await page.evaluate(async()=>await app.fetchAPI('/api/expenses'));
            check(imported.total===2,'only two reviewed new expenses saved');
            const edited=imported.items.find(e=>e.currency==='RON');
            await page.evaluate(async e=>{await app.fetchAPI(`/api/expenses/${e.id}`,{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({...e,category:'Reviewed'})});},edited);
            await page.locator('[data-action="csv-undo"]').click();
            check(await page.locator('#app-content').evaluate(el=>el.inert),'undo asks for confirmation in a trapped modal');
            await page.keyboard.press('Escape');
            check((await page.evaluate(async()=>(await app.fetchAPI('/api/expenses')).total))===2,'cancelled undo leaves data intact');
            await page.locator('[data-action="csv-undo"]').click();
            await page.locator('[data-form="csv-undo"] button[type="submit"]').click();
            await page.getByText('1 removed · 1 edited expenses preserved',{exact:true}).waitFor();await verify('undo receipt');
            const remaining=await page.evaluate(async()=>await app.fetchAPI('/api/expenses'));
            check(remaining.total===1 && remaining.items[0].category==='Reviewed','undo preserves the edited imported expense');
            check(await page.evaluate(()=>!JSON.stringify(localStorage).includes('receipt') && !JSON.stringify(localStorage).includes('<img')),'financial records never reach localStorage');
            await page.evaluate(()=>app.logout());
            await page.locator('[data-form="login"]').waitFor();
            check(await page.evaluate(()=>app.csvDraft===null),'sign-out clears the import draft');
            check(errors.length===0,'no browser exceptions: '+errors.join('; '));
            await context.close();
        }
        console.log(`PASS: ${checks} CSV browser assertions at 1440/390/320px; real uploads, resume, dedup selection, undo, XSS and WCAG`);
    } finally {
        if(browser)await browser.close();service.kill('SIGTERM');
        await Promise.race([new Promise(r=>service.once('exit',r)),new Promise(r=>setTimeout(r,5000))]);
        if(service.exitCode===null)service.kill('SIGKILL');fs.rmSync(temp,{recursive:true,force:true});
    }
})().catch(error=>{console.error(error);process.exitCode=1;});
