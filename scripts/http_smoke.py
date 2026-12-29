#!/usr/bin/env python3
"""Exercise the real HTTP/auth/database stack using disposable state, never production."""
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request
import urllib.error

ROOT = Path(__file__).resolve().parents[1]


def main():
    binary = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else ROOT / 'src/FinanceAnomalyDetector/bin/Debug/net10.0/FinanceAnomalyDetector.dll'
    with tempfile.TemporaryDirectory(prefix='finance-http-') as temp:
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        origin = f'http://127.0.0.1:{port}'
        env = dict(os.environ, DB_PATH=f'{temp}/test.db', KEYS_DIR=f'{temp}/keys',
                   PUBLIC_DIR=str(ROOT/'public'), ALLOWED_ORIGINS=origin,
                   ASPNETCORE_URLS=origin, ADMIN_USERNAME='', ADMIN_PASSWORD='',
                   ASPNETCORE_ENVIRONMENT='Production', CSHARP_INTEGRATION_ENABLED='false')
        log = open(f'{temp}/server.log', 'w+')
        proc = subprocess.Popen([os.environ.get('DOTNET_BIN', 'dotnet'), str(binary)], cwd=temp, env=env, stdout=log, stderr=log)
        checks = 0

        def request(path, method='GET', data=None, cookie=None, headers=None, expected=200):
            nonlocal checks
            h = {'Origin': origin}
            if cookie:
                h['Cookie'] = cookie
            if data is not None:
                h['Content-Type'] = 'application/json'
            h.update(headers or {})
            body = data if isinstance(data, bytes) else json.dumps(data).encode() if data is not None else None
            req = urllib.request.Request(origin + path, data=body, method=method, headers=h)
            try:
                response = urllib.request.urlopen(req, timeout=15)
            except urllib.error.HTTPError as error:
                response = error
            raw = response.read()
            assert response.status == expected, f'{method} {path}: expected {expected}, got {response.status}: {raw[:200]!r}'
            checks += 1
            if path.startswith('/api'):
                assert 'no-store' in response.headers.get('Cache-Control', '')
            parsed = json.loads(raw) if 'application/json' in response.headers.get('Content-Type','') else raw
            return parsed, response.headers

        try:
            for _ in range(300):
                if proc.poll() is not None:
                    raise RuntimeError('Isolated server failed to start')
                try:
                    urllib.request.urlopen(origin+'/health', timeout=0.3).close()
                    break
                except (urllib.error.URLError, TimeoutError):
                    time.sleep(.1)
            else:
                raise RuntimeError('Server readiness timed out')
            request('/api/me', expected=401)
            _, h = request('/api/register', 'POST', {'username':'alice','password':'a-strong-password'})
            cookie = h['Set-Cookie'].split(';')[0]
            for attr in ('secure', 'httponly', 'samesite=strict', 'path=/'):
                assert attr in h['Set-Cookie'].lower()
            request('/api/me', cookie=cookie)
            integration,_ = request('/api/integrations/csharp',cookie=cookie)
            assert not integration['connection']['connected'] and integration['subscriptions']==[]
            assert 'tokenCiphertext' not in json.dumps(integration)
            request('/api/integrations/csharp/connect','POST',{'token':'fin_'+'a'*43},cookie,expected=503)
            request('/api/integrations/csharp','DELETE',cookie=cookie)
            _, h = request('/api/login', 'POST', {'username':'alice','password':'a-strong-password'})
            second_cookie = h['Set-Cookie'].split(';')[0]
            _, h = request('/api/register', 'POST', {'username':'bob','password':'another-strong-password'})
            bob = h['Set-Cookie'].split(';')[0]
            request('/api/login', 'POST', {'username':None,'password':None}, expected=400)
            request('/api/register', 'POST', 'not-an-object', expected=400)
            request('/api/register', 'POST', {'username':'unicode','password':'é'*37}, expected=400)
            for bad in ('http://evil.example', 'null', origin.replace('http:', 'https:'), origin+'1'):
                request('/api/expenses','POST',{},cookie, {'Origin':bad,'Referer':origin+'/'}, expected=403)
            request('/api/expenses','POST',{},cookie, {'Sec-Fetch-Site':'same-site'}, expected=403)
            # JSON null, malformed bodies and missing fields must be client errors.
            request('/api/expenses','POST',{},cookie, expected=400)
            request('/api/expenses','POST',b'null',cookie, expected=400)
            request('/api/expenses','POST',b'[]',cookie, expected=400)
            request('/api/expenses','POST',cookie=cookie,headers={'Content-Type':'application/json'},expected=400)
            # Budgets only count the current month.
            this_month = datetime.now(timezone.utc).strftime('%Y-%m-01T00:00:00')
            expense = {'amount':12.5,'currency':'ron','category':'Food','merchant':'Shop','description':'','date':this_month}
            created, _ = request('/api/expenses','POST',expense,cookie)
            assert created['currency'] == 'RON'
            expense_id = created['id']
            request(f'/api/expenses/{expense_id}','PUT',expense,bob,expected=404)
            request(f'/api/expenses/{expense_id}','DELETE',cookie=bob,expected=404)
            page, _ = request('/api/expenses',cookie=bob)
            assert page['total'] == 0
            request('/api/expenses','POST',dict(expense,date='0001-01-01'),cookie,expected=400)
            page,_ = request('/api/expenses?page=2147483647&pageSize=200',cookie=cookie)
            assert page['items'] == [] and page['total'] == 1
            for invalid_query in ('from=9999-12-31', 'from=2026-12-01&to=2026-11-01', 'minAmount=20&maxAmount=10', 'sort=sql-injection', 'page=-1'):
                request('/api/expenses?'+invalid_query,cookie=cookie,expected=400)
            request('/api/budgets','POST',{'category':'Food','currency':'RON','limitAmount':200},cookie)
            request('/api/budgets','POST',{'category':'Food','currency':'EUR','limitAmount':50},cookie)
            ron,_ = request('/api/budgets?currency=RON',cookie=cookie)
            eur,_ = request('/api/budgets?currency=EUR',cookie=cookie)
            assert len(ron)==1 and ron[0]['limit']==200 and ron[0]['spent']==12.5
            assert len(eur)==1 and eur[0]['limit']==50 and eur[0]['spent']==0
            request('/api/budgets/Food?currency=EUR','DELETE',cookie=bob,expected=404)
            request('/api/budgets/Food?currency=EUR','DELETE',cookie=cookie)
            filtered,_ = request('/api/expenses/export?currency=EUR',cookie=cookie)
            assert len(filtered.decode().splitlines()) == 1
            # Spreadsheet formula prefixes must remain inert in CSV exports.
            dangerous = dict(expense,merchant='  =HYPERLINK("example")')
            request('/api/expenses','POST',dangerous,cookie)
            exported,_ = request('/api/expenses/export?search=HYPERLINK',cookie=cookie)
            assert b"'=HYPERLINK" in exported
            request('/api/account/change-password','POST',{'oldPassword':None,'newPassword':'changed-password'},cookie,expected=400)
            _,h = request('/api/account/change-password','POST',{'oldPassword':'a-strong-password','newPassword':'changed-password'},cookie)
            renewed = h['Set-Cookie'].split(';')[0]
            request('/api/me',cookie=second_cookie,expected=401)
            request('/api/me',cookie=renewed)
            insights,_ = request('/api/insights?currency=RON',cookie=renewed)
            assert insights['currency']=='RON' and insights['spentToDate']>=0 and len(insights['daily'])>=1
            request('/api/recurring?currency=RON',cookie=renewed)
            request('/api/account/revoke-sessions','POST',cookie=renewed)
            request('/api/me',cookie=renewed,expected=401)
            print(f'PASS: {checks} HTTP checks; authentication, cookies, revocation, CSRF, validation, tenant isolation and caching')
        except Exception:
            # Logs remain private within this temporary directory; print only startup errors if needed.
            raise
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill(); proc.wait()
            log.close()


if __name__ == '__main__':
    main()
