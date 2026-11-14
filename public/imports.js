'use strict';

Object.assign(app, {
    clearCsvDraft() { clearInterval(this.csvCountdown);this.csvCountdown=null;this.csvDraft = null; },

    renderCsvWizard() {
        const draft = this.csvDraft;
        const stage = draft?.receipt ? 4 : draft?.preview ? 3 : draft?.inspection ? 2 : 1;
        const steps = ['Choose file', 'Map columns', 'Review & import'];
        let html = `<h2>CSV import</h2><ol class="import-steps" aria-label="Import progress">${steps.map((s,i)=>`<li ${stage===i+1?'aria-current="step"':''}><span aria-hidden="true">${i+1}</span>${s}</li>`).join('')}</ol>`;
        if (draft?.receipt) {
            const r = draft.receipt;
            return html + `<div class="import-receipt" role="status"><h3>Import complete</h3><p><strong>${r.importedRows}</strong> expenses saved from ${escapeHTML(r.fileName)}.</p><p class="muted">${r.skippedDuplicates} duplicate candidates skipped · ${r.invalidRows} invalid · ${r.ignoredRows} opposite-direction or zero rows excluded.</p></div><button class="btn" data-action="csv-reset">Import another file</button>`;
        }
        if (draft?.preview) {
            const p = draft.preview, b = p.batch;
            return html + `<h3>Review ${escapeHTML(b.fileName)}</h3><p class="muted">Nothing has been saved as expenses. Edited expenses are preserved if you undo later.</p><p id="csv-expiry" class="fine-print" role="status"></p>
                <div class="import-counts"><span><strong>${p.readyRows}</strong> new</span><span><strong>${p.duplicateRows}</strong> possible duplicates</span><span><strong>${b.invalidRows}</strong> invalid</span><span><strong>${b.ignoredRows}</strong> ignored</span></div>
                <form data-form="csv-commit"><label class="check-label" for="csv-skip-duplicates"><input id="csv-skip-duplicates" type="checkbox" name="skipDuplicates" checked>Skip possible duplicates</label><p class="fine-print">Candidates share day, amount, currency, merchant and description. Uncheck to keep legitimate repeated charges. Matching is checked again when saving.</p><div id="csv-import-selection" class="import-totals" role="status" aria-live="polite">${this.csvSelectionHTML(true)}</div><div class="section-actions"><button type="submit" class="btn" ${b.validRows===0?'disabled':''}>Confirm import</button><button type="button" class="btn btn-outline" data-action="csv-back" ${draft.file?'':'hidden'}>Back to mapping</button><button type="button" class="btn btn-outline" data-action="csv-reset">Choose another file</button></div></form>
                <div class="form-group"><label for="csv-row-filter">Review rows</label><select id="csv-row-filter"><option value="all">All rows</option><option value="ready">New expenses</option><option value="duplicate">Possible duplicates</option><option value="invalid">Invalid rows</option><option value="ignored">Ignored rows</option></select></div><p class="fine-print">Showing up to ${p.displayLimit} records. Counts and totals above cover the entire file. Invalid and ignored records are always excluded.</p><div id="csv-preview-rows">${this.renderCsvPreviewRows('all')}</div><div id="csv-import-error" role="alert"></div>`;
        }
        if (draft?.inspection) {
            const inspection = draft.inspection;
            const aliases = {date:['date','data','bookingdate','transactiondate'],amount:['amount','suma','valoare','value'],currency:['currency','moneda','ccy'],category:['category','categorie'],merchant:['merchant','payee','magazin','beneficiar','comerciant'],description:['description','descriere','details','detalii']};
            const normalized = h => h.normalize('NFD').replace(/[\u0300-\u036f]/g,'').toLowerCase().replace(/[^a-z]/g,'');
            const guess = key => inspection.headers.findIndex(h=>aliases[key].includes(normalized(h)));
            const selected = draft.options?.columns || Object.fromEntries(Object.keys(aliases).map(key=>[key,guess(key)]));
            const field = (key,label,required=false) => `<label for="csv-map-${key}">${label}${required?' *':''}<select id="csv-map-${key}" name="${key}"><option value="-1">${required?'Choose a column':'Use default / leave empty'}</option>${inspection.headers.map((h,i)=>`<option value="${i}" ${selected[key]===i?'selected':''}>${i+1}. ${escapeHTML(h || 'Unnamed column')}</option>`).join('')}</select></label>`;
            const options = draft.options || { dateFormat:'iso',decimalSeparator:'.',expenseSign:'positive',defaultCurrency:this.state.currency || 'USD',defaultCategory:'Imported' };
            const select = (name,label,values) => `<label for="csv-option-${name}">${label}<select id="csv-option-${name}" name="${name}">${values.map(([v,t])=>`<option value="${v}" ${options[name]===v?'selected':''}>${t}</option>`).join('')}</select></label>`;
            return html + `<p><strong>${escapeHTML(draft.file.name)}</strong> · ${inspection.totalRows} records</p><form data-form="csv-preview"><fieldset class="import-fieldset"><legend>Match your columns</legend><div class="import-mapping">${field('date','Date',true)}${field('amount','Amount',true)}${field('merchant','Merchant')}${field('currency','Currency')}${field('category','Category')}${field('description','Description')}</div></fieldset><fieldset class="import-fieldset"><legend>Interpret the statement</legend><div class="import-mapping">${select('dateFormat','Date format',[['iso','ISO · 2026-11-03'],['dd/MM/yyyy','Day / month / year · 03/11/2026'],['MM/dd/yyyy','Month / day / year · 11/03/2026'],['dd.MM.yyyy','Day.month.year · 03.11.2026']])}${select('decimalSeparator','Decimal separator',[['.','Dot · 1,234.56'],[',','Comma · 1.234,56']])}${select('expenseSign','Which amounts are expenses?',[['positive','Positive amounts'],['negative','Negative amounts (debits)']])}<label for="csv-default-currency">Default currency<input id="csv-default-currency" name="defaultCurrency" value="${escapeHTML(options.defaultCurrency)}" pattern="[A-Za-z]{3}" minlength="3" maxlength="3" required></label><label for="csv-default-category">Default category<input id="csv-default-category" name="defaultCategory" value="${escapeHTML(options.defaultCategory)}" maxlength="100" required></label></div><p class="fine-print">Only the selected direction creates expenses. Income, opposite-direction amounts and zero values are ignored. Empty/unmapped merchant uses “Unknown”.</p></fieldset><div class="section-actions"><button class="btn" type="submit">Preview import</button><button class="btn btn-outline" type="button" data-action="csv-reset">Choose another file</button></div></form><details class="import-sample"><summary>Original sample · first ${inspection.sample.length} records</summary><div class="table-container"><table><thead><tr>${inspection.headers.map(h=>`<th>${escapeHTML(h || 'Column')}</th>`).join('')}</tr></thead><tbody>${inspection.sample.map(row=>`<tr>${row.map(v=>`<td>${escapeHTML(v)}</td>`).join('')}</tr>`).join('')}</tbody></table></div></details><div id="csv-import-error" role="alert"></div>`;
        }
        return html + `<p class="muted">Review a statement before saving. Map any column names, check duplicate candidates and undo a batch later.</p><p class="fine-print">UTF-8 CSV · up to 5 MB / 10,000 records. Financial files and previews are never saved in browser storage.</p><form data-form="csv-inspect"><div class="form-group"><label for="csv-file">CSV statement</label><input id="csv-file" type="file" name="file" accept=".csv,text/csv" required></div><div class="form-group"><label for="csv-delimiter">Column separator</label><select id="csv-delimiter" name="delimiter"><option value="auto">Detect automatically</option><option value=",">Comma (,)</option><option value=";">Semicolon (;)</option><option value="tab">Tab</option></select></div><div class="section-actions"><button type="submit" class="btn">Read columns</button><button type="button" class="btn btn-outline" data-action="download-template">Download template</button></div></form><div id="csv-import-error" role="alert"></div>`;
    },

    csvSelectionHTML(skip) {
        const p = this.csvDraft.preview;
        return `<p><strong>${skip?p.readyRows:p.batch.validRows}</strong> expenses selected</p>${p.totals.map(t=>`<span>${fmtMoney(skip?t.readyAmount:t.allAmount)} ${escapeHTML(t.currency)}</span>`).join('')}`;
    },

    renderCsvPreviewRows(filter) {
        const rows = this.csvDraft.preview.rows.filter(r=>filter==='all' || r.status===filter);
        return `<div class="table-container"><table><thead><tr><th>Row</th><th>Assessment</th><th>Expense</th><th>Amount</th></tr></thead><tbody>${rows.map(r=>`<tr><td>${r.rowNumber}</td><td><div><span class="badge ${r.status==='ready'?'low':r.status==='invalid'?'high':'medium'}">${escapeHTML({ready:'New',duplicate:'Possible duplicate',invalid:'Invalid',ignored:'Ignored'}[r.status])}</span>${r.errors.length?`<p class="fine-print">${r.errors.map(escapeHTML).join(' ')}</p>`:''}</div></td><td><div>${r.expense?`${escapeHTML(r.expense.merchant)}<br><small>${escapeHTML(r.expense.date.slice(0,10))} · ${escapeHTML(r.expense.category)}</small>`:'—'}</div></td><td>${r.expense?`${fmtMoney(r.expense.amount)} ${escapeHTML(r.expense.currency)}`:'—'}</td></tr>`).join('') || '<tr><td colspan="4">No matching rows in the displayed sample.</td></tr>'}</tbody></table></div>`;
    },

    renderCsvHistory() {
        const history = this.state.importHistory || [];
        return `<div class="page-heading"><div><h2>Import history</h2><p class="muted">Your latest 20 batches. Undo preserves any expenses edited after import.</p></div></div><div class="import-history">${history.map(b=>`<article class="card import-history-item"><div><h3>${escapeHTML(b.fileName)}</h3><p class="fine-print">${escapeHTML(new Date(b.createdAt).toLocaleString())} · ${escapeHTML(b.status)}</p><p>${b.status==='preview'?`${b.validRows} valid records awaiting confirmation`:b.status==='undone'?`${b.undoDeletedRows} removed · ${b.undoPreservedRows} edited expenses preserved`:`${b.importedRows} saved · ${b.skippedDuplicates} duplicate candidates skipped`}</p></div>${b.status==='preview'?`<button class="btn btn-outline" data-action="csv-resume" data-batch-id="${b.id}">Resume preview</button>`:b.status==='imported'?`<button class="btn btn-danger" data-action="csv-undo" data-batch-id="${b.id}">Undo batch</button>`:''}</article>`).join('') || '<p class="muted">No CSV batches yet. Your first reviewed import will appear here.</p>'}</div>`;
    },

    updateCsvSelection() {
        const preview=this.csvDraft?.preview;
        if (!preview || this.currentPage!=='import') return;
        const skip=document.getElementById('csv-skip-duplicates').checked;
        document.getElementById('csv-import-selection').innerHTML=this.csvSelectionHTML(skip);
        const remaining=Date.parse(preview.batch.expiresAt)-Date.now();
        document.getElementById('csv-expiry').textContent=remaining>0?`Preview expires in ${Math.ceil(remaining/60000)} min (${new Date(preview.batch.expiresAt).toLocaleTimeString()}).`:'This preview expired. Choose another file to continue.';
        document.querySelector('[data-form="csv-commit"] button[type="submit"]').disabled=remaining<=0 || (skip?preview.readyRows:preview.batch.validRows)===0;
    },

    refreshCsvWizard() {
        if (this.currentPage!=='import') return;
        clearInterval(this.csvCountdown);
        document.getElementById('csv-workflow').innerHTML=this.renderCsvWizard();
        if (this.csvDraft?.preview) {this.updateCsvSelection();this.csvCountdown=setInterval(()=>this.updateCsvSelection(),15000);}
        this.enhancePage();
        document.querySelector('#csv-workflow input, #csv-workflow select, #csv-workflow button')?.focus({preventScroll:true});
    },

    async refreshCsvHistory() {
        const navigation = this.navigationId;
        const history = await this.fetchAPI('/api/imports');
        if (this.currentPage!=='import' || navigation!==this.navigationId) return;
        this.state.importHistory=history;
        document.getElementById('csv-history').innerHTML=this.renderCsvHistory();
    },

    async inspectCsv(form) {
        const file=form.elements.file.files[0];
        if (!file) return;
        if (file.size>5*1024*1024) throw new Error('File exceeds the 5 MB limit.');
        const data=new FormData();data.append('file',file);data.append('delimiter',form.elements.delimiter.value==='tab'?'\t':form.elements.delimiter.value);
        const navigation=this.navigationId;
        const inspection=await this.fetchAPI('/api/imports/inspect',{method:'POST',body:data});
        if (this.currentPage!=='import' || navigation!==this.navigationId) return;
        this.csvDraft={file,inspection};this.refreshCsvWizard();
    },

    async previewCsv(form) {
        const draft=this.csvDraft, navigation=this.navigationId;
        const columns=Object.fromEntries(['date','amount','currency','category','merchant','description'].map(key=>[key,Number(form.elements.namedItem(key).value)]));
        if (columns.date<0 || columns.amount<0) throw new Error('Select the date and amount columns.');
        const options={columns,delimiter:draft.inspection.delimiter,...Object.fromEntries(['dateFormat','decimalSeparator','expenseSign','defaultCurrency','defaultCategory'].map(k=>[k,form.elements.namedItem(k).value.trim()]))};
        draft.options=options;
        const data=new FormData();data.append('file',draft.file);data.append('options',JSON.stringify(options));
        const preview=await this.fetchAPI('/api/imports/preview',{method:'POST',body:data});
        if (this.currentPage!=='import' || navigation!==this.navigationId) return;
        draft.preview=preview;draft.pendingId=preview.batch.id;this.refreshCsvWizard();await this.refreshCsvHistory();
    },

    async commitCsv(form) {
        const draft=this.csvDraft, navigation=this.navigationId;
        const receipt=await this.fetchAPI(`/api/imports/${draft.preview.batch.id}/commit`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({skipDuplicates:form.elements.skipDuplicates.checked})});
        if (this.currentPage!=='import' || navigation!==this.navigationId) return;
        this.csvDraft={receipt};this.refreshCsvWizard();await this.refreshCsvHistory();this.toast('CSV import saved.');
    },

    async resetCsvWizard() {
        await this.guard(async()=>{
            const navigation=this.navigationId, id=this.csvDraft?.preview?.batch.id || this.csvDraft?.pendingId;
            if(id) {
                try {await this.fetchAPI(`/api/imports/${id}`,{method:'DELETE'});}
                catch(error) {if (![404,410].includes(error.status)) throw error;}
            }
            if (this.currentPage!=='import' || navigation!==this.navigationId) return;
            this.clearCsvDraft();this.refreshCsvWizard();await this.refreshCsvHistory();
        });
    },
    backToCsvMapping() { this.csvDraft.preview=null;this.refreshCsvWizard(); },

    async resumeCsvPreview(id) {
        await this.guard(async()=>{
            const navigation=this.navigationId;
            const preview=await this.fetchAPI(`/api/imports/${id}`);
            if (this.currentPage!=='import' || navigation!==this.navigationId) return;
            this.csvDraft={preview};this.refreshCsvWizard();document.getElementById('csv-workflow').scrollIntoView({block:'start'});
        });
    },

    confirmCsvUndo(id) {
        const batch=this.state.importHistory.find(b=>b.id===id);
        if (!batch) return;
        this.openModal(`<h2>Undo CSV import?</h2><p>Remove untouched expenses from <strong>${escapeHTML(batch.fileName)}</strong> and their alerts. Edited expenses and other batches will be kept.</p><form data-form="csv-undo" data-batch-id="${id}"><div class="section-actions"><button class="btn btn-danger" type="submit">Remove untouched expenses</button><button class="btn btn-outline" type="button" data-action="close-modal">Cancel</button></div></form>`);
        document.getElementById('modal').setAttribute('aria-label','Undo CSV import');
        document.querySelector('#modal button[type="submit"]').focus();
    },

    async undoCsv(form) {
        const navigation=this.navigationId;
        const receipt=await this.fetchAPI(`/api/imports/${form.dataset.batchId}/undo`,{method:'POST'});
        if (this.currentPage!=='import' || navigation!==this.navigationId) return;
        this.closeModal();
        if (this.csvDraft?.receipt?.id===receipt.id) {this.clearCsvDraft();this.refreshCsvWizard();}
        await this.refreshCsvHistory();this.toast(`${receipt.undoDeletedRows} expenses removed; ${receipt.undoPreservedRows} edited expenses preserved.`);
    }
});

document.addEventListener('change',event=>{
    if (event.target.id==='csv-skip-duplicates') app.updateCsvSelection();
    if (event.target.id==='csv-row-filter') {
        document.getElementById('csv-preview-rows').innerHTML=app.renderCsvPreviewRows(event.target.value);
        app.enhancePage();event.target.focus({preventScroll:true});
    }
});
