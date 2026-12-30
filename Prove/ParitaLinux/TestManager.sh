#!/bin/bash
# Test di integrazione Linux. Tutte le VM sono sintetiche, in namespace separati.
# sudo bash TestManager.sh /opt/abt-sim/current/abt-sim
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $# == 1 && -x $1 ]]
app=$(realpath "$1")
unshare --pid --fork --mount-proc --net --mount --propagation private /usr/bin/python3 - "$app" <<'PY'
import io,zipfile,os,sys,struct,secrets,base64,socket,ssl,json,time,pwd,hashlib,subprocess as sp,signal,urllib.parse,http.client
from pathlib import Path
import select,traceback
assert os.getpid()==1
app=sys.argv[1]
def sh(*args,**kw): return sp.run(args,check=True,**kw)
sh('mount','-t','sysfs','-o','ro,nosuid,nodev,noexec','sysfs','/sys')
assert os.listdir('/sys/class/net')==['lo']
for folder in ['/run','/etc/abt-sim','/var/lib/abt-sim','/var/lib/abt-bridge','/srv','/tmp']:
 sh('mount','-t','tmpfs','-o','mode=0755','tmpfs',folder)
assert not Path('/run/systemd/private').exists()
os.chdir('/')
os.chmod('/tmp',0o1777)
os.umask(0o077)
u=pwd.getpwnam('abt-sim')
g=u.pw_gid
def grant(p,mode=0o600):
 os.chown(p,u.pw_uid,g); os.chmod(p,mode)
def private(p):
 p.mkdir(exist_ok=True,parents=True);grant(p,0o700);return p
root=private(Path('/var/lib/abt-sim'))
private(Path('/srv/abt-sim'))
private(Path('/run/abt-sim'))
sh('install','-d','-m','0755','/run/abt-vm','/run/abt-address')
sh('install','-d','-m','0750','-o','abt-bridge','-g','abt-sim','/run/abt-bridge','/var/lib/abt-bridge')
ip='192.0.2.2'
def write(p,data,mode=0o600):
 Path(p).write_bytes(data if isinstance(data,bytes) else data.encode());grant(p,mode)
write('/run/abt-address/ip',ip,0o644)
for name,value in [('username','qa'),('password',secrets.token_hex(18))]: write('/etc/abt-sim/'+name,value)
auth='Basic '+base64.b64encode(('qa:'+value).encode()).decode()
sh('openssl','req','-x509','-newkey','rsa:2048','-nodes','-days','1','-subj','/CN=QA','-keyout','/etc/abt-sim/key.pem','-out','/etc/abt-sim/cert.pem',stderr=sp.DEVNULL)
for f in Path('/etc/abt-sim').glob('*.pem'): grant(f)
creds=private(Path('/run/vault'))
write(creds/'simulator-vault',os.urandom(32))
for args in ['link set lo up','link add qa0 type veth peer name client0','link set qa0 up','addr add 192.0.2.2/24 dev qa0','link add br-abt type bridge','link set br-abt alias abt-sim','link set br-abt up']:
 sh('ip',*args.split())
def ready(f):
 for i in range(120):
  try:
   if f():return
  except OSError:pass
  time.sleep(.1)
 raise AssertionError('servizio non pronto')
client=sp.Popen(['unshare','--net','sleep','240'])
ready(lambda:os.readlink('/proc/'+str(client.pid)+'/ns/net')!=os.readlink('/proc/self/ns/net'))
sh('ip','link','set','client0','netns',str(client.pid))
enter=['nsenter','-t',str(client.pid),'-n','--']
sh(*enter,'ip','addr','add','192.0.2.3/24','dev','client0')
sh(*enter,'ip','link','set','client0','up')
runtime=private(Path('/tmp/source'))
model='PXC7.E400L'
basis=runtime/'virtualdevice-image.qcow2'
kernel=runtime/'zImage-virtualarm32.bin'
key=secrets.token_hex(32)
sh('qemu-img','create','-q','--object','secret,id=sec0,file=/dev/stdin','-f','qcow2','-o','encrypt.format=luks,encrypt.key-secret=sec0',str(basis),'16M',input=key.encode())
grant(basis)
write(kernel,bytes.fromhex('03f020e3fdffffea'))
def part(name,b):return dict(name=name,bytes=len(b),sha256=hashlib.sha256(b).hexdigest().upper())
items=[part(f.name,f.read_bytes()) for f in [basis,kernel]]
items += [part('qemu/'+name,b'QA') for name in ['qemu-img.exe','qemu-system-arm.exe']]
items.append(part('qemu/VERSION',b'7.2.0'))
write(runtime/'manifest.json',json.dumps(dict(version=1,models=[model],files=items),separators=(',',':')))
package=io.BytesIO()
with zipfile.ZipFile(package,'w') as archive:
 for f in runtime.iterdir():archive.write(f,f.name)
 for item in items[2:]:archive.writestr(item['name'],b'7.2.0' if item['name']=='qemu/VERSION' else b'QA')
