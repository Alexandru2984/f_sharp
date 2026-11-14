'use strict';
// Real browser checks against a throwaway application/database, never the public deployment.
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const { spawn } = require('node:child_process');
const assert = require('node:assert/strict');
const AxeBuilder = require('@axe-core/playwright').default;

(async () => {
    const root = path.resolve(__dirname, '..');
    const assembly = path.resolve(process.argv[2] || 'src/FinanceAnomalyDetector/bin/Debug/net10.0/FinanceAnomalyDetector.dll');
    const tmp = fs.mkdtempSync(path.join(os.tmpdir(),'finance-browser-'));
    const port = await new Promise(resolve => { const socket=net.createServer(); socket.listen(0,'127.0.0.1',() => { const p=socket.address().port; socket.close(() => resolve(p)); }); });
    const base = `http://127.0.0.1:${port}`;
    const service = spawn(process.env.DOTNET_BIN || 'dotnet',[assembly], { cwd:tmp, env:{ ...process.env, DB_PATH:path.join(tmp,'test.db'), KEYS_DIR:path.join(tmp,'keys'), PUBLIC_DIR:path.join(root,'public'), ALLOWED_ORIGINS:base, ASPNETCORE_URLS:base, ADMIN_USERNAME:'', ADMIN_PASSWORD:'', CSHARP_INTEGRATION_ENABLED:'false' }, stdio:'ignore' });
    let browser;
    let checks=0;
    const check=(value,message) => { assert.ok(value,message); checks++; };
    try {
        for(let attempt=0;attempt<100;attempt++) {
            try { const response=await fetch(base+'/health'); if(response.ok) break; } catch {}
            if(attempt===99) throw new Error('Isolated server did not start');
            await new Promise(resolve=>setTimeout(resolve,100));
        }
        browser = await chromium.launch({headless:true});
        for (const viewport of [{width:1440,height:1000},{width:390,height:844},{width:320,height:740}]) {
            const context = await browser.newContext({viewport, reducedMotion:'reduce'});
            const page = await context.newPage();
            const errors=[];
            page.on('pageerror',error=>errors.push(error.message));
            const navigate=async name => {
                if(await page.locator('#menu-toggle').isVisible() && !await page.locator('.navbar').evaluate(el=>el.classList.contains('menu-open'))) await page.locator('#menu-toggle').click();
                await page.locator(`#main-navigation [data-page="${name}"]`).click();
                await page.waitForFunction(name=>app.currentPage===name && document.getElementById('app-content').getAttribute('aria-busy')==='false',name);
                check(await page.locator('#app-content h1').count()===1,`${name} has one main heading`);
                check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),`${name} fits ${viewport.width}px`);
                const accessibility = await new AxeBuilder({page}).withTags(['wcag2a','wcag2aa','wcag21aa']).analyze();
                check(accessibility.violations.length===0,`${name} accessibility: ${accessibility.violations.map(v=>v.id+': '+v.nodes.map(n=>n.target.join(' ')).join(', ')).join('; ')}`);
            };
            await page.goto(base);
            await page.locator('[data-form="login"]').waitFor();
            await page.locator('[data-action="toggle-register"]').click();
            await page.locator('[name="username"]').fill(`browser_${viewport.width}`);
            await page.locator('[name="password"]').fill('browser-test-passphrase');
            await page.locator('[data-form="register"] button[type="submit"]').click();
            await page.locator('[data-action="load-demo"]').waitFor();
            await page.locator('[data-action="load-demo"]').click();
            await page.locator('#trendChart').waitFor();
            await navigate('insights');
            check(await page.locator('#dailyChart').count()===1,'daily chart rendered');
            await page.locator('#spending-target').fill('2000');
            check((await page.locator('#target-result').innerText()).length>10,'planner updates');
            const plannedAllowance = await page.evaluate(()=>{
                const previous=app.state.insights;
                app.state.insights={...previous,currency:'EUR',spentToDate:100,daysRemaining:10,plannedRemainingThisMonth:200};
                app.updateSpendingTarget(1000);
                const text=document.getElementById('target-result').textContent;
                app.state.insights=previous;app.updateSpendingTarget(document.getElementById('spending-target').value);
                return text;
            });
            check(/70[.,]00 EUR per remaining day/.test(plannedAllowance),'daily allowance reserves imported scheduled payments');
            await navigate('subscriptions');
            check(await page.locator('.subscription-card').count()>0,'recurring patterns rendered');
            await navigate('budgets');
            await page.locator('[data-form="budget"] [name="category"]').fill('Mobile budget');
            await page.locator('[data-form="budget"] [name="limit"]').fill('250');
            await page.locator('[data-form="budget"] button[type="submit"]').click();
            await page.getByText('Mobile budget',{exact:true}).waitFor();
            await navigate('expenses');
            await page.locator('[name="search"]').fill('Netflix');
            await page.locator('[data-form="expense-filters"] button[type="submit"]').click();
            await page.waitForFunction(()=>document.getElementById('app-content').getAttribute('aria-busy')==='false');
            check((await page.locator('tbody').innerText()).includes('Netflix'),'expense search applied');
            await page.locator('[data-action="edit-expense"]').first().click();
            check(await page.locator('#modal').getAttribute('aria-modal')==='true','modal semantics');
            check(await page.locator('#app-content').evaluate(el=>el.inert),'background inert while editing');
            await page.keyboard.press('Escape');
            check(await page.locator('#modal-backdrop').evaluate(el=>el.classList.contains('hidden')),'Escape closes modal');
            await navigate('reports');
            await navigate('import');
            await page.locator('.import-manual summary').click();
            await page.locator('[data-form="manual-expense"] [name="merchant"]').fill('<img src=x onerror=alert(1)>');
            await page.locator('[data-form="manual-expense"] [name="amount"]').fill('14.50');
            await page.locator('[data-form="manual-expense"] [name="category"]').fill('Groceries');
            await page.locator('[data-form="manual-expense"] button[type="submit"]').click();
            await page.getByText('Expense saved.',{exact:true}).waitFor();
            await navigate('expenses');
            await page.locator('[data-action="clear-filters"]').click();
            await page.getByText('<img src=x onerror=alert(1)>',{exact:true}).waitFor();
            check(await page.locator('#app-content img').count()===0,'merchant text is escaped');
            await navigate('account');
            check(await page.locator('[data-action="revoke-sessions"]').count()===1,'global sign-out available');
            // Exercise connector UI with a synthetic provider contract, never a real account token.
            const testSource='00000001-0000-0000-0000-000000000000';
            const due=new Date();due.setDate(due.getDate()+2);
            const planned={ sourceId:testSource,name:'Studio <script>not executable</script>',cost:120,currency:'EUR',billingPeriod:'Yearly',nextBillingDate:due.toISOString().slice(0,10)+'T00:00:00',category:'Software',isActive:true,updatedAt:new Date().toISOString() };
            const providerView={ connection:{available:true,connected:false,state:'disconnected',lastSyncedAt:null,tokenExpiresAt:null,subscriptionCount:0},summary:{currency:'EUR',monthlyEquivalent:10,annualEquivalent:120,remainingThisMonth:120,activeCount:1,upcoming:[{sourceId:testSource,name:planned.name,cost:120,currency:'EUR',dueDate:planned.nextBillingDate,matchedExpenseId:null}],alerts:[{sourceId:testSource,kind:'price-increase',severity:'high',message:'Studio increased from 100 to 120 EUR.'}]},subscriptions:[] };
            await page.route('**/api/integrations/csharp**',async route=>{
                const req=route.request();let data=providerView;
                if(req.method()==='POST') {
                    providerView.connection={...providerView.connection,connected:true,state:'ok',lastSyncedAt:new Date().toISOString(),tokenExpiresAt:new Date(Date.now()+86400000).toISOString(),subscriptionCount:1};providerView.subscriptions=[planned];
                } else if(req.method()==='DELETE') {
                    if(req.url().includes('/alerts/')) providerView.summary.alerts=[];
                    else { providerView.connection.connected=false;providerView.connection.state='disconnected';providerView.subscriptions=[]; }
                    data={status:'success'};
                }
                await route.fulfill({status:200,contentType:'application/json',body:JSON.stringify(data)});
            });
            const countBefore = await page.evaluate(async()=> (await (await fetch('/api/expenses')).json()).total);
            await page.locator('#app-content [data-page="integrations"]').click();
            await page.locator('[data-form="csharp-connect"]').waitFor();
            await page.locator('#csharp-token').fill('fin_'+'a'.repeat(43));
            await page.locator('[data-form="csharp-connect"] button[type="submit"]').click();
            await page.getByText('Connected',{exact:true}).waitFor();
            check(await page.locator('#app-content script').count()===0,'planned subscription names are escaped');
            check(await page.evaluate(()=>!JSON.stringify(localStorage).includes('fin_')),'connector credentials never reach localStorage');
            check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),'connector fits mobile viewport');
            const connectorAccessibility=await new AxeBuilder({page}).withTags(['wcag2a','wcag2aa','wcag21aa']).analyze();
            check(connectorAccessibility.violations.length===0,'connector WCAG: '+connectorAccessibility.violations.map(v=>v.id).join(', '));
            await page.locator('[data-action="csharp-dismiss-price"]').click();
            await page.waitForFunction(()=>document.querySelectorAll('[data-action="csharp-dismiss-price"]').length===0);
            await page.locator('[data-action="csharp-sync"]').click();
            await page.waitForFunction(()=>document.getElementById('app-content').getAttribute('aria-busy')==='false');
            page.once('dialog',dialog=>dialog.accept());
            await page.locator('[data-action="csharp-disconnect"]').click();
            await page.getByText('Not connected',{exact:true}).waitFor();
            const countAfter=await page.evaluate(async()=> (await (await fetch('/api/expenses')).json()).total);
            check(countBefore===countAfter,'subscription synchronization never creates actual expenses');
            await page.unroute('**/api/integrations/csharp**');
            await navigate('account');
            await page.locator('#theme-toggle').click();
            check(await page.locator('html').getAttribute('data-theme')==='light','theme switches');
            await page.waitForFunction(()=>document.getElementById('app-content').getAttribute('aria-busy')==='false');
            await navigate('dashboard');
            fs.mkdirSync(path.join(root,'.artifacts'),{recursive:true});
            await page.screenshot({path:path.join(root,'.artifacts',`dashboard-${viewport.width}.png`),fullPage:true});
            await page.screenshot({path:path.join(root,'.artifacts',`viewport-${viewport.width}.png`)});
            check(errors.length===0,`no browser exceptions: ${errors.join('; ')}`);
            await context.close();
        }
        console.log(`PASS: ${checks} browser assertions across desktop, 390px and 320px; disposable demo accounts only`);
    } finally {
        if(browser) await browser.close();
        service.kill('SIGTERM');
        await Promise.race([new Promise(resolve=>service.once('exit',resolve)),new Promise(resolve=>setTimeout(resolve,5000))]);
        if(service.exitCode===null) service.kill('SIGKILL');
        fs.rmSync(tmp,{recursive:true,force:true});
    }
})().catch(error=>{ console.error(error); process.exitCode=1; });
