import subprocess as sp,json,time,copy,concurrent.futures as cf,socket,struct,sys
cfg=json.load(open('/etc/frogplug-node/xray/config.json'))
ins=[];outs=[];rules=[];tests=[]
for n in [3,4]:
 for i,target in enumerate([32443+n*100,28501+n*10,28502+n*10,32243+n*100][:1 if len(sys.argv)>1 else 4]):
  tag=str(target)
  out=copy.deepcopy(next(o for o in cfg['outbounds'] if o['tag']=='node-'+str(n)))
  out['settings']['vnext'][0]['port']=target
  out['tag']=tag
  outs.append(out)
  port=27600+n*10+i
  for proto,addr,dst in [('tcp','www.gstatic.com',443),('udp','1.1.1.1',53)]:
   ins.append(dict(tag=tag+proto,protocol='dokodemo-door',listen='127.0.0.1',port=port,settings=dict(address=addr,port=dst,network=proto)))
   rules.append(dict(type='field',inboundTag=[tag+proto],outboundTag=tag))
  tests.append((port,target))
def check(pair):
 port,target=pair
 r=sp.run(['curl','--noproxy','*','--connect-to',f'www.gstatic.com:443:127.0.0.1:{port}','-s','-o','/dev/null','-w','%{http_code} %{time_total}','-m','6','https://www.gstatic.com/generate_204'],capture_output=True,text=True)
 try:
  with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as s:
   s.settimeout(4)
   s.sendto(bytes.fromhex('ab1201000001000000000000076578616d706c6503636f6d0000010001'),('127.0.0.1',port))
   d=s.recv(2048)
   ok=d[:2]==bytes.fromhex('ab12') and d[3]&15==0 and int.from_bytes(d[6:8],'big')>0
 except OSError:ok=False
 print(target,r.stdout,'DNS',ok,flush=True)
 return r.stdout.startswith('204') and ok
p=sp.Popen(['setpriv','--reuid=nobody','--regid=nogroup','--clear-groups','--no-new-privs','timeout','45','/opt/fp-transports/xray','run','-c','stdin:'],stdin=sp.PIPE,stdout=sp.DEVNULL,stderr=sp.DEVNULL)
try:
 p.stdin.write(json.dumps(dict(log=dict(loglevel='none'),inbounds=ins,outbounds=outs,routing=dict(rules=rules))).encode());p.stdin.close()
 time.sleep(1)
 assert p.poll()==None
 with cf.ThreadPoolExecutor(8) as pool: assert all(list(pool.map(check,tests)))
finally:
 p.terminate();p.wait()