proj=dict(id='A'*64,name='QA',version='6.1',stations=[dict(id='Dev_'+str(i),code='QA'+str(i),model=model,ip='192.0.2.'+str(i+10),instance=100+i,udpPort=47808) for i in [1,2]])
proj['legacyArchiveId']='B'*64
write(root/'gui-project.json',json.dumps(proj))
# PID 1 del namespace crea il canale d'attivazione, come systemd.
def listen(number):
 path='/run/abt-vm/'+number+'.sock'
 listener=socket.socket(socket.AF_UNIX)
 listener.bind(path);listener.listen(5);grant(path)
 return listener
listeners={n:listen(n) for n in ('01','02')}
def begin(call):
 pid=os.fork()
 if pid==0:
  try:call()
  except BaseException:traceback.print_exc();os._exit(1)
  os._exit(0)
 return pid
def finish(pid):
 assert os.waitpid(pid,0)[1]==0
def worker(number='01'):
 listener=listeners[number]
 pid=os.fork()
 if pid==0:
  os.setgroups([]);os.setgid(g);os.setuid(u.pw_uid)
  os.dup2(listener.fileno(),3);os.set_inheritable(3,True)
  os.environ.update(LISTEN_PID=str(os.getpid()),LISTEN_FDS='1')
  os.execv(app,[app,'vm',number])
 return pid
def service(name):
 env=os.environ.copy()
 if name=='helper':env['CREDENTIALS_DIRECTORY']=str(creds)
 return sp.Popen([app,name],env=env,user=u.pw_uid,group=g,extra_groups=[])
bridge=sp.Popen(['setpriv','--reuid=abt-bridge','--regid=abt-sim','--clear-groups','--no-new-privs','--inh-caps=+net_admin','--ambient-caps=+net_admin',app,'bridge'])
ready(lambda:Path('/run/abt-bridge/control.sock').exists())
# La socket vera non è visibile nel namespace. Un import non deve connettersi
# nemmeno al sostituto privato, indipendentemente dallo stato di QEMU.
apt=socket.socket(socket.AF_UNIX)
apt.bind('/run/abt-qemu.sock')
grant(Path('/run/abt-qemu.sock'))
apt.listen(1)
helper=service('helper')
ready(lambda:Path('/run/abt-sim/helper.sock').exists())
gui=service('gui')
sslctx=ssl._create_unverified_context()
def web(path,body,more={}):
 c=http.client.HTTPSConnection(ip,47891,timeout=80,context=sslctx)
 c.request('POST',path,body,{'Content-Type':'application/json','Authorization':auth,'X-ABT':'1','Origin':'https://'+ip+':47891',**more})
 r=c.getresponse()
 data=r.read();c.close()
 if r.getheader('Content-Type')=='application/octet-stream':return data
 if not data:raise RuntimeError((path,r.status))
 return json.loads(data)
ready(lambda:web('/api',b'{"op":"connectionInfo"}')['ok'])
conn=web('/api',b'{"op":"connectionInfo"}')['data']['connectionId']
def post(op='status',ok=True,**kw):
 d=web('/api',json.dumps(dict(op=op,connectionId=conn,**kw)))
 assert d['ok']==ok,(op,d.get('error'))
 return d.get('data')
def inv():return post()['inventory']
def row(i=0):return inv()['stations'][i]
def command(op,i=0,**kw):
 s=row(i)
 return dict(op=op,stationId=s['id'],projectId=proj['id'],revision=s['revision'],**kw)
