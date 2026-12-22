import os,re,subprocess as sp,time,tempfile,json,secrets,pathlib
with tempfile.TemporaryDirectory() as d:
 d=pathlib.Path(d)
 cfg=open('/etc/mtg.toml').read()
 orig=re.search('^secret = "(.*)"',cfg).group(1)
 keys=['ee'+secrets.token_hex(16)+orig[34:] for i in range(3)]
 (d/'users.json').write_text(json.dumps([dict(Name='u'+str(i+1),Secret=k,Until=1 if i==2 else 0) for i,k in enumerate(keys)]))
 (d/'mtg.toml').write_text(cfg.replace(':2443',':27923').replace('proxy-protocol-listener = true','proxy-protocol-listener = false'))
 p=sp.Popen(['./fp-mtg','run',str(d/'mtg.toml')],env=dict(os.environ,FP_TELEGRAM=str(d)),stdout=sp.DEVNULL,stderr=sp.DEVNULL)
 try:
  time.sleep(2)
  assert p.poll()==None
  for i,key in enumerate(keys+[orig]):
   r=sp.run(['./fp-probe','127.0.0.1:27923'],input=key+'\n',capture_output=True,text=True,timeout=14)
   print(i,r.returncode,r.stdout.strip(),flush=True)
   assert (r.returncode==0)==(i<2)
  time.sleep(1.3)
  totals=json.loads((d/'totals.json').read_text())
  print(totals)
  assert len(totals)==2 and all(r['Down']>0 and r['Up']>0 for r in totals.values())
 finally:
  p.terminate();p.wait()
