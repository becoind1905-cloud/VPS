"""Integration checks on a new loopback-only Postgres cluster. Never reads production secrets."""
from pathlib import Path
import concurrent.futures
import hashlib
import json
import os
import secrets
import socket
import subprocess
import time
import urllib.error
import urllib.request
from datetime import datetime

ROOT = Path(__file__).resolve().parents[1]
DATA = ROOT / 'artifacts' / 'stability114' / ('postgres-' + secrets.token_hex(4))
DATA.mkdir(parents=True)
BIN = Path(r'C:\Program Files\PostgreSQL\16\bin')

def port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]

PGPORT, HTTPPORT = port(), port()
BASE = f'http://127.0.0.1:{HTTPPORT}'
KEY = secrets.token_hex(24)
env = dict(os.environ, EKKO_ADMIN_KEY=KEY, EKKO_DATA_DIR=str(DATA/'server-data'),
           EKKO_DB_PROBE_SECONDS='1',
           DATABASE_URL=f'Host=127.0.0.1;Port={PGPORT};Database=postgres;Username=ekkotest;SSL Mode=Disable;Timeout=2;Command Timeout=3')

def pg(*args):
    # pg_ctl starts a long-lived child on Windows: inherited pipe handles would
    # keep capture_output waiting after pg_ctl itself has already exited.
    if args[0]=='pg_ctl.exe':
        with (DATA/'pg-control.log').open('ab') as log:
            p=subprocess.run([str(BIN/args[0]),*map(str,args[1:])],stdout=log,stderr=log,
                             timeout=30,creationflags=subprocess.CREATE_NO_WINDOW)
        if p.returncode: raise RuntimeError('pg_ctl failed; inspect '+str(DATA/'pg-control.log'))
        return ''
    p = subprocess.run([str(BIN/args[0]), *map(str, args[1:])], capture_output=True,
                       timeout=30,creationflags=subprocess.CREATE_NO_WINDOW)
    if p.returncode:
        raise RuntimeError(p.stderr.decode('utf-8', 'replace') + p.stdout.decode('utf-8', 'replace'))
    return p.stdout.decode('utf-8', 'replace')

def pgstart():
    pg('pg_ctl.exe', '-D', DATA/'cluster', '-l', DATA/'postgres.log', '-o', f'-h 127.0.0.1 -p {PGPORT}', '-w', 'start')

def pgstop():
    pg('pg_ctl.exe', '-D', DATA/'cluster', '-w', '-m', 'fast', 'stop')

def sql(text):
    return pg('psql.exe', '-h', '127.0.0.1', '-p', PGPORT, '-U', 'ekkotest', '-d', 'postgres', '-At', '-v', 'ON_ERROR_STOP=1', '-c', text).strip()

def api(path, body=None, method=None, admin=False):
    headers = {'Content-Type': 'application/json'}
    if admin: headers['X-Admin-Key'] = KEY
    req = urllib.request.Request(BASE+path, None if body is None else json.dumps(body).encode(), headers,
                                 method=method or ('POST' if body is not None else 'GET'))
    try:
        with urllib.request.urlopen(req, timeout=20) as r:
            raw=r.read(); return r.status, json.loads(raw) if raw.startswith((b'{', b'[')) else raw.decode(), dict(r.headers)
    except urllib.error.HTTPError as r:
        raw=r.read(); return r.code, json.loads(raw) if raw else None, dict(r.headers)

def wait(check, description, seconds=65):
    until=time.monotonic()+seconds
    while time.monotonic()<until:
        try:
            if check(): return
        except (OSError, urllib.error.URLError): pass
        time.sleep(.15)
    raise AssertionError(description)

server=None
pg_running=False
results=[]
def passed(text):
    results.append(text); print('PASS '+text, flush=True)

def start_server():
    log=open(DATA/'server.log','ab')
    process=subprocess.Popen(['dotnet',str(ROOT/'src/EkkoBatchVideo.AuthServer/bin/Release/net8.0/EkkoBatchVideo.AuthServer.dll'),'--urls',BASE],
                             cwd=ROOT/'src/EkkoBatchVideo.AuthServer',env=env,stdout=log,stderr=log,creationflags=subprocess.CREATE_NO_WINDOW)
    log.close()
    wait(lambda: api('/api/live')[0]==200, 'HTTP did not bind')
    return process

def create(name):
    result=api('/api/admin/users',{'email':name,'password':'test-pass','days':2},admin=True)
    assert result[0]==200,result
    return result[1]