def action(op,i=0,**kw):return post(**command(op,i,**kw))
def folder(target,ok=True):
 storage=inv()['storage']
 post('helperFolder',mode='pick' if target else 'default',revision=storage['revision'],value=target,ok=ok)
def download():
 return web('/station-export',json.dumps(dict(connectionId=conn,**command('export'))))
def upload(data,force=False,i=0,ok=True,old=None):
 params=old or dict(connectionId=conn,**command('import',i,force=force))
 d=web('/station-import',data,{'X-Request':urllib.parse.quote(json.dumps(params)),'X-Connection':conn,'Content-Type':'application/octet-stream'})
 assert d['ok']==ok,('import',d.get('error'))
print('GUI HTTPS pronta',flush=True)
assert not inv()['image']['available']
assert inv()['autoStart']==dict(enabled=False,count=0,busy=False,issue=None,delaySeconds=3)
post('autoStartSet',mode='invalid',ok=False)
for invalid in [dict(mode='delay'),dict(mode='delay',number=-1),dict(mode='delay',number=301),
                dict(mode='on',number=0),dict(mode='off',number=3)]:
 post('autoStartSet',ok=False,**invalid)
assert inv()['autoStart']==dict(enabled=False,count=0,busy=False,issue=None,delaySeconds=3)
post('exportRuntime',ok=False)
result=web('/runtime',package.getvalue(),{'Content-Type':'application/octet-stream','X-Filename':'qa.abtruntime','X-Connection':conn})
assert result['ok'],result.get('error')
installed=root/'Runtime'/'VirtualDevice'
assert {p.name for p in installed.iterdir()}=={p.name for p in runtime.iterdir()}|{'qemu-version.txt'}
assert (installed/'qemu-version.txt').read_text()=='7.2.0'
assert not select.select([apt],[],[],0)[0]
q=result['data']['qemu']
assert q['packageVersion']=='7.2.0' and q==inv()['qemu']
def tune(option,value):
 previous=inv()['qemu']['tuning']
 post('qemuTune',mode=option,number=value,revision=previous['revision'])
 current=inv()['qemu']['tuning']
 assert current[option]==bool(value) and current['revision']!=previous['revision']
assert not any(q['tuning'][k] for k in ('pxcCache','pxcAffinity','pxg3Cache','pxg3Affinity','pxg3FinCache','finCacheAvailable'))
post('qemuTune',mode='pxg3FinCache',number=1,revision=q['tuning']['revision'],ok=False)
tune('pxg3Affinity',1)
assert not inv()['qemu']['tuning']['pxcAffinity']
tune('pxcCache',1)
tune('pxcAffinity',1)
tune('pxg3Cache',1)
assert not select.select([apt],[],[],0)[0]
if not Path('/usr/bin/qemu-system-arm').exists():
 assert not q.get('selected') and inv()['image']['available']
 choices=[o['id'] for o in q['options'] if o['installable']]
 if choices: assert q.get('recommendedId') in choices
 print('OK importazione senza QEMU ARM, nessuna installazione automatica, proposta',q.get('recommendedId'),flush=True)
 sys.exit(0)
assert q.get('selected') and not q.get('recommendedId')
print('OK solo importazione .abtruntime, binari Windows esclusi',flush=True)
image=inv()['image']
assert image['available'] and not image.get('canExport'),image.get('issue')
post('keySet',imageId=image['id'],revision=image['revision'],value=key)
assert inv()['image']['configured']
assert len(inv()['taps'])==0
assert row()['tuning'].get('finCache') is None
action('setStationTuning',mode='default,default,on',ok=False)
# Teniamo in attesa il primo avvio lasciando il socket in ascolto senza worker.
first,second=command('start'),command('start',1)
pending=begin(lambda:post(**first))
assert select.select([listeners['01']],[],[],15)[0]
t=time.monotonic()
snapshot=inv()
assert snapshot['stations'][0]['operation']=='start' and time.monotonic()-t<4
assert not snapshot['stations'][1].get('operation')
post(**first,ok=False)
post('setConnection',mode='local',ok=False)
folder('/srv/abt-sim/data',False)
two=worker('02')
post(**second)
assert row(1)['state']=='running' and len(inv()['taps'])==2
def tuned(i,cache=True):
 proc=Path('/proc')/str(row(i)['pid'])
 assert (b'tcg,tb-size=256' in (proc/'cmdline').read_bytes().split(b'\0'))==cache
 allowed=os.sched_getaffinity(int(proc.name))
 # Alcune versioni di QEMU danno lo stesso nome a tutti i thread.
 assert allowed==os.sched_getaffinity(0)
 if len(allowed)==1:return min(allowed)
 pinned=[]
 for t in (proc/'task').iterdir():
  try: mask=os.sched_getaffinity(int(t.name))
  except ProcessLookupError:continue
  if mask!=allowed:pinned.append(mask)
 assert len(pinned)==1 and len(pinned[0])==1 and pinned[0]<=allowed
 return next(iter(pinned[0]))
