"""Bounded local A/B test. The live configuration is read only in memory."""
import concurrent.futures, copy, json, math, pathlib, socket, subprocess as sp, time
cfg=json.loads(pathlib.Path('/etc/frogplug-node/xray/config.json').read_text())
cases=[]
config=dict(log=dict(loglevel='none'),inbounds=[],outbounds=[],routing=dict(rules=[]))
for node in (3,4):
    for mode in ('py','cs'):
        port=26710+len(cases)
        with socket.socket() as sock: sock.bind(('127.0.0.1',port))
        tag=f'lab-{node}-{mode}'
        out=copy.deepcopy(next(o for o in cfg['outbounds'] if o['tag']==f'node-{node}'))
        target=out['settings']['vnext'][0]
        assert target['address']=='127.0.0.1' and target['port']==32043+100*node
        if mode=='cs': target['port']+=200
        out['tag']=tag
        config['outbounds'].append(out)
        config['inbounds'].append(dict(tag=tag,listen='127.0.0.1',port=port,protocol='socks',settings={'auth':'noauth'}))
        config['routing']['rules'].append(dict(type='field',inboundTag=[tag],outboundTag=tag))
        cases.append((node,mode,port))
def query(case,bulk=False):
    url='https://speed.cloudflare.com/__down?bytes=25000000' if bulk else 'http://cp.cloudflare.com/'
    p=sp.run(['curl','-s','--noproxy','','--socks5-hostname',f'127.0.0.1:{case[2]}','--max-time','25' if bulk else '4','-o','/dev/null','-w','%{http_code} %{time_total} %{size_download} %{speed_download}',url],capture_output=True,text=True,timeout=30)
    code,secs,size,speed=p.stdout.split()
    if bulk:
        print('download',case[:2],code,int(size),round(float(speed)*8/1e6,2),'Mbps',flush=True)
    return float(secs)*1000 if not p.returncode and code=='204' else None
def sample(case):
    values=[]
    for i in range(80):
        values.append(query(case))
        if i>=4 and not any(values[-5:]):break
        time.sleep(.65)
    v=sorted(n for n in values if n is not None)
    print('latency',case[:2],len(v),'ok',len(values)-len(v),'errors','p50/95/99', [round(v[math.ceil(q*len(v))-1]) for q in (.50,.95,.99)] if v else [],flush=True)
p=sp.Popen(['docker','exec','-i','docker-node-1','sh','-c','echo $$; exec timeout -k 3 420 xray run -c stdin:'],stdin=sp.PIPE,stdout=sp.PIPE,stderr=sp.DEVNULL)
pid=int(p.stdout.readline())
try:
    p.stdin.write(json.dumps(config).encode());p.stdin.close();time.sleep(2)
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        futures=[pool.submit(sample,c) for c in cases]
        time.sleep(6)
        for i in (0,1,3,2):
            query(cases[i],True);time.sleep(2)
        for f in futures:f.result()
finally:
    cmd=sp.run(['docker','exec','docker-node-1','cat',f'/proc/{pid}/cmdline'],capture_output=True)
    if b'timeout' in cmd.stdout and b'stdin:' in cmd.stdout:
        sp.run(['docker','exec','docker-node-1','sh','-c','kill -TERM "$1"','sh',str(pid)])
    p.wait(timeout=12)
    print('test finished',flush=True)