try:
    pg('initdb.exe','-D',DATA/'cluster','-U','ekkotest','--auth=trust','--encoding=UTF8','--no-locale')
    server=start_server()
    assert api('/')[0]==200
    assert api('/api/health')[0]==503
    denied=api('/api/auth/login',{'email':'existing','password':'test-pass','deviceId':'machine-a'})
    assert denied[0]==503 and denied[1]['code']=='database_unavailable'
    assert denied[2].get('Retry-After')=='5'
    assert api('/api/admin/users',admin=True)[0]==503
    assert server.poll() is None
    passed('database offline at startup: web/liveness stay up, API returns 503 instead of wrong credentials/empty accounts')

    pgstart();pg_running=True
    wait(lambda: api('/api/health')[0]==200,'Startup recovery failed')
    account=create('recovery-user')
    login=api('/api/auth/login',{'email':'recovery-user','password':'test-pass','deviceId':'machine-a'})
    token=login[1]['token'];assert login[0]==200 and login[1]['valid']
    check={'token':token,'deviceId':'machine-a'}
    assert api('/api/auth/check',check)[1]['valid']
    assert api('/api/auth/login',{'email':'recovery-user','password':'test-pass','deviceId':'machine-b'})[0]==403
    passed('database recovery without restarting server; saved accounts and single-machine enforcement work')

    machine=hashlib.sha256(b'isolated-machine').hexdigest().upper()
    trial={'email':'trial-user','password':'test-pass','deviceId':'trial-device','trialDeviceId':machine}
    assert api('/api/auth/register',trial)[0]==200
    before=sql("SELECT expires_at::text FROM accounts WHERE email='recovery-user'")
    # Force a real database error inside an account write transaction.
    sql("CREATE FUNCTION deny_test_write() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'isolated test write failure'; END; $$; CREATE TRIGGER deny_test_write BEFORE INSERT OR UPDATE ON accounts FOR EACH ROW EXECUTE FUNCTION deny_test_write()")
    assert api('/api/admin/users/recovery-user/expiry',{'hours':20},admin=True)[0]==503
    assert sql("SELECT expires_at::text FROM accounts WHERE email='recovery-user'")==before
    sql('DROP TRIGGER deny_test_write ON accounts; DROP FUNCTION deny_test_write()')
    wait(lambda: api('/api/health')[0]==200,'Write failure did not recover')
    users=api('/api/admin/users',admin=True)[1]
    # Postgres stores microseconds; DateTimeOffset before persistence can contain 100ns ticks.
    restored=next(x['expiresAt'] for x in users if x['email']=='recovery-user')
    timestamp=lambda x:datetime.fromisoformat(x.replace('Z','+00:00')).timestamp()
    assert abs(timestamp(restored)-timestamp(login[1]['expiresAt']))<.001
    passed('failed activation write: transaction rolls back; cache reload retains original expiry, no false success')

    pgstop();pg_running=False
    wait(lambda: api('/api/health')[0]==503,'Runtime disconnect not detected')
    assert api('/')[0]==200 and api('/api/live')[0]==200
    assert api('/api/auth/check',check)[0]==503
    assert api('/api/admin/users',admin=True)[0]==503
    assert not (DATA/'server-data/accounts.json').exists()
    pgstart();pg_running=True
    wait(lambda: api('/api/health')[0]==200,'Runtime reconnection failed')
    assert api('/api/auth/check',check)[1]['valid']
    passed('runtime disconnect/reconnect: no empty JSON fallback, signed session and account data retained')

    assert api('/api/admin/users/recovery-user/password',{'password':'new-pass'},admin=True)[0]==200
    assert api('/api/auth/check',check)[0]==401
    login=api('/api/auth/login',{'email':'recovery-user','password':'new-pass','deviceId':'machine-a'})
    check['token']=login[1]['token']
    assert api('/api/auth/check',check)[1]['valid']
    assert api('/api/admin/users/recovery-user/revoke',method='POST',admin=True)[0]==200
    assert api('/api/auth/check',check)[1]['valid'] is False
    passed('password change invalidates old signed session immediately; administrator revoke still blocks access')

    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(create,['parallel-a','parallel-b','parallel-c','parallel-d']))
    server.terminate();server.wait(timeout=10);server=start_server()
    wait(lambda: api('/api/health')[0]==200,'Restart recovery failed')
    names={x['email'] for x in api('/api/admin/users',admin=True)[1]}
    assert {'parallel-a','parallel-b','parallel-c','parallel-d','recovery-user','trial-user'}<=names
    assert api('/api/admin/users/trial-user',method='DELETE',admin=True)[0]==200
    trial['email']='second-trial'
    assert api('/api/auth/register',trial)[0]==403
    passed('parallel admin writes, server restart, account persistence and trial ledger survive recovery')
    server.terminate();server.wait(timeout=10)
    env.pop('DATABASE_URL');env['EKKO_REQUIRE_DATABASE']='true'
    server=start_server()
    assert api('/api/health')[0]==503 and api('/api/admin/users',admin=True)[0]==503
    assert not (DATA/'server-data/accounts.json').exists()
    passed('required database missing: stays unavailable instead of starting an empty local account store')
    (DATA/'result.json').write_text(json.dumps({'passed':results,'status':'ok'},indent=2))
    print('All PostgreSQL recovery checks passed; isolated data: '+str(DATA),flush=True)
finally:
    if server is not None and server.poll() is None: server.terminate();server.wait(timeout=10)
    if pg_running: pgstop()