assert tuned(1)==sorted(os.sched_getaffinity(0))[1%len(os.sched_getaffinity(0))]
tune('pxcCache',0)
tune('pxcAffinity',0)
assert not any(c['removable'] for c in inv()['qemu']['options'])
post('qemuRemove',ok=False,deviceId=q['selected'],revision=q['revision'])
assert not select.select([apt],[],[],0)[0]
action('pause',1)
assert row(1)['state']=='paused'
paused=row(1)
action('setStationTuning',1,mode='off,default')
assert row(1)['pid']==paused['pid'] and row(1)['state']=='paused'
assert row(1)['tuning']['runningCache'] and row(1)['tuning']['runningAffinity']
assert row(1)['tuning']['cache']=='off' and row(1)['tuning']['affinity']=='default'
action('setStationTuning',1,mode='default,default')
action('resume',1)
action('stop',1)
finish(two)
action('reset',1)
assert os.waitpid(pending,os.WNOHANG)==(0,0)
one=worker()
finish(pending)
assert len(inv()['taps'])==2 and row()['state']=='running'
assert tuned(0)==min(os.sched_getaffinity(0))
print('OK cache TCG e affinità prenotate prima di avvii concorrenti',flush=True)
post('autoStartSet',mode='on')
assert inv()['autoStart']['count']==1
action('pause')
assert inv()['autoStart']['count']==0
post('autoStartSet',mode='off')
post('autoStartSet',mode='on')
assert inv()['autoStart']['count']==0
action('resume')
assert inv()['autoStart']['count']==1
print('OK GUI locale, stato e comandi sulla seconda AS mentre la prima attende QEMU, TAP distinte',flush=True)
assert not download()['ok']
folder('/srv/abt-sim/data',False)
action('stop',force=True,ok=False)
action('stop')
finish(one)
assert inv()['autoStart']['count']==0
assert row()['canExport']
disk=list((root/'Disks').glob('*.qcow2'))[0]
def digest():return hashlib.sha256(disk.read_bytes()).digest()
saved=digest()
data=download()
assert isinstance(data,bytes) and data.startswith(b'PK')
upload(data,False,ok=False)
upload(data,True,1,False)
upload(data[:-100],True,ok=False)
assert digest()==saved
old=dict(connectionId=conn,**command('import',force=True))
upload(data,True)
upload(data,True,ok=False,old=old)
assert digest()==saved
action('reset')
assert not disk.exists()
# Le sole preferenze non devono impedire l'importazione della stessa AS
# esportata da Windows con l'identità storica del progetto.
action('setStationTuning',mode='on,off')
legacy=hashlib.sha256((proj['legacyArchiveId']+'/'+row()['id']).encode()).hexdigest().upper()
legacy_mac='02:'+bytes.fromhex(legacy)[:5].hex(':')
archive=io.BytesIO()
with zipfile.ZipFile(io.BytesIO(data)) as src,zipfile.ZipFile(archive,'w') as dst:
 meta=json.loads(src.read('manifest.json'))
 meta.update(stationKey=legacy,mac=legacy_mac)
 raw=json.dumps(meta).encode()
 layer=src.read('disk.qcow2')
 dst.writestr('manifest.json',raw)
 dst.writestr('disk.qcow2',layer)
 dst.writestr('sha256.txt',hashlib.sha256(raw+layer).hexdigest().upper())
