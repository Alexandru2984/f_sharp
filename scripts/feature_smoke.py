#!/usr/bin/env python3
"""Walk through the account, planning and review features over real HTTP."""
import base64
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
from pathlib import Path
import sqlite3
import struct
import sys
import time

from security_smoke import PASSWORD, Server


def totp(secret, drift=0):
    """An independent RFC 6238 implementation, so the server is not checked against itself."""
    digest = hmac.new(base64.b32decode(secret), struct.pack('>Q', int(time.time()) // 30 + drift), hashlib.sha1).digest()
    offset = digest[-1] & 15
    return f'{(struct.unpack(">I", digest[offset:offset+4])[0] & 0x7fffffff) % 1000000:06d}'


def fresh_step():
    """Codes are allowed one step of drift; never start right before a step ends."""
    left = 30 - time.time() % 30
    if left < 8:
        time.sleep(left + .1)


class Client:
    def __init__(self, server, name, address):
        self.server, self.name, self.address = server, name, address
        self.cookie = ''

    def register(self):
        status, body, headers = self.server.request('/api/register', 'POST', {'username': self.name, 'password': PASSWORD}, address=self.address)
        assert status == 200, body
        self.cookie, self.codes = self.server.cookies(headers), body['recoveryCodes']
        return self

    def __call__(self, method, path, data=None, expect=200):
        status, body, headers = self.server.request(path, method, data, self.cookie, self.address)
        assert status == expect, (method, path, status, body)
        self.headers = headers
        return body

    def sign_in(self, expect=200, password=PASSWORD, **extra):
        body = self('POST', '/api/login', {'username': self.name, 'password': password, **extra}, expect)
        if expect == 200:
            self.cookie = self.server.cookies(self.headers)
        return body


def second_step(server):
    ana = Client(server, 'ana', '192.0.2.1').register()
    assert len(set(ana.codes)) == 8
    fresh_step()
    ana('POST', '/api/account/second-step/start', {'password': 'not the password'}, 400)
    setup = ana('POST', '/api/account/second-step/start', {'password': PASSWORD})
    assert setup['qrPath'].startswith('M') and setup['qrSize'] > 29
    ana('POST', '/api/account/second-step/enable', {'code': '000000'}, 400)
    assert ana('GET', '/api/me')['secondStep'] is False
    codes = ana('POST', '/api/account/second-step/enable', {'code': totp(setup['secret'], -1)})['recoveryCodes']
    me = ana('GET', '/api/me')
    assert me['secondStep'] is True and me['recoveryCodesLeft'] == 8

    assert ana.sign_in(401)['code'] == 'second-factor-required'
    assert ana.sign_in(401, code='123')['code'] == 'second-factor-invalid'
    # A wrong password never reveals that a second step exists.
    assert 'code' not in ana.sign_in(401, password='wrong password', code='123456')
    code = totp(setup['secret'])
    ana.sign_in(code=code[:3] + ' ' + code[3:])
    assert ana.sign_in(401, code=code)['code'] == 'second-factor-invalid', 'a code works once'
    ana.sign_in(code=codes[0].lower())
    ana.sign_in(401, code=codes[0])
    assert ana('GET', '/api/me')['recoveryCodesLeft'] == 7

    # Forgotten password: a recovery code alone is not enough while the second step is on.
    phone = Client(server, 'ana', '192.0.2.9')
    recover = {'username': 'ana', 'recoveryCode': codes[1], 'newPassword': 'a brand new secret'}
    assert phone('POST', '/api/recover', recover, 401)['code'] == 'second-factor-required'
    phone('POST', '/api/recover', {**recover, 'code': codes[2]}, 401)
    phone('POST', '/api/recover', {**recover, 'code': totp(setup['secret'], 1)})
    ana('GET', '/api/me', expect=401)
    with sqlite3.connect(server.db) as db:
        stored = db.execute("SELECT TotpSecret FROM Users WHERE Username='ana'").fetchone()[0]
    db.close()
    assert setup['secret'] not in stored, 'the secret is encrypted at rest'
    phone.cookie = server.cookies(phone.headers)
    for problem in (400, 400):
        phone('POST', '/api/account/second-step/disable', {'password': PASSWORD, 'code': codes[3]}, problem)
    phone('POST', '/api/account/second-step/disable', {'password': 'a brand new secret'}, 401)
    phone('POST', '/api/account/second-step/disable', {'password': 'a brand new secret', 'code': codes[3]})
    assert phone('GET', '/api/me')['secondStep'] is False


def recovery(server):
    dan = Client(server, 'dan', '192.0.2.20').register()
    recover = {'username': 'DAN', 'recoveryCode': dan.codes[0], 'newPassword': 'entirely different words'}
    other = Client(server, 'dan', '192.0.2.21')
    other('POST', '/api/recover', {**recover, 'newPassword': 'short'}, 400)
    unknown = other('POST', '/api/recover', {**recover, 'username': 'nobody'}, 401)
    wrong = other('POST', '/api/recover', {**recover, 'recoveryCode': 'AAAA-BBBB-CCCC-DDDD'}, 401)
    assert unknown == wrong, 'the answer does not reveal which usernames exist'
    assert other('POST', '/api/recover', recover)['recoveryCodesLeft'] == 7
    dan('GET', '/api/me', expect=401)
    other('POST', '/api/recover', recover, 401)
    dan.sign_in(401)
    dan.sign_in(password='entirely different words')
    renewed = dan('POST', '/api/account/recovery-codes', {'password': 'entirely different words'})['recoveryCodes']
    assert not set(renewed) & set(dan.codes)
    kinds = [e['kind'] for e in dan('GET', '/api/account/sessions')['events']]
    assert {'password-recovered', 'recovery-codes-renewed'} <= set(kinds)


def guests(server):
    guest = Client(server, 'guest', '192.0.2.30')
    guest('POST', '/api/guest', {'timeZone': 'Europe/Bucharest'})
    guest.cookie = server.cookies(guest.headers)
    me = guest('GET', '/api/me')
    assert me['guest'] and me['timeZone'] == 'Europe/Bucharest' and me['expiresAt'].endswith('Z')
    assert guest('GET', '/api/overview')['alertCount'] >= 4
    guest('POST', '/api/guest', {}, 409)
    guest('POST', '/api/account/second-step/start', {'password': 'x'}, 409)
    guest('POST', '/api/account/change-password', {'oldPassword': '!', 'newPassword': 'some long new password'}, 400)
    guest('POST', '/api/login', {'username': me['username'], 'password': '!'}, 401)
    guest('POST', '/api/account/claim', {'username': 'x', 'password': PASSWORD, 'keepData': True}, 400)
    assert len(guest('POST', '/api/account/claim', {'username': 'maria', 'password': PASSWORD, 'keepData': False})['recoveryCodes']) == 8
    guest('GET', '/api/me', expect=401)
    guest.cookie = server.cookies(guest.headers) or guest.cookie
    maria = Client(server, 'maria', '192.0.2.31')
    maria.sign_in()
    me = maria('GET', '/api/me')
    assert not me['guest'] and me['timeZone'] == 'Europe/Bucharest'
    assert maria('GET', '/api/expenses')['total'] == 0
    maria('POST', '/api/account/claim', {'username': 'again', 'password': PASSWORD, 'keepData': True}, 409)
    # An expired guest loses access at once, before the cleanup runs.
    late = Client(server, 'guest', '192.0.2.32')
    late('POST', '/api/guest', {'timeZone': 'nonsense'})
    late.cookie = server.cookies(late.headers)
    assert late('GET', '/api/me')['timeZone'] == ''
    with sqlite3.connect(server.db, timeout=20) as db:
        db.execute("UPDATE Users SET ExpiresAt='2020-01-01 00:00:00' WHERE IsGuest=1")
    db.close()
    late('GET', '/api/me', expect=401)


def planning(server):
    eva, eve = Client(server, 'eva', '192.0.2.40').register(), Client(server, 'eve', '192.0.2.41').register()
    today = datetime.now(timezone.utc).strftime('%Y-%m-%d')
    pay = {'amount': 2500, 'currency': 'eur', 'source': 'Salary', 'note': None, 'date': today}
    income = eva('POST', '/api/incomes', pay)
    assert income['currency'] == 'EUR'
    eva('POST', '/api/incomes', {**pay, 'amount': 0}, 400)
    eve('PUT', f"/api/incomes/{income['id']}", pay, 404)
    eve('DELETE', f"/api/incomes/{income['id']}", expect=404)
    eva('PUT', f"/api/incomes/{income['id']}", {**pay, 'amount': 2600})
    eva('POST', '/api/expenses', {'amount': 100, 'currency': 'EUR', 'category': 'Food', 'merchant': 'Bio Markt', 'description': '', 'date': today})
    flow = eva('GET', '/api/cashflow')
    assert flow['currency'] == 'EUR' and len(flow['months']) == 12
    assert [flow['months'][-1][k] for k in ('income', 'spent', 'net')] == [2600, 100, 2500]

    goal = eva('POST', '/api/goals', {'name': 'Bike', 'targetAmount': 900, 'currency': 'EUR', 'deadline': None})['id']
    eva('POST', f'/api/goals/{goal}/entries', {'amount': 300, 'note': 'start', 'date': today})
    eva('POST', f'/api/goals/{goal}/entries', {'amount': -301, 'note': '', 'date': today}, 409)
    eve('POST', f'/api/goals/{goal}/entries', {'amount': 5, 'note': '', 'date': today}, 404)
    saved = eva('GET', '/api/goals')[0]
    assert saved['saved'] == 300 and saved['percentage'] == 33.3 and eve('GET', '/api/goals') == []
    eve('DELETE', f"/api/goals/{goal}/entries/{saved['entries'][0]['id']}", expect=404)
    eva('DELETE', f"/api/goals/{goal}/entries/{saved['entries'][0]['id']}")
    eva('PUT', f'/api/goals/{goal}', {'name': 'E-bike', 'targetAmount': 1900, 'currency': 'EUR', 'deadline': '2030-01-01'})
    eva('DELETE', f'/api/goals/{goal}')

    rule = eva('POST', '/api/rules', {'pattern': 'bio', 'matchKind': 'contains', 'category': 'Groceries'})
    assert rule['matching'] == 1
    eve('POST', f"/api/rules/{rule['rule']['id']}/apply", expect=404)
    assert eva('POST', f"/api/rules/{rule['rule']['id']}/apply")['changed'] == 1
    assert eva('GET', '/api/expenses')['items'][0]['category'] == 'Groceries'
    eva('DELETE', f"/api/rules/{rule['rule']['id']}")

    assert eva('PUT', '/api/preferences', {'timeZone': 'Asia/Tokyo', 'currency': 'ron'})['currency'] == 'RON'
    eva('PUT', '/api/preferences', {'timeZone': '../etc/passwd', 'currency': ''}, 400)
    tokyo = (datetime.now(timezone.utc) + timedelta(hours=9)).strftime('%Y-%m-%d')
    overview = eva('GET', '/api/overview')
    assert overview['today'] in (tokyo, (datetime.now(timezone.utc) + timedelta(hours=9)).strftime('%Y-%m-%d')) and overview['currency'] == 'RON'
    assert eva('GET', '/api/overview?currency=EUR')['spent'] == 100


def review(server):
    leo, liv = Client(server, 'leo', '192.0.2.50').register(), Client(server, 'liv', '192.0.2.51').register()
    leo('POST', '/api/demo-data')
    overview = leo('GET', '/api/overview')
    assert overview['alertCount'] >= 4 and overview['goals'] and overview['budgets'] and overview['income'] >= 0
    assert overview['projected'] >= overview['spent'] > 0 or overview['dayOfMonth'] == 1
    findings = leo('GET', '/api/anomalies')
    hike = next(f for f in findings if f['ruleCode'] == 'SUB_HIKE')
    assert hike['merchant'] == 'Netflix' and hike['typical'] == 15.99 and hike['amount'] == 19.99
    leo('PATCH', f"/api/anomalies/{hike['id']}/resolve")
    assert leo('GET', '/api/anomalies?status=dismissed')[0]['id'] == hike['id']
    liv('PATCH', f"/api/anomalies/{hike['id']}/reopen", expect=404)
    leo('PATCH', f"/api/anomalies/{hike['id']}/reopen")
    night = next(f for f in findings if f['ruleCode'] == 'NIGHT')
    liv('POST', f"/api/anomalies/{night['id']}/mute", expect=404)
    leo('POST', f"/api/anomalies/{night['id']}/mute")
    detection = leo('GET', '/api/detection')
    assert detection['mutes'] == [{'id': detection['mutes'][0]['id'], 'ruleCode': 'NIGHT', 'merchant': 'CityBar'}]
    assert all(f['ruleCode'] != 'NIGHT' for f in leo('GET', '/api/anomalies'))
    liv('DELETE', f"/api/detection/mutes/{detection['mutes'][0]['id']}", expect=404)
    leo('DELETE', f"/api/detection/mutes/{detection['mutes'][0]['id']}")
    settings = detection['settings']
    assert settings == detection['defaults']
    leo('POST', '/api/detection/preview', {**settings, 'burstCount': 1}, 400)
    leo('PUT', '/api/detection', {'disabledRules': []}, 400)
    quiet = {**settings, 'disabledRules': detection['rules']}
    assert leo('POST', '/api/detection/preview', quiet) == {'total': 0, 'rules': []}
    assert leo('POST', '/api/detection/preview', settings)['total'] >= 4
    leo('PUT', '/api/detection', quiet)
    assert leo('GET', '/api/anomalies') == [] and leo('GET', '/api/detection')['settings'] == quiet
    leo('PUT', '/api/detection', settings)
    assert leo('POST', '/api/anomalies/resolve-all')['resolved'] >= 4

    year = leo('GET', '/api/reports/yearly')
    assert year['total'] == round(sum(d['total'] for d in year['days']), 2) == round(sum(m['total'] for m in year['months']), 2)
    assert leo('GET', '/api/reports/yearly?year=1999')['count'] == 0
    leo('GET', '/api/reports/yearly?year=abc', expect=400)
    assert leo('GET', '/api/merchants')[0]['count'] > 5
    assert leo('GET', '/api/merchants/detail?name=Netflix')['count'] >= 7
    leo('GET', '/api/merchants/detail?name=Nowhere', expect=404)
    assert isinstance(leo('GET', '/api/budgets/suggestions')['suggestions'], list)
    calendar = leo('GET', '/api/recurring/calendar.ics').decode()
    assert leo.headers['Content-Type'].startswith('text/calendar') and 'Netflix' in calendar and calendar.startswith('BEGIN:VCALENDAR\r\n')

    ids = [e['id'] for e in leo('GET', '/api/expenses?pageSize=3')['items']]
    assert liv('POST', '/api/expenses/bulk', {'ids': ids, 'action': 'delete'})['changed'] == 0
    assert leo('POST', '/api/expenses/bulk', {'ids': ids, 'action': 'categorize', 'category': 'Reviewed'})['changed'] == 3
    leo('POST', '/api/expenses/bulk', {'ids': ids, 'action': 'categorize', 'category': ' '}, 400)
    leo('POST', '/api/expenses/bulk', {'ids': [], 'action': 'delete'}, 400)
    leo('POST', '/api/expenses/bulk', {'ids': ids, 'action': 'drop'}, 400)
    assert leo('POST', '/api/categories/rename', {'from': 'Reviewed', 'to': 'Checked'})['changed'] == 3
    assert leo('POST', '/api/expenses/bulk', {'ids': ids, 'action': 'delete'})['changed'] == 3


def passkeys(server):
    """The browser suite covers real answers; here nothing but a real one may get through."""
    lea, guest = Client(server, 'lea', '192.0.2.70').register(), Client(server, 'guest', '192.0.2.71')
    asked = guest('POST', '/api/passkey/start')
    assert asked['userVerification'] == 'required' and asked['allowCredentials'] == [] and len(asked['challenge']) >= 43
    cookie = guest.headers['Set-Cookie'].lower()
    assert cookie.startswith('__host-') and 'httponly' in cookie and 'secure' in cookie and 'samesite=strict' in cookie, cookie
    guest.cookie = server.cookies(guest.headers)
    for answer in ({}, {'passkey': ''}, {'passkey': '{}'}, {'passkey': 'x' * 5000}):
        guest('POST', '/api/passkey/login', answer, 401)
    guest.cookie = ''
    guest('POST', '/api/guest', {'timeZone': 'UTC'})
    guest.cookie = server.cookies(guest.headers)
    guest('POST', '/api/account/passkeys/start', {'password': 'x'}, 409)
    guest('POST', '/api/account/passkeys', {'passkey': '{}'}, 401)

    lea('POST', '/api/account/passkeys/confirm', {}, 409)
    lea('POST', '/api/account/passkeys/start', {}, 400)
    # A made-up passkey is no way around the password.
    for path in ('passkeys/start', 'second-step/start', 'recovery-codes', 'clear', 'delete'):
        lea('POST', '/api/account/' + path, {'passkey': '{}'}, 400)
    lea('POST', '/api/account/change-password', {'passkey': '{}', 'newPassword': 'some long new password'}, 400)
    assert lea('POST', '/api/account/passkeys/start', {'password': PASSWORD})['user']['name'] == 'lea'
    lea('POST', '/api/account/passkeys', {'passkey': '{}', 'name': 'two\nlines'}, 400)
    lea('POST', '/api/account/passkeys', {'passkey': '{}'}, 400)
    lea('DELETE', '/api/account/passkeys/1', expect=404)
    assert lea('GET', '/api/account/passkeys') == [] and lea('GET', '/api/me')['passkeys'] == 0
    lea.sign_in()


def own_data(server):
    kim, kai = Client(server, 'kim', '192.0.2.60').register(), Client(server, 'kai', '192.0.2.61').register()
    for client in (kim, kai):
        client('POST', '/api/demo-data')
    export = kim('GET', '/api/account/export')
    assert 'attachment' in kim.headers['Content-Disposition']
    assert export['username'] == 'kim' and len(export['expenses']) == kim('GET', '/api/expenses')['total'] and export['goals']
    kim('POST', '/api/account/clear', {'password': 'wrong password'}, 400)
    kim('POST', '/api/account/clear', {'password': PASSWORD})
    assert kim('GET', '/api/expenses')['total'] == 0
    kim('POST', '/api/account/delete', {}, 400)
    kim('POST', '/api/account/delete', {'password': PASSWORD})
    kim('GET', '/api/me', expect=401)
    kim.sign_in(401)
    assert kai('GET', '/api/expenses')['total'] > 100
    # Guessing through a borrowed session is limited like the sign-in form.
    for _ in range(10):
        kai('POST', '/api/account/delete', {'password': 'wrong password'}, 400)
    kai('POST', '/api/account/delete', {'password': PASSWORD}, 429)


def public(server):
    visitor = Client(server, '', '192.0.2.70')
    start = visitor('GET', '/api/playground')
    assert len(start['merchants']) == 4 and len(start['recent']) == 5
    probe = {'merchant': 'Streamly', 'amount': 15.99, 'hour': 9, 'twice': False}
    assert visitor('POST', '/api/playground', probe)['findings'][0]['ruleCode'] == 'SUB_HIKE'
    assert visitor('POST', '/api/playground', {**probe, 'amount': 11.99})['findings'] == []
    visitor('POST', '/api/playground', {**probe, 'merchant': 'x'}, 400)
    for path in ('overview', 'cashflow', 'merchants', 'reports/yearly', 'detection', 'incomes', 'goals', 'rules', 'account/export', 'recurring/calendar.ics'):
        visitor('GET', '/api/'+path, expect=401)
    for path in ('expenses/bulk', 'categories/rename', 'anomalies/resolve-all', 'account/delete', 'account/claim', 'account/clear', 'account/second-step/start'):
        visitor('POST', '/api/'+path, {}, 401)
    # A foreign page cannot trigger any of the new changes either.
    for method, path in (('POST', '/api/guest'), ('POST', '/api/recover'), ('PUT', '/api/detection'), ('DELETE', '/api/goals/1')):
        assert server.request(path, method, {}, headers={'Origin': 'https://evil.example'})[0] == 403


def main():
    checks = (second_step, recovery, guests, planning, review, passkeys, own_data, public)
    with Server(Path(sys.argv[1]).resolve()) as server, ThreadPoolExecutor(len(checks)) as pool:
        for run in [pool.submit(check, server) for check in checks]:
            run.result()
        assert b'Unhandled' not in Path(server.log.name).read_bytes()
    print('PASS: second step, recovery codes, passkeys, guests, income, goals, rules, findings, detection settings, reports, bulk changes, export and deletion')


if __name__ == '__main__':
    main()
