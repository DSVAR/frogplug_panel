"""Loopback-only TCP pool over independent restricted SSH carriers."""
import argparse, asyncio, contextlib, os, signal, socket, time, re, ssl

ADDRESSES = {3: '45.147.227.177', 4: '152.234.194.239'}
ROOT = '/var/lib/frogplug-cascade'

def sample(ch, line, now):
    fields = {k:float(v) for k,v in re.findall(
        r'\b(rtt|bytes_sent|bytes_received|bytes_retrans|backoff):([\d.]+)',line)}
    if not fields.get('rtt'):return
    sent,received,retr = (fields.get(k,0) for k in ('bytes_sent','bytes_received','bytes_retrans'))
    previous=ch.get('previous')
    ch['previous']=(now,sent,received,retr)
    if not previous or not 0 < now-previous[0] < 8:return
    dt=now-previous[0]
    outgoing=max(0,sent-previous[1])
    rate=max(0,outgoing+received-previous[2])/dt
    # Retransmitted bytes on MAIN measure only the outbound direction.
    retry=max(0,retr-previous[3])/max(65536,outgoing)
    rtt=fields['rtt']
    bad=rtt>180 or fields.get('backoff',0)>=2 or retry>.10
    ch['bad']=ch.get('bad',0)+1 if bad else 0
    ch['good']=ch.get('good',0)+1 if not bad and rtt<125 and retry<.04 else 0
    blocked=ch.get('blocked',False)
    if ch['bad']>=3:blocked=True
    if ch['good']>=3:blocked=False
    if blocked!=ch.get('blocked',False):print('CHANNEL_STATE',ch['port'],blocked,flush=True)
    # One busy download weighs up to six additional ordinary connections.
    cost=min(6,rate/262144)+min(6,max(0,rtt-65)/20)+min(4,40*retry)
    ch.update(busy=rate>393216 or (ch.get('busy',False) and rate>131072),blocked=blocked,stamp=now,cost=.6*cost+.4*ch.get('cost',cost))

def health(ch,ok):
    ch['miss']=0 if ok else ch.get('miss',0)+1
    ch['hits']=ch.get('hits',0)+1 if ok else 0
    down=ch.get('down',False)
    if ch['miss']>=3:down=True
    if ch['hits']>=2:down=False
    if down!=ch.get('down',False):print('HEALTH',ch['port'],'DOWN' if down else 'UP',flush=True)
    ch['down']=down

def rank(channels,now):
    ready=[c for c in channels if c['ready']]
    def key(c):
        fresh=now-c.get('stamp',-100)<8
        return (c.get('down',False),c.get('reserve',False) or (fresh and c.get('blocked',False)),
                not c.get('reserve',False) and fresh and c.get('blocked',False),
                fresh and c.get('busy',False),c['active']+(c.get('cost',0) if fresh else 0),c['total'])
    # Keep penalized channels as a last resort if all healthier listeners fail.
    return sorted(ready,key=key)

async def probe(ch,ctx,sni,delay):
    await asyncio.sleep(delay)
    while True:
        if not ch['ready']:
            await asyncio.sleep(1)
            continue
        generation=ch.get('pid')
        try:
            _,w=await asyncio.wait_for(asyncio.open_connection('127.0.0.1',ch['port'],
                ssl=ctx,server_hostname=sni),2.5)
            w.close()
            ok=True
        except (OSError,asyncio.TimeoutError):
            ok=False
        if ch.get('pid')==generation and ch['ready']:health(ch,ok)
        await asyncio.sleep(3 if ch.get('miss') or ch.get('down') else 20)

async def watchdog(tasks):
    addr=os.getenv('NOTIFY_SOCKET')
    if addr and addr.startswith('@'):addr='\\0'+addr[1:]
    while True:
        if any(t.done() for t in tasks):
            raise RuntimeError('pool supervisor stopped')
        if addr:
            with socket.socket(socket.AF_UNIX,socket.SOCK_DGRAM) as sock:
                sock.setblocking(False)
                sock.sendto(b'WATCHDOG=1',addr)
        await asyncio.sleep(4)

