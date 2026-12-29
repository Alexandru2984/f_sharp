#!/usr/bin/env python3
"""One full account must not take the service away from others.

Runs an isolated server with the heap that the production memory limit leaves,
fills one synthetic account and requests its analytics concurrently.
"""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
ROWS = 50_000
ANALYTICS = ['stats', 'categories', 'trends', 'currencies', 'budgets', 'insights', 'recurring', 'reports/monthly',
             'integrations/csharp',
             'overview', 'cashflow', 'merchants', 'reports/yearly']


def main():
    binary = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix='finance-limits-') as temp:
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        origin = f'http://127.0.0.1:{port}'
        env = dict(os.environ, DB_PATH=f'{temp}/test.db', KEYS_DIR=f'{temp}/keys', PUBLIC_DIR=str(ROOT/'public'),
                   ALLOWED_ORIGINS=origin, ASPNETCORE_URLS=origin, ADMIN_USERNAME='', ADMIN_PASSWORD='',
                   ASPNETCORE_ENVIRONMENT='Production', CSHARP_INTEGRATION_ENABLED='false',
                   MAX_EXPENSES_PER_USER=str(ROWS),
                   DOTNET_GCHeapHardLimit=hex(192*1024*1024))  # .NET uses 75% of the unit's MemoryMax=256M

        def request(path, method='GET', data=None, cookie=None):
            headers = {'Origin': origin, 'Content-Type': 'application/json', **({'Cookie': cookie} if cookie else {})}
            req = urllib.request.Request(origin+path, method=method, headers=headers,
                                         data=json.dumps(data).encode() if data is not None else None)
            try:
                response = urllib.request.urlopen(req, timeout=30)
            except urllib.error.HTTPError as error:
                response = error
            return response.status, response.read(), response.headers

        def register(name):
            status, _, headers = request('/api/register', 'POST', {'username': name, 'password': 'a-synthetic-password'})
            assert status == 200, status
            return headers['Set-Cookie'].split(';')[0]

        with open(f'{temp}/server.log', 'wb') as log:
            process = subprocess.Popen([os.environ.get('DOTNET_BIN', 'dotnet'), str(binary)], cwd=temp, env=env, stdout=log, stderr=log)
            try:
                for _ in range(100):
                    try:
                        urllib.request.urlopen(origin+'/health', timeout=.3).close()
                        break
                    except OSError:
                        time.sleep(.1)
                full, other = register('full_account'), register('other_account')
                now = datetime.now(timezone.utc).replace(tzinfo=None)
                with sqlite3.connect(f'{temp}/test.db') as db:
                    db.executemany(
                        "INSERT INTO Expenses(UserId,Amount,Currency,Category,Merchant,Description,Date,CreatedAt) VALUES(1,?,'RON',?,?,?,?,?)",
                        ((i % 900 + 1.25, f'c{i % 40}'.ljust(100, 'x'), f'm{i % 5000}'.ljust(200, 'y'), 'd'*500,
                          str(now - timedelta(hours=i % 20000))[:19], str(now)[:19]) for i in range(ROWS)))
                db.close()

                expense = {'amount': 1, 'currency': 'RON', 'category': 'a', 'merchant': 'b', 'description': '', 'date': '2026-06-01T12:00:00'}
                # Every report works on a full account. In a crowd some of them are told to come back later.
                for name in ANALYTICS:
                    status, body, _ = request('/api/'+name, cookie=full)
                    assert status == 200, (name, status, body[:200])
                with ThreadPoolExecutor(10) as pool:
                    analytics = [pool.submit(request, '/api/'+name, cookie=full) for name in ANALYTICS*2]
                    others = [pool.submit(request, '/api/expenses', 'POST', expense, other) for _ in range(5)]
                    statuses = [f.result()[0] for f in analytics]
                    assert set(statuses) <= {200, 503} and statuses.count(200) >= 2, statuses
                    assert [f.result()[0] for f in others] == [200]*5

                status, body, _ = request('/api/expenses', 'POST', expense, full)
                assert status == 409 and str(ROWS) in json.loads(body)['error'], (status, body[:200])
                status, body, _ = request('/api/expenses/export', cookie=full)
                assert status == 200 and body.count(b'\n') == ROWS+1, (status, body.count(b'\n'))
                status, body, _ = request('/api/expenses?page=250&pageSize=200', cookie=full)
                assert status == 200 and len(json.loads(body)['items']) == 200
                assert process.poll() is None
                print(f'PASS: {ROWS} rows in one account, {len(statuses)} concurrent analytics requests, full export, other accounts unaffected')
            finally:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


if __name__ == '__main__':
    main()
