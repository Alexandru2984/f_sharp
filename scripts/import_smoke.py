#!/usr/bin/env python3
"""Real CSV workflow/security probes against fresh synthetic state only."""
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid

ROOT = Path(__file__).resolve().parents[1]


def main():
    binary = Path(sys.argv[1]).resolve()
    checks = 0
    with tempfile.TemporaryDirectory(prefix='finance-import-http-') as temp:
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        origin = f'http://127.0.0.1:{port}'
        env = dict(os.environ, DB_PATH=f'{temp}/test.db', KEYS_DIR=f'{temp}/keys', PUBLIC_DIR=str(ROOT/'public'),
                   ALLOWED_ORIGINS=origin, ASPNETCORE_URLS=origin, ADMIN_USERNAME='', ADMIN_PASSWORD='',
                   ASPNETCORE_ENVIRONMENT='Production', CSHARP_INTEGRATION_ENABLED='false')
        with open(f'{temp}/server.log', 'wb') as log:
            process = subprocess.Popen([os.environ.get('DOTNET_BIN', 'dotnet'), str(binary)], cwd=temp, env=env, stdout=log, stderr=log)

            def request(path, method='GET', data=None, cookie=None, headers=None, expected=200):
                nonlocal checks
                h = {'Origin': origin, **({'Cookie': cookie} if cookie else {}), **(headers or {})}
                if data is not None and not isinstance(data, bytes):
                    data = json.dumps(data).encode()
                    h['Content-Type'] = 'application/json'
                req = urllib.request.Request(origin+path, method=method, data=data, headers=h)
                try:
                    response = urllib.request.urlopen(req, timeout=20)
                except urllib.error.HTTPError as error:
                    response = error
                raw = response.read()
                assert response.status == expected, f'{path}: {response.status}, expected {expected}: {raw[:300]!r}'
                assert 'no-store' in response.headers.get('Cache-Control','')
                checks += 1
                return json.loads(raw), response.headers

            def upload(path, csv, cookie, options=None):
                boundary = 'fixture-'+uuid.uuid4().hex
                fields = {'options': json.dumps(options)} if options is not None else {}
                body = b''
                for key,value in fields.items():
                    body += f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode()
                body += f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="fixture.csv"\r\nContent-Type: text/csv\r\n\r\n'.encode()
                body += csv.encode() if isinstance(csv,str) else csv
                body += f'\r\n--{boundary}--\r\n'.encode()
                return body, {'Content-Type': f'multipart/form-data; boundary={boundary}'}

            try:
                for _ in range(300):
                    try:
                        urllib.request.urlopen(origin+'/health',timeout=.3).close()
                        break
                    except (OSError,TimeoutError):
                        if process.poll() is not None:
                            raise RuntimeError('Synthetic server exited')
                        time.sleep(.1)
                request('/api/imports',expected=401)
                cookies=[]
                for name in ('import_owner','import_other'):
                    _,headers=request('/api/register','POST',{'username':name,'password':'synthetic-import-password'})
                    cookies.append(headers['Set-Cookie'].split(';')[0])
                owner,other=cookies
                options={'columns':{'date':0,'amount':1,'currency':2,'category':-1,'merchant':3,'description':-1},
                         'delimiter':'auto','dateFormat':'dd/MM/yyyy','decimalSeparator':',','expenseSign':'negative','defaultCurrency':'RON','defaultCategory':'Imported'}
                csv='Data;Suma;Moneda;Magazin\n03/11/2026;-12,50;RON;Shop\n03/11/2026;-12,50;RON;Shop\n04/11/2026;1500;RON;Salary\nbad;-5;RON;Invalid'
                body,h=upload('/inspect',csv,owner)
                inspection,_=request('/api/imports/inspect','POST',body,owner,h)
                assert inspection['delimiter']==';' and inspection['totalRows']==4
                body,h=upload('/preview',csv,owner,options)
                preview,_=request('/api/imports/preview','POST',body,owner,h)
                batch=preview['batch']['id']
                assert preview['batch']['expiresAt'].endswith('Z')
                assert preview['readyRows']==1 and preview['duplicateRows']==1
                assert preview['batch']['invalidRows']==1 and preview['batch']['ignoredRows']==1
                assert 'userId' not in preview['batch']
                for client,expected in ((owner,options['columns']),(other,None)):
                    body,h=upload('/inspect',csv,client)
                    remembered=request('/api/imports/inspect','POST',body,client,h)[0]['remembered']
                    assert (remembered and remembered['columns'])==expected, 'a column layout is remembered for its owner only'
                page,_=request('/api/expenses',cookie=owner)
                assert page['total']==0
                for suffix,method,data in [('', 'GET',None),('/commit','POST',{'skipDuplicates':False}),('/undo','POST',None)]:
                    request('/api/imports/'+batch+suffix,method,data,other,expected=404)
                request('/api/imports/'+batch+'/commit','POST',{'skipDuplicates':True},owner,{'Origin':'https://untrusted.invalid'},expected=403)
                receipt,_=request('/api/imports/'+batch+'/commit','POST',{'skipDuplicates':True},owner)
                assert receipt['importedRows']==1 and receipt['skippedDuplicates']==1
                request('/api/imports/'+batch+'/commit','POST',{'skipDuplicates':False},owner)
                page,_=request('/api/expenses',cookie=owner)
                assert page['total']==1
                expense=page['items'][0]
                request('/api/expenses/'+str(expense['id']),'PUT',{'amount':12.5,'currency':'RON','category':'Reviewed','merchant':'Shop','description':'','date':'2026-11-03'},owner)
                undone,_=request('/api/imports/'+batch+'/undo','POST',cookie=owner)
                assert undone['undoPreservedRows']==1 and undone['undoDeletedRows']==0
                request('/api/imports/'+batch+'/undo','POST',cookie=owner)
                request('/api/imports/'+batch+'/commit','POST',{'skipDuplicates':True},owner,expected=409)
                history,_=request('/api/imports',cookie=owner)
                assert len(history)==1 and history[0]['status']=='undone'
                # Preview payloads above 64 KiB remain allowed only on CSV upload routes.
                large='Date,Amount,Merchant\n'+''.join('2026-11-03,10,'+'x'*80+'\n' for _ in range(1000))
                body,h=upload('/inspect',large,other)
                inspected,_=request('/api/imports/inspect','POST',body,other,h)
                assert inspected['totalRows']==1000
                for bad_csv in (b'\xff\xfeinvalid', 'Date,Amount\n2026-11-03,'+'1'*3000):
                    body,h=upload('/inspect',bad_csv,other)
                    request('/api/imports/inspect','POST',body,other,h,expected=400)
                body,h=upload('/preview',csv,other,dict(options,columns={'date':0,'amount':1}))
                request('/api/imports/preview','POST',body,other,h,expected=400)
                request('/api/imports/inspect','POST',{},other,expected=400)
                body,h=upload('/preview',csv,other,options)
                pending,_=request('/api/imports/preview','POST',body,other,h)
                pending_id=pending['batch']['id']
                request('/api/imports/'+pending_id,'DELETE',cookie=owner,expected=404)
                request('/api/imports/'+pending_id,'DELETE',cookie=other)
                request('/api/imports/'+pending_id,cookie=other,expected=404)
                # Several people importing at once wait their turn, and reading the history does not use up the import allowance.
                _,headers=request('/api/register','POST',{'username':'import_busy','password':'synthetic-import-password'})
                busy=headers['Set-Cookie'].split(';')[0]
                body,h=upload('/inspect',large,busy)
                with ThreadPoolExecutor(8) as pool:
                    list(pool.map(lambda _: request('/api/imports/inspect','POST',body,busy,h),range(8)))
                for _ in range(20):
                    request('/api/imports',cookie=busy)
                print(f'PASS: {checks} import HTTP checks; real multipart parsing, preview, deduplication, retry, tenant/CSRF isolation, edited-row preservation and upload limits')
            finally:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill();process.wait()


if __name__ == '__main__':
    main()
