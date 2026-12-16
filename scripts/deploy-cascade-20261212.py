"""Deploy validated panel artifact; preserve DB/config and provide scoped rollback.
Run on MAIN: python3 script.py deploy|rollback [r1|r2] (default r2).
Use rollback r1 for the original public cascade; rollback r2 restores r1.
"""
import hashlib, json, os, pathlib, re, shutil, subprocess, sys, time
REVISION=sys.argv[2] if len(sys.argv)>2 else 'r2'
assert REVISION in ('r1','r2')
SUFFIX='20261212'+('-r2' if REVISION=='r2' else '')
ROOT=pathlib.Path('/root/frogplug-cascade-'+SUFFIX)
ENV=pathlib.Path('/opt/frogplug-docker/.env')
CONFIG=pathlib.Path('/etc/frogplug-node/xray/config.json')
IMAGE='frogplug/panel:cascade-stability-'+SUFFIX
KEYS=['ExitBalanceStrategy','CascadeEndpoint:1:3','CascadeEndpoint:1:4']

def run(*args, **kwargs):
    return subprocess.run(args,check=True,**kwargs)
def sql(query,output=False):
    cmd=['docker','exec','docker-panel-1','sqlite3','/data/frogplug.db',query]
    if output:return subprocess.check_output(cmd,text=True)
    run(*cmd)
def compose():
    run('docker','compose','--env-file','../../.env','-f','compose.panel.yml','-f','compose.node.yml','up','-d','--no-deps','panel',cwd='/opt/frogplug-docker/deploy/docker')
def quote(s):return "'"+s.replace("'","''")+"'"
def set_image(image):
    content=ENV.read_text()
    assert re.search(r'^PANEL_IMAGE=.*$',content,re.M)
    ENV.write_text(re.sub(r'^PANEL_IMAGE=.*$',f'PANEL_IMAGE={image}',content,flags=re.M))
def healthy():
    for _ in range(45):
        value=subprocess.check_output(['docker','inspect','docker-panel-1','--format','{{.State.Health.Status}}'],text=True).strip()
        if value=='healthy':return
        if value=='unhealthy':break
        time.sleep(2)
    raise RuntimeError('Panel health check failed')
def rollback():
    original=json.loads((ROOT/'settings-before.json').read_text())
    statements=['BEGIN;','DELETE FROM Settings WHERE Key IN ('+','.join(map(quote,KEYS))+');']
    statements += ['INSERT INTO Settings(Key,Value) VALUES('+quote(r['Key'])+','+('NULL' if r['Value'] is None else quote(r['Value']))+');' for r in original]
    sql(''.join(statements)+'COMMIT;')
    old=re.search(r'^PANEL_IMAGE=(.*)$',(ROOT/'env-before').read_text(),re.M)[1]
    set_image(old);compose();healthy()
    if CONFIG.read_bytes()!=(ROOT/'xray-before.json').read_bytes():
        shutil.copy2(ROOT/'xray-before.json',CONFIG)
        run('docker','exec','docker-node-1','supervisorctl','restart','xray')
    print('ROLLED BACK panel, changed settings and MAIN Xray config',flush=True)

if sys.argv[1]=='rollback':
    rollback();sys.exit(0)
assert sys.argv[1] in ('build','deploy')
archive=pathlib.Path('/root/publish-cascade-'+SUFFIX+'.tar.gz')
expected={'r1':'683cb6c6f4fe1988a481ef83cc46294f93eb209c1b10c8cfd8ad3a5165b9a8ff',
          'r2':'617aae77bc96a221a0734df37c565a32a9447482722adc6601a3c136e7540c4d'}
assert hashlib.sha256(archive.read_bytes()).hexdigest()==expected[REVISION]
ROOT.mkdir(mode=0o700,exist_ok=True)
assert not (ROOT/'settings-before.json').exists(), 'Deployment already attempted; inspect or rollback first'
(ROOT/'publish').mkdir(exist_ok=True)
run('tar','-xzf',str(archive),'-C',str(ROOT/'publish'))
(ROOT/'Dockerfile').write_text('FROM frogplug/panel:v1.1.0\nUSER root\nCOPY publish/ /opt/panel/\nRUN chmod 0755 /opt/panel/FrogPlug.Server\nUSER frogplug\n')
run('docker','build','-t',IMAGE,str(ROOT))
if sys.argv[1]=='build':
    print('IMAGE READY; production unchanged',flush=True)
    sys.exit(0)
run('systemctl','is-active','--quiet','frogplug-cascade-3','frogplug-cascade-4')
shutil.copy2(ENV,ROOT/'env-before')
shutil.copy2(CONFIG,ROOT/'xray-before.json')
(ROOT/'settings-before.json').write_text(sql('SELECT json_group_array(json_object(\'Key\',Key,\'Value\',Value)) FROM Settings WHERE Key IN ('+','.join(map(quote,KEYS))+');',True))
sql(".backup '/data/frogplug-before-cascade-"+SUFFIX+".db'")
print('BACKUPS READY',flush=True)
try:
    sql("BEGIN; INSERT INTO Settings(Key,Value) VALUES ('ExitBalanceStrategy','leastLoad'),('CascadeEndpoint:1:3','127.0.0.1:31343'),('CascadeEndpoint:1:4','127.0.0.1:31443') ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value; COMMIT;")
    run('systemctl','enable','frogplug-cascade-3','frogplug-cascade-4')
    set_image(IMAGE);compose();healthy()
    print('PANEL HEALTHY; waiting for configuration synchronization',flush=True)
    for _ in range(75):
        current=json.loads(CONFIG.read_text())
        exits=[o for o in current['outbounds'] if o['tag'] in ('node-3','node-4')]
        if len(exits)==2 and all(o['settings']['vnext'][0]['address']=='127.0.0.1' for o in exits) and current['routing']['balancers'][0]['strategy']['type']=='leastLoad':
            print('DEPLOYED: both carriers and leastLoad present in live config',flush=True)
            break
        time.sleep(2)
    else:raise RuntimeError('Live configuration did not synchronize')
except Exception:
    rollback()
    raise
