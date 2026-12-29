#!/usr/bin/env python3
"""Repeat the abuse cases found in the security review against a disposable server."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
import json
import os
from pathlib import Path
import re
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
PASSWORD = 'three quiet otters'


class Server:
    """An isolated instance with a small thread allowance, as in production."""

    def __init__(self, binary, **extra):
        self.temp = tempfile.TemporaryDirectory(prefix='finance-security-')
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            self.port = sock.getsockname()[1]
        self.origin = f'http://127.0.0.1:{self.port}'
        self.db = f'{self.temp.name}/test.db'
        env = dict(os.environ, DB_PATH=self.db, KEYS_DIR=f'{self.temp.name}/keys', PUBLIC_DIR=str(ROOT/'public'),
                   ALLOWED_ORIGINS=self.origin, ASPNETCORE_URLS=self.origin, ADMIN_USERNAME='', ADMIN_PASSWORD='',
                   ASPNETCORE_ENVIRONMENT='Production', CSHARP_INTEGRATION_ENABLED='false',
                   DOTNET_ThreadPool_ForceMaxWorkerThreads='0x18', **extra)
        self.log = open(f'{self.temp.name}/server.log', 'wb')
        self.process = subprocess.Popen([os.environ.get('DOTNET_BIN', 'dotnet'), str(binary)], cwd=self.temp.name,
                                        env=env, stdout=self.log, stderr=self.log)

    def __enter__(self):
        for _ in range(300):
            assert self.process.poll() is None, 'Isolated server failed to start'
            if self.request('/health', timeout=1)[0] == 200:
                return self
            time.sleep(.1)
        raise RuntimeError('Server readiness timed out')

    def __exit__(self, *_):
        self.process.terminate()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        self.log.close()
        self.temp.cleanup()

    def request(self, path, method='GET', data=None, cookie=None, address=None, timeout=30, headers=None):
        # Loopback is the trusted proxy, so the forwarded address stands for the visitor.
        head = {'Origin': self.origin, 'Content-Type': 'application/json', **(headers or {})}
        if cookie:
            head['Cookie'] = cookie
        if address:
            head['X-Forwarded-For'] = address
        req = urllib.request.Request(self.origin+path, method=method, headers=head,
                                     data=json.dumps(data).encode() if data is not None else None)
        try:
            response = urllib.request.urlopen(req, timeout=timeout)
        except urllib.error.HTTPError as error:
            response = error
        except OSError as error:
            return type(error).__name__, b'', {}
        raw = response.read()
        kind = response.headers.get('Content-Type', '')
        return response.status, json.loads(raw) if 'json' in kind and raw else raw, response.headers

    def cookies(self, headers):
        return '; '.join(value.split(';')[0] for value in headers.get_all('Set-Cookie') or [])

    def register(self, name, address):
        status, body, headers = self.request('/api/register', 'POST', {'username': name, 'password': PASSWORD}, address=address)
        assert status == 200, (status, body)
        return self.cookies(headers)


def protected_routes():
    """Every route behind the sign-in, read from the application itself."""
    source = (ROOT/'src/FinanceAnomalyDetector/Program.fs').read_text()
    block = source[source.index('let apiRoutes ='):source.index('let webApp =')]
    method = None
    for line in block.splitlines():
        if found := re.match(r'\s+(GET|POST|PUT|DELETE|PATCH) >=> choose', line):
            method = found[1]
        elif found := re.match(r'\s+routef? "([^"]+)"', line):
            yield method, found[1].replace('%i', '1').replace('%s', 'x')


def strangers(server):
    routes = list(protected_routes())
    assert len(routes) > 70, len(routes)
    # Without a session nothing answers; a request sent by another site is refused before that.
    for number, (method, path) in enumerate(routes):
        data = None if method == 'GET' else {}
        status, body, _ = server.request(path, method, data, address=f'198.51.100.{number}')
        assert status == 401 and body == {'error': 'Unauthorized'}, (method, path, status, body)
        if method != 'GET':
            status, _, _ = server.request(path, method, data, address=f'198.51.100.{number}', headers={'Origin': 'https://evil.example'})
            assert status == 403, (method, path, status)


def headers(server):
    for path in ('/', '/app', '/docs', '/nowhere', '/js/app.js', '/api/me'):
        _, _, sent = server.request(path)
        policy = sent['Content-Security-Policy']
        assert "default-src 'none'" in policy and "require-trusted-types-for 'script'" in policy and 'unsafe' not in policy, (path, policy)
        assert "frame-ancestors 'none'" in policy and sent['X-Content-Type-Options'] == 'nosniff' and sent['Cross-Origin-Opener-Policy'] == 'same-origin', path


def contact(server):
    status, body, sent = server.request('/.well-known/security.txt')
    assert status == 200 and sent['Content-Type'].startswith('text/plain'), (status, sent['Content-Type'])


def sessions(server):
    first = server.register('olivia', '192.0.2.1')
    status, _, headers = server.request('/api/login', 'POST', {'username': 'OLIVIA', 'password': PASSWORD, 'remember': True},
                                        headers={'User-Agent': 'Mozilla/5.0 (Android 16) Firefox/150.0'}, address='192.0.2.77')
    second = server.cookies(headers)
    assert status == 200 and 'expires=' in headers['Set-Cookie'].lower(), 'remembered sign-in persists'
    listed = server.request('/api/account/sessions', cookie=first)[1]
    assert len(listed['sessions']) == 2 and sum(s['current'] for s in listed['sessions']) == 1
    phone = next(s for s in listed['sessions'] if not s['current'])
    assert phone['client'] == 'Firefox on Android' and phone['network'] == '192.0.2.*', phone
    # Another account can neither see nor end it.
    stranger = server.register('stranger', '192.0.2.2')
    assert server.request('/api/account/sessions/'+phone['id'], 'DELETE', cookie=stranger)[0] == 404
    assert server.request('/api/me', cookie=second)[0] == 200
    assert server.request('/api/account/sessions/'+phone['id'], 'DELETE', cookie=first)[0] == 200
    assert server.request('/api/me', cookie=second)[0] == 401, 'an ended session stays ended'
    # A copied cookie is worthless after signing out.
    assert server.request('/api/logout', 'POST', cookie=first)[0] == 200
    assert server.request('/api/me', cookie=first)[0] == 401, 'cookie replay after logout'
    kinds = {e['kind'] for e in listed['events']}
    assert {'account-created', 'signed-in'} <= kinds, kinds


def names(server):
    for name in ('Olivia', 'olivia\n', 'oli via'):
        assert server.request('/api/register', 'POST', {'username': name, 'password': PASSWORD}, address='192.0.2.3')[0] == 400, name
    for weak in ('password12345', '012345678901', 'aaaaaaaaaaaaaaaa', 'newcomer-2026!'):
        assert server.request('/api/register', 'POST', {'username': 'newcomer', 'password': weak}, address='192.0.2.4')[0] == 400, weak
    cookie = server.register('validator', '192.0.2.5')
    assert server.request('/api/budgets', 'POST', {'category': 'x', 'currency': 'USD\n', 'limitAmount': 5}, cookie)[0] == 400
    expense = {'amount': 5, 'currency': 'USD', 'category': 'a\nb', 'merchant': 'm', 'description': '', 'date': '2026-06-01'}
    assert server.request('/api/expenses', 'POST', expense, cookie)[0] == 400


def guessing(server):
    known = server.register('target', '192.0.2.10')
    guess = lambda i, cookie=None: server.request('/api/login', 'POST', {'username': 'target', 'password': f'wrong guess {i}'},
                                                  cookie=cookie, address=f'198.51.100.{i}')
    with ThreadPoolExecutor(10) as pool:
        statuses = [r[0] for r in pool.map(guess, range(1, 41))]
    assert statuses.count(401) == 10 and statuses.count(429) == 30, statuses
    login = {'username': 'target', 'password': PASSWORD}
    status, _, headers = server.request('/api/login', 'POST', login, address='198.51.100.200')
    assert status == 429 and int(headers['Retry-After']) > 0, 'an unknown browser waits'
    # The owner's own browser still gets in while strangers are locked out.
    assert server.request('/api/login', 'POST', login, cookie=known, address='198.51.100.201')[0] == 200
    failed = [e for e in server.request('/api/account/sessions', cookie=known)[1]['events'] if e['kind'] == 'sign-in-failed']
    assert len(failed) == 1 and failed[0]['times'] == 10, failed
    # A hostile page cannot spend a visitor's sign-in allowance.
    for _ in range(15):
        assert server.request('/api/login', 'POST', login, address='192.0.2.50', headers={'Origin': 'https://evil.example'})[0] == 403
    assert server.request('/api/login', 'POST', {'username': 'nobody', 'password': PASSWORD}, address='192.0.2.50')[0] == 401


def slow_uploads(server):
    cookie = server.register('trickle', '192.0.2.20')
    held = []
    for _ in range(3):
        raw = socket.create_connection(('127.0.0.1', server.port))
        raw.sendall((f'POST /api/imports/inspect HTTP/1.1\r\nHost: 127.0.0.1:{server.port}\r\nOrigin: {server.origin}\r\nCookie: {cookie}\r\n'
                     'Content-Type: multipart/form-data; boundary=x\r\nContent-Length: 100000\r\n\r\n--x\r\n').encode())
        held.append(raw)
    time.sleep(.5)
    other = server.register('importer', '192.0.2.21')
    body = '--b\r\nContent-Disposition: form-data; name="file"; filename="a.csv"\r\n\r\nDate,Amount\r\n2026-01-01,5\r\n--b--\r\n'
    req = urllib.request.Request(server.origin+'/api/imports/inspect', method='POST', data=body.encode(), headers={
        'Origin': server.origin, 'Cookie': other, 'Content-Type': 'multipart/form-data; boundary=b'})
    with urllib.request.urlopen(req, timeout=10) as response:
        assert response.status == 200
    for raw in held:
        raw.close()


def engine_load(server):
    accounts = [server.register(f'load{i}', f'203.0.113.{i}') for i in range(1, 6)]
    now = datetime.now()
    with sqlite3.connect(server.db, timeout=20) as db:
        for (user,) in db.execute("SELECT Id FROM Users WHERE Username LIKE 'load%'").fetchall():
            db.executemany("INSERT INTO Expenses(UserId,Amount,Currency,Category,Merchant,Description,Date,CreatedAt) VALUES(?,5,'USD','c','m','',?,?)",
                           ((user, str(now-timedelta(minutes=30*i))[:19], str(now)[:19]) for i in range(20000)))
    db.close()
    worst, stop = [0.0], threading.Event()

    def watch():
        while not stop.is_set():
            begin = time.monotonic()
            assert server.request('/health', timeout=20)[0] == 200
            worst[0] = max(worst[0], time.monotonic()-begin)
            time.sleep(.05)
    watcher = threading.Thread(target=watch)
    watcher.start()
    with ThreadPoolExecutor(60) as pool:
        results = [r[0] for r in pool.map(lambda c: server.request('/api/anomalies/run', 'POST', cookie=c), accounts*12)]
    stop.set()
    watcher.join()
    # How many get a place depends on the speed of the machine; everybody gets one once the crowd is gone.
    assert set(results) <= {200, 503} and results.count(200) >= 2, results
    for cookie in accounts:
        assert server.request('/api/anomalies/run', 'POST', cookie=cookie)[0] == 200
    assert worst[0] < 3, f'health check waited {worst[0]:.1f}s'
    return worst[0]


def storage_ceiling(binary):
    with Server(binary, MAX_DATABASE_MB='1') as server:
        cookie = server.register('hoarder', '192.0.2.30')
        expense = {'amount': 5, 'currency': 'USD', 'category': 'a', 'merchant': 'm', 'description': 'd'*500, 'date': '2026-06-01'}
        assert server.request('/api/expenses', 'POST', expense, cookie)[0] == 200
        with sqlite3.connect(server.db) as db:
            db.executemany("INSERT INTO Expenses(UserId,Amount,Currency,Category,Merchant,Description,Date,CreatedAt) VALUES(1,5,'USD','c','m',?,'2026-01-01','2026-01-01')",
                           (('d'*500,) for _ in range(2000)))
        db.close()
        status, body, _ = server.request('/api/expenses', 'POST', expense, cookie)
        assert status == 409 and 'storage limit' in body['error'], (status, body)
        assert server.request('/api/expenses', cookie=cookie)[1]['total'] == 2001


def main():
    binary = Path(sys.argv[1]).resolve()
    with ThreadPoolExecutor(1) as pool:
        ceiling = pool.submit(storage_ceiling, binary)
        with Server(binary) as server:
            for check in (strangers, headers, contact, sessions, names, guessing, slow_uploads):
                check(server)
            worst = engine_load(server)
        ceiling.result()
    print(f'PASS: every protected route refuses strangers and other sites, page headers, session revocation, lookalike names, per-account guessing limit, slow uploads, storage ceiling; '
          f'health answered within {worst:.2f}s during 60 parallel engine runs')


if __name__ == '__main__':
    main()