upload(archive.getvalue()[:-100],ok=False)
assert row()['tuning']['cache']=='on' and not disk.exists()
upload(archive.getvalue())
assert row()['mac'].lower()==legacy_mac and row()['tuning']['affinity']=='off'
assert set(json.loads((root/'stations.json').read_text()))=={legacy}
action('reset')
action('setStationTuning',mode='default,default')
assert not json.loads((root/'stations.json').read_text())
print('OK import storico con preferenze per AS, identità e registro atomico',flush=True)
upload(data)
assert digest()==saved
settings=post('accessSet',mode='enabled',deviceId=ip,number=47890,value='192.0.2.3',revision=post('accessInfo')['revision'])
assert settings['active']
token=post('accessCode',revision=settings['revision'])['code'].split('.')[-1]
def remote(op,data=b'',**kw):
 header=json.dumps(dict(protocol=3,snapshot=proj,**command(op,**kw))).encode()
 body=struct.pack('!I',len(header))+header+data
 return wire(body,'/v1/archive','application/octet-stream')
def request(cmd):
 body=json.dumps(dict(protocol=3,snapshot=proj,**cmd)).encode()
 answer=json.loads(wire(body,'/v1/request','application/json'))
 assert answer['ok'],answer.get('error')
 return answer.get('data')
def wire(body,path,mime):
 code="""import http.client,ssl,sys
token=sys.stdin.buffer.readline().decode().strip()
c=http.client.HTTPSConnection('192.0.2.2',47890,timeout=60,context=ssl._create_unverified_context())
c.request('POST',sys.argv[1],sys.stdin.buffer.read(),{'Authorization':'Bearer '+token,'Content-Type':sys.argv[2]})
r=c.getresponse()
assert r.status==200,r.status
sys.stdout.buffer.write(r.read())"""
 return sh(*enter,'setpriv','--reuid=abt-sim','--regid=abt-sim','--clear-groups','python3','-c',code,path,mime,
   input=token.encode()+b'\n'+body,stdout=sp.PIPE).stdout
assert json.loads(remote('import',remote('export'),force=True))['ok']
request(command('setStationTuning',mode='on,default'))
assert row()['tuning']['cache']=='on' and row(1)['tuning']['cache']=='default'
def remote_auto(mode,ok=True,**args):
 body=json.dumps(dict(protocol=3,op='autoStartSet',mode=mode,**args)).encode()
 result=json.loads(wire(body,'/v1/request','application/json'))
 assert result['ok']==ok,result.get('error')
 return result.get('data')
