"""MAIN: run apply, verify, then stop fp-ha16-rollback.timer. rollback restores previous units."""
import pathlib,subprocess,sys,time,ssl,socket
root=pathlib.Path('/root/fp-ha16')
def run(*a):subprocess.run(a,check=True)
def get(*a):return subprocess.check_output(a,text=True).strip()
def tls(port):
 with socket.create_connection(('127.0.0.1',port),3) as sock:
  with ssl.create_default_context().wrap_socket(sock,server_hostname='dl.google.com') as conn:
   assert conn.version()
mode=sys.argv[1]
assert mode in ('apply','rollback')
if mode=='apply':
 assert pathlib.Path('/usr/local/lib/frogplug/ha16.py').read_bytes()==(root/'cascade-pool.py').read_bytes()
 for port in (31343,31443,32343,32443):tls(port)
 run('systemd-run','--unit=fp-ha16-rollback','--on-active=8m','/usr/bin/python3',str(root/'deploy_ha16.py'),'rollback')
for n,size in [(3,8),(4,4)]:
 unit=f'frogplug-cascade-pool-{n}.service'
 path=pathlib.Path('/etc/systemd/system')/(unit+'.d')/'zzz-ha16.conf'
 content=f"""[Unit]
Wants=frogplug-cascade-{n}.service
After=frogplug-cascade-{n}.service
[Service]
RestrictAddressFamilies=AF_NETLINK
WatchdogSec=30s
WatchdogSignal=SIGKILL
ExecStart=
ExecStart=/usr/bin/python3 -u /usr/local/lib/frogplug/ha16.py --node {n} --listen 32{n}43 --base 274{n}0 --size {size} --reserve 31{n}43 --probe-sni dl.google.com
"""
 if mode=='apply':
  path.parent.mkdir(exist_ok=True)
  with path.open('x') as out:out.write(content)
 else:
  if not path.exists():continue
  assert path.read_text()==content
  path.unlink()
 run('systemctl','daemon-reload')
 run('systemctl','restart',unit)
 for _ in range(35):
  time.sleep(1)
  ident=get('systemctl','show',unit,'-p','InvocationID','--value')
  if not ident:continue
  logs=get('journalctl','_SYSTEMD_INVOCATION_ID='+ident,'-o','cat')
  if 'POOL_READY' in logs and (mode=='rollback' or (any(l.count('True')==size for l in logs.splitlines() if 'POOL_METRICS' in l) and get('systemctl','show',unit,'-p','WatchdogTimestamp','--value'))):
   try:tls(32043+n*100)
   except OSError:continue
   break
 else:raise RuntimeError('No verified listener or metrics')
 print(mode,n,'TLS_OK',flush=True)