async def monitor(channels,node):
    tick=0
    while True:
        await asyncio.sleep(2)
        try:
            p=await asyncio.create_subprocess_exec('/usr/bin/ss','-HtinOp','state','established',
                'dst '+ADDRESSES[node]+' and dport = :22',stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.DEVNULL)
            try:out,_=await asyncio.wait_for(p.communicate(),1.5)
            finally:
                if p.returncode is None:
                    with contextlib.suppress(ProcessLookupError):p.kill()
                    await p.wait()
            by_pid={c.get('pid'):c for c in channels if c['ready']}
            for line in out.decode(errors='replace').splitlines():
                m=re.search(r'pid=(\d+),',line)
                if m and int(m[1]) in by_pid:sample(by_pid[int(m[1])],line,time.monotonic())
            if tick%30==2:
                print('POOL_METRICS',node,[(c['port'],c['active'],round(c.get('cost',0),2),
                    time.monotonic()-c.get('stamp',-100)<8) for c in channels],flush=True)
        except (OSError,ValueError,asyncio.TimeoutError):
            if tick%30==0:print('METRICS_UNAVAILABLE',node,flush=True)
        tick+=1

async def serve(node, listen, base, size, reserve=None, sni=None):
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGTERM, signal.SIGINT):
        loop.add_signal_handler(sig, stop.set)
    channels = [dict(port=base+i, active=0, ready=False, total=0) for i in range(size)]
    clients = set()

    async def supervise(ch):
        command = ['ssh', '-T', '-L', f'127.0.0.1:{ch["port"]}:127.0.0.1:443', '-i', ROOT+'/id_ed25519']
        for opt in ('IdentitiesOnly=yes','BatchMode=yes','ExitOnForwardFailure=yes','ConnectTimeout=10',
                    'ServerAliveInterval=10','ServerAliveCountMax=2','StrictHostKeyChecking=yes',
                    f'UserKnownHostsFile={ROOT}/known_hosts_{node}','GlobalKnownHostsFile=/dev/null',
                    'UpdateHostKeys=no','IPQoS=none','ControlMaster=no','ControlPath=none'):
            command += ['-o', opt]
        command += ['frogplug-cascade@'+ADDRESSES[node], 'frogplug-cascade-hold']
        if os.getuid()==0:
            command=['runuser','-u','frogplug-cascade','--']+command
        while not stop.is_set():
            proc = await asyncio.create_subprocess_exec(*command, stdout=asyncio.subprocess.DEVNULL,
                    stderr=asyncio.subprocess.DEVNULL, start_new_session=True)
            ch.update(pid=proc.pid,previous=None,bad=0,good=0,blocked=False,cost=0,stamp=-100,
                      miss=0,hits=0,down=False,busy=False)
            try:
                for _ in range(100):
                    if proc.returncode is not None or stop.is_set(): break
                    try:
                        r,w=await asyncio.wait_for(asyncio.open_connection('127.0.0.1',ch['port']),.2)
                        w.close(); await w.wait_closed(); ch['ready']=True
                        print('CHANNEL_UP',node,ch['port'],flush=True); break
                    except (OSError,asyncio.TimeoutError): await asyncio.sleep(.1)
                if not ch['ready'] and proc.returncode is None:
                    proc.terminate()
                await proc.wait()
            finally:
                ch['ready']=False
                if proc.returncode is None:
                    with contextlib.suppress(ProcessLookupError):os.killpg(proc.pid,signal.SIGTERM)
                    try:await asyncio.wait_for(proc.wait(),5)
                    except asyncio.TimeoutError:
                        with contextlib.suppress(ProcessLookupError):os.killpg(proc.pid,signal.SIGKILL)
                        await proc.wait()
            if not stop.is_set():
                print('CHANNEL_RETRY',node,ch['port'],flush=True);await asyncio.sleep(3)

    async def handle(reader,writer):
        task=asyncio.current_task(); clients.add(task); chosen=None; upstream=None; pumps=[]
        try:
            candidates=rank(routes,time.monotonic())
            for ch in candidates:
                ch['active']+=1
                try:
                    remote,upstream=await asyncio.wait_for(asyncio.open_connection('127.0.0.1',ch['port']),.35)
                    chosen=ch;ch['total']+=1;break
                except (OSError,asyncio.TimeoutError):
                    ch['active']-=1
                    health(ch,False)
            if chosen is None:return
            for w in (writer,upstream):w.get_extra_info('socket').setsockopt(socket.IPPROTO_TCP,socket.TCP_NODELAY,1)
            async def pump(src,dst):
                while True:
                    data=await src.read(65536)
                    if not data:
                        if dst.can_write_eof():dst.write_eof();await dst.drain()
                        return
                    dst.write(data);await dst.drain()
            pumps=[asyncio.create_task(pump(reader,upstream)),asyncio.create_task(pump(remote,writer))]
            await asyncio.gather(*pumps)
        except (OSError,asyncio.TimeoutError):pass
        finally:
            for task in pumps:
                if not task.done():task.cancel()
            if pumps:await asyncio.gather(*pumps,return_exceptions=True)
            for w in (writer,upstream):
                if w:
                    w.close()
                    with contextlib.suppress(OSError,asyncio.TimeoutError):await asyncio.wait_for(w.wait_closed(),2)
            if chosen:chosen['active']-=1
            clients.discard(asyncio.current_task())

    # Refuse occupied backend ports; never adopt somebody else's listener.
    for port in range(base,base+size):
        with socket.socket() as test:
            # Match OpenSSH after a restart with sockets still in TIME_WAIT.
            test.setsockopt(socket.SOL_SOCKET,socket.SO_REUSEADDR,1)
            test.bind(('127.0.0.1',port))
            test.listen(1)
    routes=channels.copy()
    if reserve:
        if reserve==listen or reserve in range(base,base+size):raise ValueError('overlapping reserve')
        routes.append(dict(port=reserve,active=0,ready=True,total=0,reserve=True))
    server=await asyncio.start_server(handle,'127.0.0.1',listen,start_serving=False)
    supervisors=[asyncio.create_task(supervise(c)) for c in channels]
    supervisors.append(asyncio.create_task(monitor(channels,node)))
    if sni:
        ctx=ssl.create_default_context()
        supervisors.extend(asyncio.create_task(probe(c,ctx,sni,i*.7)) for i,c in enumerate(routes))
    try:
        for _ in range(150):
            if reserve or any(c['ready'] for c in channels):break
            await asyncio.sleep(.1)
        if not any(c['ready'] for c in routes):raise RuntimeError('Pool startup failed')
        await server.start_serving();print('POOL_READY',node,listen,size,flush=True)
        guard=asyncio.create_task(watchdog(supervisors.copy()))
        stopping=asyncio.create_task(stop.wait())
        supervisors.extend([guard,stopping])
        await asyncio.wait([guard,stopping],return_when=asyncio.FIRST_COMPLETED)
        if guard.done():guard.result()
    finally:
        stop.set();server.close();await server.wait_closed()
        for t in list(clients)+supervisors:t.cancel()
        await asyncio.gather(*list(clients),*supervisors,return_exceptions=True)

if __name__=='__main__':
    p=argparse.ArgumentParser();p.add_argument('--node',type=int,choices=(3,4),required=True)
    p.add_argument('--listen',type=int,required=True);p.add_argument('--base',type=int,required=True)
    p.add_argument('--reserve',type=int)
    p.add_argument('--probe-sni')
    p.add_argument('--size',type=int,default=4,choices=range(2,9));a=p.parse_args()
    assert 1024<a.listen<65536 and 1024<a.base and a.base+a.size<65536
    asyncio.run(serve(a.node,a.listen,a.base,a.size,a.reserve,a.probe_sni))