def remote_status():return request(dict(op='status',projectId=proj['id']))['autoStart']
assert remote_status()==inv()['autoStart']
remote_auto('off')
remote_auto('delay',number=0)
assert remote_status()==inv()['autoStart']==dict(enabled=False,count=0,busy=False,issue=None,delaySeconds=0)
remote_auto('on')
remote_auto('delay',number=300)
remote_auto('delay',ok=False)
remote_auto('delay',number=-1,ok=False)
remote_auto('delay',number=301,ok=False)
remote_auto('off',number=0,ok=False)
assert remote_status()==inv()['autoStart']==dict(enabled=True,count=0,busy=False,issue=None,delaySeconds=300)
assert digest()==saved
first=command('start')
pending=begin(lambda:request(first))
assert select.select([listeners['01']],[],[],15)[0]
assert row()['operation']=='start'
post(**first,ok=False)
remote_rows=request(dict(op='status',projectId=proj['id']))['stations']
assert remote_rows[0]['operation']=='start' and not remote_rows[1].get('operation')
assert os.waitpid(pending,os.WNOHANG)==(0,0)
one=worker()
finish(pending)
assert inv()['autoStart']['count']==1
assert row()['tuning']['runningCache'] and not row()['tuning']['runningAffinity']
assert b'tcg,tb-size=256' in Path('/proc',str(row()['pid']),'cmdline').read_bytes().split(b'\0')
request(command('setStationTuning',mode='default,default'))
assert row()['tuning']['runningCache'] and not row()['tuning']['defaultCache']
print('OK opzioni per AS via Helper remoto e processo esistente invariato',flush=True)
before=(root/'stations.json').read_bytes()
remote_auto('delay',number=17)
assert remote_status()==inv()['autoStart']==dict(enabled=True,count=1,busy=False,issue=None,delaySeconds=17)
assert before==(root/'stations.json').read_bytes()
print('OK avvio automatico da GUI remota autenticata, estremi 0 e 300, valori non validi, elenco invariato',flush=True)
action('stop')
finish(one)
print('OK comando da Helper remoto, status simultaneo via HTTPS e blocco duplicato dalla GUI locale',flush=True)
post('accessSet',mode='disabled',revision=settings['revision'])
# Conservare il peer fino alla fine per mantenere l’indirizzo della GUI sulla veth.
print('OK trasferimento .abtsim tra client remoto e Helper HTTPS in due reti virtuali isolate',flush=True)
print('OK nuova TAP automatica, export e import via HTTPS, identità, conferma, file troncato e revisione',flush=True)
target=Path('/srv/abt-sim/data')
folder('/srv/abt-sim/../bad',False)
folder(str(target))
assert inv()['storage']['path']==str(target) and disk.exists() and not list((target/'Disks').glob('*.qcow2'))
assert inv()['image']['configured'] and row()['canExport'] and isinstance(download(),bytes)
helper.terminate();helper.wait(10)
helper=service('helper')
ready(lambda:Path('/run/abt-sim/helper.sock').exists() and helper.poll()==None)
time.sleep(1)
assert inv()['storage']['path']==str(target) and inv()['image']['configured']
assert inv()['autoStart']==dict(enabled=True,count=0,busy=False,issue=None,delaySeconds=17)
one=worker()
action('start')
assert row()['state']=='running'
action('stop')
os.waitpid(one,0)
one=worker()
action('start',1)
assert row(1)['state']=='running'
assert len(list((target/'Disks').glob('*.qcow2')))==1
# Solo la seconda AS sintetica, nel PID namespace privato.
qemu=row(1)['pid']
assert qemu>1 and Path('/proc/'+str(qemu)+'/exe').resolve().name=='qemu-system-arm'
os.kill(qemu,signal.SIGSTOP)
action('stop',1,ok=False)
ready(lambda:row(1)['forceStop'])
action('stop',1,force=True)
assert row(1)['state']=='stopped'
os.waitpid(one,0)
print('OK riavvio Helper, disco preesistente, disco nella nuova cartella e chiusura forzata dopo timeout QMP',flush=True)
folder(None)
assert inv()['storage']['path']==str(root) and all(row(i)['canExport'] for i in [0,1])
assert inv()['image']['configured']
one=worker()
action('start',1);action('stop',1)
os.waitpid(one,0)
assert len(list((root/'Disks').glob('*.qcow2')))==1
assert not list((root/'Incoming').iterdir())
print('OK ritorno alla cartella di default e riferimenti ai due dischi',flush=True)
assert inv()['qemu']['tuning']['pxg3Cache']
assert inv()['qemu']['tuning']['pxg3Affinity']
tune('pxcCache',1)
tune('pxcAffinity',1)
# Con il namespace PID e i mount privati allestiti sopra, la perdita dei
# controllori coinvolge solo i processi sintetici avviati da questa prova.
def start_helper():
 global helper
 helper=service('helper')
 def available():
  reply=web('/api',json.dumps(dict(op='status',connectionId=conn)))
  return reply.get('ok') and reply['data'].get('inventory',{}).get('autoStart') is not None
 ready(available)
def stop_service(p):
 p.terminate()
 p.wait(12)
post('autoStartSet',mode='delay',number=300)
one=worker()
action('start')
two=worker('02')
action('start',1)
assert inv()['autoStart']['count']==2
action('setStationTuning',1,mode='off,default')
assert row(1)['tuning']['runningCache']
# Entrambe le VM sintetiche si fermano fuori dal Manager. Il controllore
# sostitutivo risponde alla verifica senza avviare altre macchine.
for pid in (one,two):
 os.kill(pid,signal.SIGTERM)
 finish(pid)
