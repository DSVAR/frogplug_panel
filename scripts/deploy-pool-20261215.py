import copy,json,pathlib,shutil,socket,sqlite3,subprocess,sys,time
ROOT=pathlib.Path('/root/frogplug-pool-20261215')
CONFIG=pathlib.Path('/etc/frogplug-node/xray/config.json')
KEYS=['CascadeEndpoint:1:3','CascadeEndpoint:1:4','CascadeMuxConcurrency:1:3','CascadeMuxConcurrency:1:4']
def run(*a,**kw):return subprocess.run(a,check=True,**kw)
def dbpath():
    mounts=json.loads(subprocess.check_output(['docker','inspect','docker-panel-1','--format','{{json .Mounts}}'],text=True))
    return pathlib.Path(next(m['Source'] for m in mounts if m['Destination']=='/data'))/'frogplug.db'
def save(name,value):
    p=ROOT/name
    with p.open('x') as f:json.dump(value,f,indent=2)
    p.chmod(0o600)
def read(name):return json.loads((ROOT/name).read_text())
def ready(port):
    try:
        with socket.create_connection(('127.0.0.1',port),timeout=.5):return True
    except OSError:return False
def sync():
    env=json.loads(subprocess.check_output(['docker','inspect','docker-panel-1','--format','{{json .Config.Env}}'],text=True))
    prefix=next(x.split('=',1)[1] for x in env if x.startswith('PanelPath='))
    p=subprocess.run(['docker','exec','docker-panel-1','curl','-fsS','--max-time','60','-X','POST',
        'http://127.0.0.1:5280'+prefix.rstrip('/')+'/internal/sync-node/1'],capture_output=True,text=True,timeout=65)
    assert p.returncode==0,'MAIN sync failed'
    assert json.loads(p.stdout).get('applied') is True
def rollback():
    with sqlite3.connect(dbpath()) as db:
        for key in KEYS:db.execute('DELETE FROM Settings WHERE Key=?',(key,))
        for key,value in read('settings-before.json'):db.execute('INSERT INTO Settings (Key,Value) VALUES (?,?)',(key,value))
    sync()
    assert json.loads(CONFIG.read_text())==read('config-before.json'),'Rollback config mismatch'
    print('ROLLBACK_OK',flush=True)
mode=sys.argv[1]
if mode=='prepare':
    assert not ROOT.exists(),'Already prepared'
    ROOT.mkdir(mode=0o700)
    current=json.loads(CONFIG.read_text());save('config-before.json',current)
    with sqlite3.connect(dbpath()) as db:
        save('settings-before.json',db.execute('SELECT Key,Value FROM Settings WHERE Key IN (?,?,?,?)',KEYS).fetchall())
    candidate=copy.deepcopy(current)
    for node in (3,4):
        out=next(o for o in candidate['outbounds'] if o['tag']==f'node-{node}')
        assert out['settings']['vnext'][0]['address']=='127.0.0.1'
        assert out['settings']['vnext'][0]['port']==31000+node*100+43
        out['settings']['vnext'][0]['port']=32000+node*100+43;out['mux']['concurrency']=1
    save('candidate.json',candidate)
    p=subprocess.run(['docker','exec','-i','-e','XRAY_LOCATION_ASSET=/etc/xray','docker-node-1','xray','run','-test','-c','stdin:'],input=json.dumps(candidate),capture_output=True,text=True,timeout=30)
    assert p.returncode==0,'Invalid Xray candidate'
    folder=pathlib.Path('/usr/local/lib/frogplug');folder.mkdir(exist_ok=True)
    dest=folder/'cascade-pool.py';assert not dest.exists();shutil.copy2('/root/cascade_pool.py',dest);dest.chmod(0o644)
    for node in (3,4):
        unit=pathlib.Path(f'/etc/systemd/system/frogplug-cascade-pool-{node}.service');assert not unit.exists()
        unit.write_text(f'''[Unit]
Description=FrogPlug four independent SSH carriers to node {node}
After=network-online.target
Wants=network-online.target
StartLimitIntervalSec=0
[Service]
User=frogplug-cascade
ExecStart=/usr/bin/python3 -u /usr/local/lib/frogplug/cascade-pool.py --node {node} --listen {32000+node*100+43} --base {33000+node*10} --size 4
Restart=always
RestartSec=3
TimeoutStopSec=15
KillMode=control-group
LimitNOFILE=8192
TasksMax=128
MemoryMax=256M
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX
[Install]
WantedBy=multi-user.target
''')
    run('systemctl','daemon-reload')
    run('systemctl','start','frogplug-cascade-pool-3','frogplug-cascade-pool-4')
    for _ in range(40):
        if ready(32343) and ready(32443):break
        time.sleep(.5)
    assert ready(32343) and ready(32443),'Pool startup failed; production unchanged'
    print('POOLS_READY_PRODUCTION_UNCHANGED',flush=True)
elif mode=='apply':
    assert json.loads(CONFIG.read_text())==read('config-before.json'),'Config changed since prepare'
    assert ready(32343) and ready(32443)
    run('systemd-run','--unit=frogplug-pool-rollback','--on-active=8m','/usr/bin/python3','/root/deploy_pool_dec15.py','rollback')
    try:
        with sqlite3.connect(dbpath()) as db:
            for key,value in zip(KEYS,['127.0.0.1:32343','127.0.0.1:32443','1','1']):
                db.execute('INSERT INTO Settings (Key,Value) VALUES (?,?) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value',(key,value))
        sync();assert json.loads(CONFIG.read_text())==read('candidate.json'),'Unexpected config diff'
        print('APPLIED_ONLY_POOL_PORTS_AND_MUX',flush=True)
    except Exception:
        rollback();run('systemctl','stop','frogplug-pool-rollback.timer');raise
elif mode=='commit':
    assert json.loads(CONFIG.read_text())==read('candidate.json')
    assert ready(32343) and ready(32443)
    run('systemctl','enable','frogplug-cascade-pool-3','frogplug-cascade-pool-4')
    run('systemctl','stop','frogplug-pool-rollback.timer')
    print('COMMITTED_ROLLBACK_TIMER_CANCELLED',flush=True)
elif mode=='rollback':rollback()
else:raise ValueError(mode)
