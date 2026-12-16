"""MAIN ND only. Installed as /root/fp-adaptive-1216/roll_pool.py.
Keep the original cascade-pool.py installed for rollback. Copy the new script to
/root/fp-adaptive-1216/cascade-pool.py and /usr/local/lib/frogplug/adaptive-1216.py.
Apply once, verify metrics and load tests, then stop fp-adaptive-rollback.timer
within 8 minutes to keep the change. Explicit rollback removes only our drop-in.
"""
import pathlib,subprocess,sys,time,hashlib
def run(*a):subprocess.run(a,check=True)
root=pathlib.Path('/root/fp-adaptive-1216')
old=pathlib.Path('/usr/local/lib/frogplug/cascade-pool.py')
assert hashlib.sha256(old.read_bytes()).hexdigest()=='a6cf326cb2610037adb1b172f0a4522a6ad9dabda4db45992618153ff9222471'
assert old.with_name('adaptive-1216.py').read_bytes()==(root/'cascade-pool.py').read_bytes()
mode=sys.argv[1]
assert mode in ('apply','rollback')
if mode=='apply':
 run('systemd-run','--unit=fp-adaptive-rollback','--on-active=8m','/usr/bin/python3',str(root/'roll_pool.py'),'rollback')
for n in (3,):
 unit=f'frogplug-cascade-pool-{n}.service'
 path=pathlib.Path('/etc/systemd/system')/(unit+'.d')/'adaptive-1216.conf'
 content=f"""[Service]
RestrictAddressFamilies=AF_NETLINK
ExecStart=
ExecStart=/usr/bin/python3 -u /usr/local/lib/frogplug/adaptive-1216.py --node {n} --listen 32{n}43 --base 330{n}0 --size 4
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
 for _ in range(25):
  time.sleep(1)
  ident=subprocess.check_output(['systemctl','show',unit,'-p','InvocationID','--value'],text=True).strip()
  logs=subprocess.check_output(['journalctl','_SYSTEMD_INVOCATION_ID='+ident,'-o','cat'],text=True)
  if 'POOL_READY' in logs and (mode=='rollback' or any(l.count('True')==4 for l in logs.splitlines() if 'POOL_METRICS' in l)):break
 else:raise RuntimeError('No verified listener or metrics')
 print(mode,n,logs.splitlines()[-1],flush=True)
