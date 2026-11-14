#!/usr/bin/env python3
"""Full C#→F# probe: isolated network, fresh PostgreSQL, synthetic accounts and private TLS CA.
Run as root with --csharp-image <tested image> --postgres-image <local PostgreSQL image>.
No production environment file, database, token, certificate or trust store is used.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import uuid


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--csharp-image',required=True)
    parser.add_argument('--postgres-image',required=True)
    parser.add_argument('--assembly',default='src/FinanceAnomalyDetector/bin/Release/net10.0/FinanceAnomalyDetector.dll')
    parser.add_argument('--inside',action='store_true')
    parser.add_argument('--database-container')
    parser.add_argument('--state-dir')
    args=parser.parse_args()
    if args.inside:
        return exercise(args)
    if os.geteuid()!=0: raise SystemExit('Run this isolated Docker/network namespace probe with sudo')
    root=Path(__file__).resolve().parents[1]
    dotnet=os.environ.get('DOTNET_BIN','/home/micu/.local/share/finance-dotnet/dotnet')
    assembly=(root/args.assembly).resolve()
    assert assembly.is_file()
    prefix='finance-integration-probe-'+uuid.uuid4().hex[:10]
    containers=[];processes=[]
    def command(arguments,**kwargs):
        return subprocess.run(arguments,check=True,capture_output=True,**kwargs)
    with tempfile.TemporaryDirectory(prefix=prefix+'-') as tmp:
        state=Path(tmp);state.chmod(0o700)
        log=(state/'probe.log').open('wb')
        try:
            pg=prefix+'-db';containers.append(pg)
            command(['docker','run','-d','--name',pg,'--network','none','--memory','256m','--pids-limit','128','--tmpfs','/var/lib/postgresql/data:rw,nosuid,noexec,size=128m','-e','POSTGRES_HOST_AUTH_METHOD=trust',args.postgres_image])
            for _ in range(100):
                if subprocess.run(['docker','exec',pg,'pg_isready','-U','postgres'],capture_output=True).returncode==0: break
                time.sleep(.1)
            else: raise RuntimeError('Private PostgreSQL did not become ready')
            api=prefix+'-api';containers.append(api)
            connection='Host=127.0.0.1;Database=postgres;Username=postgres'
            command(['docker','run','-d','--name',api,'--network','container:'+pg,'--memory','256m','--pids-limit','128',
                '-e','ConnectionStrings__DefaultConnection='+connection,'-e','Jwt__Secret=synthetic-integration-secret-not-a-production-key',
                '-e','FinanceIntegration__Enabled=true','-e','ASPNETCORE_ENVIRONMENT=Testing','-e','ASPNETCORE_URLS=http://127.0.0.1:8080',
                '-e','AllowedHosts=*','-e','Smtp__Host=',args.csharp_image])
            command(['docker','exec',api,'/app/efbundle'])
            present=command(['docker','exec',pg,'psql','-U','postgres','-d','postgres','-At','-c',"SELECT to_regclass('public.\"Users\"') IS NOT NULL"],text=True).stdout.strip()
            if present!='t': raise RuntimeError('Private migration did not create the expected schema')
            pid=command(['docker','inspect','--format','{{.State.Pid}}',pg],text=True).stdout.strip()
            namespace=['nsenter','--target',pid,'--net','--']
            # Ephemeral CA and leaf; only the private F# process trusts this CA via SSL_CERT_FILE.
            command(['openssl','req','-x509','-newkey','rsa:2048','-nodes','-days','1','-subj','/CN=Finance integration test CA','-keyout',str(state/'ca.key'),'-out',str(state/'ca.crt')])
            command(['openssl','req','-newkey','rsa:2048','-nodes','-subj','/CN=expenses.micutu.com','-keyout',str(state/'server.key'),'-out',str(state/'server.csr')])
            (state/'extensions').write_text('subjectAltName=DNS:expenses.micutu.com\nbasicConstraints=CA:FALSE\nextendedKeyUsage=serverAuth\n')
            command(['openssl','x509','-req','-days','1','-in',str(state/'server.csr'),'-CA',str(state/'ca.crt'),'-CAkey',str(state/'ca.key'),'-CAcreateserial','-extfile',str(state/'extensions'),'-out',str(state/'server.crt')])
            (state/'nginx.conf').write_text(f'''pid {state}/nginx.pid;
error_log {state}/nginx.log crit;
events {{ worker_connections 32; }}
http {{ access_log off; server {{ listen 127.0.0.1:443 ssl; server_name expenses.micutu.com;
ssl_certificate {state}/server.crt; ssl_certificate_key {state}/server.key;
location / {{ proxy_pass http://127.0.0.1:8080; proxy_set_header Host expenses.micutu.com; proxy_set_header X-Forwarded-Proto https; }} }} }}
''')
            processes.append(subprocess.Popen(namespace+['nginx','-p',str(state),'-c',str(state/'nginx.conf'),'-g','daemon off;'],stdout=log,stderr=log))
            env=dict(os.environ,DB_PATH=str(state/'finance.db'),KEYS_DIR=str(state/'keys'),PUBLIC_DIR=str(root/'public'),ADMIN_USERNAME='',ADMIN_PASSWORD='',ASPNETCORE_URLS='http://127.0.0.1:5000',ALLOWED_ORIGINS='http://127.0.0.1:5000',CSHARP_INTEGRATION_ENABLED='true',SSL_CERT_FILE=str(state/'ca.crt'),SSL_CERT_DIR=str(state/'empty-trust'))
            (state/'empty-trust').mkdir()
            processes.append(subprocess.Popen(namespace+[dotnet,str(assembly)],cwd=state,env=env,stdout=log,stderr=log))
            command(namespace+[sys.executable,str(Path(__file__).resolve()),'--inside','--csharp-image',args.csharp_image,'--postgres-image',args.postgres_image,'--database-container',pg,'--state-dir',str(state)],timeout=90)
            print('PASS: isolated C#→F# flow: real PostgreSQL/API/TLS, token creation, sync, forecasts, price alerts, revocation, tenant isolation and disconnect')
        except subprocess.CalledProcessError as error:
            # Fixtures contain only synthetic data; avoid dumping credential-bearing request bodies/logs.
            print('Isolated integration probe failed:',str(error.stderr.decode(errors='replace') if isinstance(error.stderr,bytes) else error.stderr)[:1200],file=sys.stderr)
            raise
        finally:
            for process in reversed(processes):
                process.terminate()
                try:process.wait(timeout=5)
                except subprocess.TimeoutExpired:process.kill();process.wait()
            for name in reversed(containers):subprocess.run(['docker','rm','-f',name],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            log.close()


def exercise(args):
    import datetime
    import http.cookies
    import sqlite3
    import urllib.request
    import urllib.error
    import urllib.parse
    origins={'cs':'http://127.0.0.1:8080','fs':'http://127.0.0.1:5000'}
    jars={'cs':{},'fs':{}}
    def request(app,path,method='GET',data=None,expected=200):
        h={'Origin':origins[app]}
        if jars[app]:h['Cookie']='; '.join(f'{k}={v}' for k,v in jars[app].items())
        if app=='cs' and 'csrf_token' in jars[app]:h['X-CSRF-Token']=urllib.parse.unquote(jars[app]['csrf_token'])
        if data is not None:h['Content-Type']='application/json'
        req=urllib.request.Request(origins[app]+path,data=json.dumps(data).encode() if data is not None else None,method=method,headers=h)
        try:r=urllib.request.urlopen(req,timeout=15)
        except urllib.error.HTTPError as e:r=e
        raw=r.read()
        assert r.status==expected,f'{app} {method} {path}: expected {expected}, got {r.status}'
        for item in r.headers.get_all('Set-Cookie',[]):
            c=http.cookies.SimpleCookie();c.load(item)
            for key,morsel in c.items():jars[app][key]=morsel.value
        return json.loads(raw) if raw and 'json' in r.headers.get('Content-Type','') else None
    for app in origins:
        for _ in range(100):
            try:request(app,'/health');break
            except (urllib.error.URLError,AssertionError):time.sleep(.1)
        else:raise RuntimeError('Probe app not ready: '+app)
    password='synthetic-integration-passphrase'
    request('cs','/api/auth/register','POST',{'username':'connector_probe','email':'probe@example.invalid','password':password})
    subprocess.run(['docker','exec',args.database_container,'psql','-U','postgres','-d','postgres','-c','UPDATE "Users" SET "EmailVerified"=true WHERE "Username"=\'connector_probe\''],check=True,stdout=subprocess.DEVNULL)
    request('cs','/api/auth/login','POST',{'username':'connector_probe','password':password})
    date=datetime.datetime.now(datetime.timezone.utc).date().isoformat()
    subscriptions=[]
    for name,cost,currency,period in [('Integration monthly',10,'EUR','Monthly'),('Integration yearly',120,'EUR','Yearly'),('Other currency',999,'RON','Monthly')]:
        subscriptions.append(request('cs','/api/subscriptions','POST',{'name':name,'cost':cost,'currency':currency,'billingPeriod':period,'nextBillingDate':date,'category':'Software'},expected=201))
    grant=request('cs','/api/account/finance-tokens','POST',{'currentPassword':password,'validDays':30})
    request('fs','/api/register','POST',{'username':'connector_probe','password':password})
    view=request('fs','/api/integrations/csharp/connect','POST',{'token':grant['token']})
    assert view['connection']['connected'] and len(view['subscriptions'])==3
    assert view['summary']['monthlyEquivalent']==20 and view['summary']['remainingThisMonth']==130
    assert request('fs','/api/expenses')['total']==0
    assert request('fs','/api/insights?currency=EUR')['expectedMinimumMonthTotal']==130
    def cooldown():
        with sqlite3.connect(Path(args.state_dir)/'finance.db') as db:
            db.execute('UPDATE CSharpConnections SET LastAttemptAt=?',((datetime.datetime.now(datetime.timezone.utc)-datetime.timedelta(seconds=31)).replace(tzinfo=None).isoformat(sep=' '),))
    first=subscriptions[0]
    request('cs','/api/subscriptions/'+first['id'],'PUT',dict(first,cost=15,isActive=True))
    cooldown();view=request('fs','/api/integrations/csharp/sync','POST')
    assert any(a['kind']=='price-increase' for a in view['summary']['alerts'])
    assert view['summary']['remainingThisMonth']==135
    request('fs','/api/expenses','POST',{'amount':15,'currency':'EUR','category':'Software','merchant':'Integration monthly','description':'Explicit actual payment','date':date+'T12:00:00'})
    assert request('fs','/api/integrations/csharp?currency=EUR')['summary']['remainingThisMonth']==120
    request('cs','/api/account/finance-tokens/'+grant['id'],'DELETE',expected=204)
    cooldown();request('fs','/api/integrations/csharp/sync','POST',expected=424)
    assert request('fs','/api/me')['username']=='connector_probe'
    previous=request('fs','/api/integrations/csharp')
    assert previous['connection']['state']=='token-rejected' and len(previous['subscriptions'])==3
    owner=dict(jars['fs']);jars['fs']={}
    request('fs','/api/register','POST',{'username':'another_probe','password':password})
    assert request('fs','/api/integrations/csharp')['subscriptions']==[]
    request('fs','/api/integrations/csharp/alerts/'+first['id'],'DELETE',expected=404)
    jars['fs']=owner
    request('fs','/api/integrations/csharp','DELETE')
    assert request('fs','/api/integrations/csharp')['subscriptions']==[]
    assert request('fs','/api/expenses')['total']==1


if __name__=='__main__':main()