one,two=worker(),worker('02')
assert all(s['state']=='stopped' for s in inv()['stations'])
finish(one)
finish(two)
assert inv()['autoStart']['count']==2
stop_service(helper)
helper=service('helper')
# La prima partenza è immediata. Ridurre l'intervallo in corso a zero
# deve sbloccare subito la seconda, senza attendere i 300 s iniziali.
assert select.select([listeners['01']],[],[],15)[0]
one=worker()
ready(lambda:inv().get('autoStart',{}).get('busy') and sum(s['state']=='running' for s in inv()['stations'])==1)
assert not select.select([listeners['02']],[],[],0.4)[0]
post('autoStartSet',mode='delay',number=0)
assert select.select([listeners['02']],[],[],5)[0]
two=worker('02')
ready(lambda:not inv()['autoStart']['busy'])
assert all(s['state']=='running' for s in inv()['stations'])
assert inv()['qemu']['tuning']['pxg3Cache']
assert inv()['qemu']['tuning']['pxg3Affinity']
tune('pxg3Affinity',0)
assert inv()['qemu']['tuning']['pxcAffinity']
assert row(0)['tuning']['runningCache'] and not row(1)['tuning']['runningCache']
assert row(1)['tuning']['runningAffinity'] and row(1)['tuning']['affinity']=='default'
assert {tuned(0),tuned(1,False)}==set(sorted(os.sched_getaffinity(0))[:2])
print('OK cache e affinità applicate anche agli avvii automatici',flush=True)
assert inv()['autoStart']==dict(enabled=True,count=2,busy=False,issue=None,delaySeconds=0)
action('stop',1)
finish(two)
print('OK due AS, primo avvio immediato, intervallo modificabile durante la coda',flush=True)
old_pid=row()['pid']
assert inv()['autoStart']['count']==1
stop_service(helper)
# Formato precedente, senza il campo delaySeconds.
write(root/'auto-start.json',json.dumps(dict(enabled=True)))
start_helper()
ready(lambda:not inv()['autoStart']['busy'])
assert row()['pid']==old_pid and row()['state']=='running'
assert inv()['autoStart']==dict(enabled=True,count=1,busy=False,issue=None,delaySeconds=3)
print('OK riavvio del solo Helper, stesso processo QEMU',flush=True)
stop_service(gui)
stop_service(helper)
os.kill(one,signal.SIGTERM)
finish(one)
# Il nuovo controllore risponde «ferma» alla vecchia prenotazione. Deve
# seguire un vero avvio dello stesso disco senza GUI e senza richieste HTTP.
helper=service('helper')
assert select.select([listeners['01']],[],[],15)[0]
one=worker()
def guests():
 return [f.parent for f in Path('/proc').glob('[0-9]*/comm') if f.read_text().strip()=='qemu-system-arm']
ready(lambda:len(guests())==1)
gui=service('gui')
ready(lambda:web('/api',b'{"op":"connectionInfo"}')['ok'])
conn=web('/api',b'{"op":"connectionInfo"}')['data']['connectionId']
ready(lambda:not inv()['autoStart']['busy'])
assert row()['state']=='running' and row()['pid']!=old_pid and inv()['autoStart']['count']==1
# Ordine inverso, perdita del controllore osservata dall’Helper ancora vivo.
os.kill(one,signal.SIGTERM)
finish(one)
one=worker()
assert row()['state']=='stopped' and inv()['autoStart']['count']==1
finish(one)
stop_service(helper)
backup=disk.with_suffix('.saved')
disk.rename(backup)
start_helper()
ready(lambda:not inv()['autoStart']['busy'])
assert inv()['autoStart']['issue'] and not disk.exists() and not guests()
snapshot=inv()['autoStart']
post('autoStartSet',mode='delay',number=9)
assert inv()['autoStart']==dict(snapshot,delaySeconds=9)
backup.rename(disk)
assert row()['state']=='stopped' and not guests()
stop_service(helper)
one=worker()
start_helper()
ready(lambda:not inv()['autoStart']['busy'])
assert row()['state']=='running' and not inv()['autoStart']['issue']
action('stop')
finish(one)
stop_service(helper)
start_helper()
assert inv()['autoStart']==dict(enabled=True,count=0,busy=False,issue=None,delaySeconds=9) and not guests()
post('autoStartSet',mode='off')
assert inv()['autoStart']==dict(enabled=False,count=0,busy=False,issue=None,delaySeconds=9)
print('OK ripartenza senza GUI, due ordini di arresto, disco assente e Ferma volontaria',flush=True)
for p in [gui,helper,bridge,client]:p.terminate();p.wait(10)
PY
