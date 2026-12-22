"""Provision isolated Xray carriers. Supply two independent, private 32-byte hex seeds via stdin on MAIN, one per exit. Run once per host."""
import sys,os,uuid,hashlib,json,re,subprocess
from pathlib import Path
os.umask(0o077)
node=int(sys.argv[1])
assert node in (1,3,4) and os.geteuid()==0
root=Path('/etc/fp-transports')
nodes=[3,4] if node==1 else [node]
ips={3:'45.147.227.177',4:'152.234.194.239'}
hosts={3:'nd.d4v4r.space',4:'de.d4v4r.space'}
key={n:input().strip() for n in nodes}
assert all(re.fullmatch('[a-f0-9]{64}',s) for s in key.values())
main=node==1
exe=Path('/opt/fp-transports/xray' if main else '/usr/local/bin/xray')
assert hashlib.sha256(exe.read_bytes()).hexdigest()=='64d46afb80adea1bf97a0d467e83f4a9ac1ebd0995891e84bca3f1a1d1affb1d'
root.mkdir(mode=0o700)
def derive(n,purpose):
 return hashlib.sha256((key[n]+purpose).encode()).hexdigest()
units=Path('/etc/systemd/system')
for i,name,proto in [(1,'ws','tcp'),(2,'quic','udp')]:
 service='fp-'+name+'.service'
 unit="""[Unit]
After=network-online.target ufw.service
Wants=network-online.target
StartLimitIntervalSec=0
[Service]
DynamicUser=yes
NoNewPrivileges=yes
ProtectHome=yes
PrivateTmp=yes
ProtectSystem=strict
LimitCORE=0
LimitNOFILE=8192
MemoryMax=160M
TasksMax=128
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK
Restart=always
RestartSec=5
TimeoutStopSec=15
"""
 cfg=root/(name+'.json')
 unit+=f'LoadCredential=cfg.json:{cfg}\n'
 ins=[];outs=[];rules=[]
 for n in nodes:
  host=hosts[n];tls=dict(minVersion='1.3',alpn=['http/1.1' if i==1 else 'h3'])
  uid=str(uuid.UUID(hex=derive(n,name)[:32],version=4))
  stream=dict(network='ws' if i==1 else 'hysteria',security='tls',tlsSettings=tls)
  if i==1:stream['wsSettings']=dict(path='/links',host=host)
  else:stream['hysteriaSettings']=dict(version=2,auth=derive(n,'transport'))
  if main:
   tls['serverName']=host
   tag=f'link-{n}'
   ins.append(dict(tag=tag,protocol='dokodemo-door',listen='127.0.0.1',port=28500+10*n+i,settings=dict(address='127.0.0.1',port=443,network='tcp')))
   out=dict(tag=tag,protocol='vless',settings=dict(vnext=[dict(address=ips[n],port=2069,users=[dict(id=uid,encryption='none')])]),streamSettings=stream)
   if i==1:out['mux']=dict(enabled=True,concurrency=4)
   outs.append(out)
   rules.append(dict(type='field',inboundTag=[tag],outboundTag=tag))
  else:
   cert=Path('/var/lib/caddy/.local/share/caddy/certificates/acme-v02.api.letsencrypt.org-directory')/host/(host+'.crt')
   assert cert.exists() and cert.with_suffix('.key').exists()
   tls['certificates']=[dict(certificateFile=f'/run/credentials/{service}/cert',keyFile=f'/run/credentials/{service}/key')]
   ins.append(dict(tag='in',listen=ips[n],port=2069,protocol='vless',settings=dict(clients=[dict(id=uid)],decryption='none'),streamSettings=stream))
   allow=dict(network='tcp',ip=['127.0.0.1/32'],port='443')
   outs=[dict(tag='deny',protocol='blackhole'),dict(tag='local',protocol='freedom',settings=dict(redirect='127.0.0.1:443',finalRules=[dict(action='allow',**allow),dict(action='block')]))]
   rules=[dict(type='field',outboundTag='local',**allow)]
   unit+=f"LoadCredential=cert:{cert}\nLoadCredential=key:{cert.with_suffix('.key')}\n"
   args=f'INPUT -p {proto} -s 78.17.98.73/32 -d {ips[n]}/32 --dport 2069 -m comment --comment fp-live-{name} -j ACCEPT'
   unit+=f'ExecStartPre=+/usr/sbin/iptables -w 5 -I {args}\nExecStopPost=-+/usr/sbin/iptables -w 5 -D {args}\n'
 raw=json.dumps(dict(log=dict(loglevel='none'),inbounds=ins,outbounds=outs,routing=dict(rules=rules)))
 test=raw if main else raw.replace(f'/run/credentials/{service}/cert',str(cert)).replace(f'/run/credentials/{service}/key',str(cert.with_suffix('.key')))
 assert subprocess.run([str(exe),'run','-test','-c','stdin:'],input=test.encode(),capture_output=True).returncode==0
 cfg.write_text(raw)
 unit+=f'ExecStart={exe} run -c %d/cfg.json\n[Install]\nWantedBy=multi-user.target\n'
 with (units/service).open('x') as f:f.write(unit)
 (units/service).chmod(0o644)
 print('validated',node,service)
if not main:
 base=units/'fp-renew'
 path=f"""[Path]
PathChanged={cert}
PathChanged={cert.with_suffix('.key')}
[Install]
WantedBy=multi-user.target
"""
 renewal=f"""[Unit]
StartLimitIntervalSec=600
StartLimitBurst=5
[Service]
Type=oneshot
Restart=on-failure
RestartSec=45
ExecStartPre=/bin/sleep 5
ExecStartPre=/usr/bin/openssl x509 -in {cert} -checkend 3600 -noout
ExecStartPre=/usr/bin/python3 -c "import ssl; ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain('{cert}','{cert.with_suffix('.key')}')"
ExecStart=/usr/bin/systemctl try-restart fp-ws.service
ExecStart=/bin/sleep 8
ExecStart=/usr/bin/systemctl try-restart fp-quic.service
"""
 for suffix,data in [('.service',renewal),('.path',path)]:
  with base.with_suffix(suffix).open('x') as f:f.write(data)
  base.with_suffix(suffix).chmod(0o644)
