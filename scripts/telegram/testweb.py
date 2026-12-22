import base64,http.client as http,hmac,hashlib,time,json,secrets,os,re,socket,tempfile,threading,subprocess as sp
from pathlib import Path
os.umask(0o077)
def bridge(host,key,port,valid=True,run=False):
 def request(method,url,token=None,body=None,headers=None):
  hdr={'Host':host,'Origin':'https://'+host}
  if token:hdr['Authorization']='Bearer '+token
  if body:hdr['Content-Type']='application/octet-stream'
  if headers:hdr.update(headers)
  c=http.HTTPConnection('127.0.0.1',port,timeout=5)
  c.request(method,url,body=body,headers=hdr); r=c.getresponse();data=r.read();c.close()
  return r,data
 cap=base64.urlsafe_b64encode(hmac.digest(bytes.fromhex(key),('tdesktop-web-proxy-bridge-v1\n'+host).encode(),'sha256')).decode().rstrip('=')
 r,b=request('GET','/?bridge='+cap)
 m=re.search(rb'bootstrap="([A-Za-z0-9_-]{43})"',b)
 assert bool(m)==valid,(r.status,bool(m),valid)
 if not valid or not run:return
 def fr(t,i,data=b''):return bytes([t])+i.to_bytes(3,'big')+len(data).to_bytes(4,'big')+data
 r,b=request('POST','/api/v1/session',m[1].decode(),fr(16,0,b'\x01'))
 token=r.getheader('X-Session-Token');assert token,r.status
 try:
  r,b=request('POST','/api/v1/up',token,fr(1,17)+fr(2,17,b'traffic'),{'X-Up-Seq':'1'})
  assert r.status==204,r.status
  cursor='0'
  for _ in range(4):
   r,b=request('POST','/api/v1/down',token,headers={'X-Down-Cursor':cursor})
   if b'traffic' in b:return
   cursor=r.getheader('X-Down-Cursor',cursor)
  raise RuntimeError('no echo')
 finally:request('DELETE','/api/v1/session',token)
def test():
 srv=socket.socket();srv.bind(('127.0.0.1',0));srv.listen()
 def echo():
  while True:
   c,_=srv.accept()
   with c:
    data=c.recv(200)
    if data:c.sendall(data)
 threading.Thread(target=echo,daemon=True).start()
 with tempfile.TemporaryDirectory() as d:
  d=Path(d)
  cfg=json.load(open('/etc/tproxy-server/config.json'))
  keys=[secrets.token_hex(16) for i in range(2)]
  (d/'users.json').write_text(json.dumps([dict(Name='u'+str(i+1),Secret=k,Until=0) for i,k in enumerate(keys)]))
  (d/'profiles.json').write_text(json.dumps(dict(profiles=[dict(name='u'+str(i+1),secret=k,backend='127.0.0.1:'+str(srv.getsockname()[1]),carrier_mode='https') for i,k in enumerate(keys)])))
  cfg.update(listen='127.0.0.1:27951',admin_listen='127.0.0.1:27952',profiles_file=str(d/'profiles.json'),limits=dict(max_profiles=128))
  (d/'config.json').write_text(json.dumps(cfg))
  p=sp.Popen(['/usr/local/bin/fp-tgweb','-config',str(d/'config.json'),'-profiles-file',str(d/'profiles.json')],env=dict(os.environ,FP_TELEGRAM=str(d)),stdout=sp.DEVNULL,stderr=sp.PIPE)
  try:
   time.sleep(.8)
   assert p.poll()==None,p.stderr.read()[:170]
   for k in keys:bridge(cfg['public_hostname'],k,27951,run=True)
   bridge(cfg['public_hostname'],secrets.token_hex(16),27951,False)
   time.sleep(1.3)
   data=json.loads((d/'totals.json').read_text())
   print(data)
   assert len(data)==2 and all(r['Up']==r['Down']==7 for r in data.values())
  finally:p.terminate();p.wait()
if __name__=='__main__':test()
