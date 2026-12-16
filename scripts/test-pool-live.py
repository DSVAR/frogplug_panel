"""Bounded A/B pool validation; no production configuration changes."""
import concurrent.futures,copy,json,pathlib,socket,statistics,subprocess,time,sys
cfg=json.loads(pathlib.Path('/etc/frogplug-node/xray/config.json').read_text())
cases=[];ins=[];outs=[];rules=[];pools=[];xp=None;pid=None
def available(port):
    try:
        with socket.create_connection(('127.0.0.1',port),timeout=.2):return True
    except OSError:return False
def probe(case,loaded):
    node,mode,port=case;download=None;vals=[];failed=0;during=[]
    if loaded:
        download=subprocess.Popen(['curl','-sS','--noproxy','','--socks5-hostname',f'127.0.0.1:{port}',
          '--limit-rate','1M','--max-time','20','-o','/dev/null','-w','%{http_code} %{size_download} %{speed_download}',
          'https://speed.cloudflare.com/__down?bytes=20000000'],stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True)
    for i in range(32 if loaded else 20):
        active=bool(download and download.poll() is None)
        r=subprocess.run(['curl','-sS','--noproxy','','--socks5-hostname',f'127.0.0.1:{port}','--max-time','4',
          '-o','/dev/null','-w','%{http_code} %{time_total}','http://cp.cloudflare.com/'],capture_output=True,text=True,timeout=6)
        f=r.stdout.split();ok=r.returncode==0 and f and f[0]=='204'
        if ok:vals.append(float(f[1])*1000)
        else:failed+=1
        if active:during.append(float(f[1])*1000 if ok else 4000)
        time.sleep(.5)
    def stats(v):
        return {'median':round(statistics.median(v),1),'p95':round(sorted(v)[int(.95*(len(v)-1))],1),'max':round(max(v),1)} if v else {}
    print('RESULT',json.dumps(dict(node=node,mode=mode,loaded=loaded,ok=len(vals),failed=failed,ms=stats(vals),during_load_ms_including_timeouts=stats(during))),flush=True)
    if download:
        output,_=download.communicate(timeout=25);print('DOWNLOAD',node,mode,download.returncode,output,flush=True)
try:
    for node in (() if '--existing' in sys.argv or '--candidate' in sys.argv else (3,4)):
        lp=32000+node*100+43;base=33000+node*10
        pools.append(subprocess.Popen(['python3','/root/cascade_pool.py','--node',str(node),'--listen',str(lp),'--base',str(base)]))
    deadline=time.monotonic()+25
    while not all(available(32000+n*100+43) for n in (3,4)):
        if any(p.poll() is not None for p in pools) or time.monotonic()>deadline:raise RuntimeError('Pool not ready')
        time.sleep(.2)
    for node in (3,4):
        for mode in (('current',) if '--existing' in sys.argv else ('pool_mux1',) if '--candidate' in sys.argv else ('current','pool_mux1')):
            port=28930+len(cases);tag=f'test-{node}-{mode}'
            with socket.socket() as s:s.bind(('127.0.0.1',port))
            o=copy.deepcopy(next(o for o in cfg['outbounds'] if o['tag']==f'node-{node}'));o['tag']=tag
            if mode!='current':o['settings']['vnext'][0].update(address='127.0.0.1',port=32000+node*100+43)
            if mode=='pool_mux1':o['mux'].update(concurrency=1)
            if mode=='pool_nomux':o['mux'].update(enabled=False)
            outs.append(o);ins.append(dict(tag=tag,listen='127.0.0.1',port=port,protocol='socks',settings={'auth':'noauth','udp':True}))
            rules.append(dict(type='field',inboundTag=[tag],outboundTag=tag));cases.append((node,mode,port))
    c=dict(log={'loglevel':'none'},inbounds=ins,outbounds=outs,routing={'rules':rules})
    xp=subprocess.Popen(['docker','exec','-i','docker-node-1','sh','-c','echo $$; exec timeout -k 3 240 xray run -c stdin:'],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL)
    pid=int(xp.stdout.readline().strip());xp.stdin.write(json.dumps(c).encode());xp.stdin.close();time.sleep(2)
    for loaded in (False,True):
        print('PHASE',loaded,flush=True)
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:list(pool.map(lambda c:probe(c,loaded),cases))
finally:
    if pid:
        cmd=subprocess.run(['docker','exec','docker-node-1','cat',f'/proc/{pid}/cmdline'],capture_output=True)
        if b'timeout' in cmd.stdout and b'stdin:' in cmd.stdout:subprocess.run(['docker','exec','docker-node-1','sh','-c','kill -TERM "$1"','sh',str(pid)])
    if xp:
        try:xp.wait(timeout=10)
        except subprocess.TimeoutExpired:print('XRAY_TIMEOUT_GUARD_ACTIVE',flush=True)
    for p in pools:p.terminate()
    for p in pools:p.wait(timeout=15)
    print('CLEANUP',[(p,available(p)) for p in (32343,32443,28930,28935)],flush=True)
