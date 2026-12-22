from pathlib import Path
import subprocess as sp
here=Path(__file__).resolve().parent
cache=here.parents[1]/'.artifacts'
def run(*args,**kwargs): sp.run(args,check=True,**kwargs)
def patch(path,old,new):
 s=path.read_text()
 if s.count(old)!=1: raise RuntimeError(f'Source drift in {path}: {old[:40]}')
 path.write_text(s.replace(old,new),encoding='utf8')
for sub,repo,rev,pkg,output in [
 ('mtg21','9seconds/mtg','5899a2f5b3bda263a885c3da450388a198f67cda','.','fp-mtg'),
 ('tp21','telegramdesktop/tproxy-server','52a5feb7fac38f68da5afef9cedd9b3bfc8473ca','./cmd/tproxy-server','fp-tgweb')]:
 base=cache/sub
 if not base.exists():run('git','clone','https://github.com/'+repo+'.git',str(base))
 if not (base/'.git').is_dir():raise RuntimeError('invalid source')
 run('git','fetch','--depth=1','origin',rev,cwd=base) if sp.call(['git','cat-file','-e',rev],cwd=base)!=0 else None
 target=cache/(sub+'-build')
 target.mkdir(exist_ok=True)
 # Extract pinned sources, preserving local work in the clone.
 archive=cache/(sub+'.tar')
 run('git','archive','--format=tar','-o',str(archive),rev,cwd=base)
 run('tar','-xf',str(archive),'-C',str(target))
 m=target/'fpmeter'
 m.mkdir(exist_ok=True)
 for name in ['meter.go','meter_test.go']:
  (m/name).write_bytes((here/name).read_bytes())
 if sub=='mtg21':
  lib=target/'mtglib'
  (lib/'frogplug.go').write_bytes((here/'accounts.go').read_bytes())
  ctx=lib/'stream_context.go'
  p=lib/'proxy.go'
  for f in [ctx,p]:patch(f,'import (','import (\n "github.com/9seconds/mtg/v2/fpmeter"')
  patch(ctx,'type streamContext struct {','type streamContext struct {\n userSecret Secret\n account fpmeter.Account')
  start=p.read_text().index('clientHello, err := fake.ReadClientHello(')
  end=p.read_text().index('if err != nil',start)
  patch(p,p.read_text()[start:end],'clientHello, err := p.userHello(ctx,rewind)\n ')
  patch(p,'fake.SendServerHello(ctx.clientConn, p.secret.Key[:]','fake.SendServerHello(ctx.clientConn, ctx.userSecret.Key[:]')
  patch(p,'dc, conn, err := p.clientObfuscatror.ReadHandshake(ctx.clientConn)','ob := p.clientObfuscatror\n if fpmeter.Enabled(){ob.Secret=ctx.userSecret.Key[:]}\n dc, conn, err := ob.ReadHandshake(ctx.clientConn)')
  patch(p,'if err := p.doTelegramCall(ctx); err != nil {','''if fpmeter.Enabled(){
   if !ctx.account.Valid(){return}
   tracked,stop:=fpmeter.Track(ctx.clientConn,ctx.account,false)
   defer stop()
   ctx.clientConn=tracked
  }
  if err := p.doTelegramCall(ctx); err != nil {''')
 else:
  p=target/'internal/session/session.go'
  patch(p,'import (','import (\n "github.com/telegramdesktop/tproxy-server/fpmeter"')
  patch(p,'s.conn = connection','''if fpmeter.Enabled(){
   var account fpmeter.Account
   for _,a:=range fpmeter.Accounts(){if a.Name==s.session.profile.Name{account=a;break}}
   if !account.Valid(){s.connMu.Unlock(); _=connection.Close(); return}
   tracked,stop:=fpmeter.Track(connection,account,true)
   defer stop()
   connection=tracked
  }
  s.conn = connection''')
 run('gofmt','-w',str(p),str(m))
 run('go','test','./fpmeter',cwd=target)
 import os
 run('go','build','-trimpath','-ldflags=-s -w','-o',str(cache/output),pkg,cwd=target,env=dict(os.environ,GOOS='linux',GOARCH='amd64',CGO_ENABLED='0'))
