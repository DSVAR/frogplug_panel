"""Read-only socket sampling. Publishes only numeric per-channel metrics."""
import collections,json,os,pathlib,re,subprocess,sys,time
ROOT=pathlib.Path(sys.argv[1]) if __name__=='__main__' else None
PORTS={3:[*range(27430,27438),31343],4:[*range(27440,27444),31443]}
def sockets(expr):
    return subprocess.check_output(['ss','-HtinOp','state','established',expr],text=True,timeout=4).splitlines()
def collect(previous,now):
    mapping={}
    for path in pathlib.Path('/proc').glob('[0-9]*/cmdline'):
        try:
            if path.stat().st_uid!=os.getuid():continue
            args=path.read_bytes().split(b'\0')
            if args[0].split(b'/')[-1]!=b'ssh':continue
            target=args[args.index(b'-L')+1]
            m=re.fullmatch(rb'127.0.0.1:(\d+):127.0.0.1:443',target)
            if m:mapping[path.parent.name]=int(m[1])
        except (OSError,ValueError,IndexError):continue
    links={}
    for line in sockets('dport = :22'):
        pid=re.search(r'pid=(\d+),',line)
        if not pid or pid[1] not in mapping:continue
        values={k:float(v) for k,v in re.findall(r'\b(rtt|bytes_sent|bytes_received|bytes_retrans|backoff):([\d.]+)',line)}
        links[mapping[pid[1]]]=(pid[1],values)
    clients=collections.defaultdict(set)
    for line in sockets('dst 127.0.0.1'):
        parts=line.split()
        if len(parts)>=4 and 'python3' in line:clients[int(parts[3].rsplit(':',1)[1])].add(parts[2])
    rows=[]
    for node,ports in PORTS.items():
        for port in ports:
            reserve=port==ports[-1]
            pid,v=links.get(port,('',{}))
            sent=v.get('bytes_sent',0);rx=v.get('bytes_received',0);ret=v.get('bytes_retrans',0)
            last=previous.get(port)
            speed=retry=0
            if pid and last and pid==last[0] and 0<now-last[1]<=30:
                delta=max(0,sent-last[2])
                speed=8*(delta+max(0,rx-last[3]))/(now-last[1])/1e6
                retry=100*max(0,ret-last[4])/max(1,delta)
            rtt=v.get('rtt',0)
            state='down' if not pid else 'slow' if (rtt>180 or v.get('backoff',0)>=2 or (retry>10 and last and sent-last[2]>65536)) else 'ok'
            # Pool TLS checks last up to 2.5 seconds. Only count persistent
            # sockets on standby so these checks cannot trigger failover.
            count=len(clients[port] & last[6]) if reserve and last else (0 if reserve else len(clients[port]))
            used=reserve and count>0
            switch=int(bool(used and last and not last[5]))
            previous[port]=(pid,now,sent,rx,ret,used,clients[port])
            rows.append(dict(Node=node,Port=port,Reserve=reserve,State=state,Active=count,Rtt=round(rtt,1),Speed=round(speed,3),Retry=round(retry,2),Switch=switch))
    return rows
if __name__=='__main__':
    previous={}
    collect(previous,time.time())
    time.sleep(4)
    while True:
        t=time.time()
        rows=collect(previous,t)
        temp=ROOT/'snapshot.tmp'
        temp.write_text(json.dumps(dict(Time=int(t),Rows=rows),separators=(',',':')))
        temp.replace(ROOT/'snapshot.json')
        time.sleep(max(1,10-time.time()+t))
