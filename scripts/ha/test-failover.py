import json,threading,subprocess,time,http.server,urllib.request
state=[True]
hits=[]
class Handler(http.server.BaseHTTPRequestHandler):
 def do_HEAD(self):
  hits.append(state[0])
  if not state[0]:return
  self.send_response(204);self.end_headers()
 def do_GET(self):
  self.send_response(200);self.end_headers();self.wfile.write(str(self.server.server_port).encode())
 def log_message(self,*a):pass
for port in [27891,27892]:
 s=http.server.ThreadingHTTPServer(('127.0.0.1',port),Handler)
 threading.Thread(target=s.serve_forever,daemon=True).start()
a=json.load(open('candidate.json'))
b=a['routing']['balancers'][0]
o=a['burstObservatory']
o['subjectSelector']=b['selector']
o['pingConfig'].update(destination='http://127.0.0.1:27891/health',interval='10s',timeout='1s')
cfg=dict(log={'loglevel':'warning'},burstObservatory=o,inbounds=[dict(listen='127.0.0.1',port=27890,tag='t',protocol='dokodemo-door',settings=dict(address='127.0.0.1',port=27891,network='tcp'))],outbounds=[dict(tag=t,protocol='freedom',settings=dict(redirect='127.0.0.1:'+str(p))) for t,p in [(b['selector'][0],27891),(b['fallbackTag'],27892)]],routing=dict(balancers=[b],rules=[dict(type='field',inboundTag=['t'],balancerTag=b['tag'])]))
p=subprocess.Popen(['docker','exec','-i','docker-node-1','timeout','175','xray','run','-c','stdin:'],stdin=subprocess.PIPE,stdout=subprocess.DEVNULL)
p.stdin.write(json.dumps(cfg).encode());p.stdin.close()
for h in [True,False,True]:
 state[0]=h
 for i in range(70):
  time.sleep(1)
  try:
   value=urllib.request.urlopen('http://127.0.0.1:27890/',timeout=2).read()
   print(h,i,len(hits),value,flush=True)
   if i>=4 and value==(b'27891' if h else b'27892'):break
  except OSError:pass
 else:raise SystemExit('fail')
print('OK')
