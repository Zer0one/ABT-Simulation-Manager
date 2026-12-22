#!/bin/bash
# sudo bash TestBacnet.sh /opt/abt-sim/current/abt-sim
# Con ABT_TEST_IDLE=yes provare anche 120 s reali senza interrogazioni della GUI.
# Tutte le interfacce e tutti i processi creati vivono nei namespace di prova.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $# == 1 && -x $1 ]]
app=$(realpath "$1")
unshare --pid --fork --mount-proc --net --mount --propagation private /usr/bin/python3 -I - "$app" <<'PY'
import os,sys,json,time,pwd,threading,socket,struct,fcntl,hashlib,subprocess as sp
from pathlib import Path
if os.getpid()!=1: raise RuntimeError('PID namespace')
def sh(*args,**kw): return sp.run(args,check=True,**kw)
app=sys.argv[1]
os.chdir('/')
os.umask(0o022)
sh('mount','-t','sysfs','-o','ro,nosuid,nodev,noexec','sysfs','/sys')
if os.listdir('/sys/class/net')!=['lo']: raise RuntimeError('network namespace')
for folder in ['/run','/etc/abt-sim','/var/lib/abt-sim','/var/lib/abt-bridge','/srv','/tmp']:
 sh('mount','-t','tmpfs','-o','mode=0755','tmpfs',folder)
os.chmod('/tmp',0o1777)
u=pwd.getpwnam('abt-sim')
def grant(path,mode=0o600):
 os.chown(path,u.pw_uid,u.pw_gid)
 os.chmod(path,mode)
def write(path,data):
 p=Path(path)
 tmp=p.with_suffix('.tmp')
 tmp.write_text(data)
 grant(tmp)
 tmp.replace(p)
for d in ['abt-vm','abt-bridge','abt-sim','abt-address','abt-observer']:
 Path('/run',d).mkdir(mode=0o755)
for d in ['/var/lib/abt-sim','/run/abt-sim','/run/abt-observer']:grant(d,0o700)
write('/run/abt-address/ip','198.51.100.1')
sh('openssl','req','-x509','-newkey','rsa:2048','-nodes','-days','1','-subj','/CN=QA','-keyout','/etc/abt-sim/key.pem','-out','/etc/abt-sim/cert.pem',stderr=sp.DEVNULL)
for f in Path('/etc/abt-sim').glob('*.pem'):grant(f)
bridge='br-abt'
tap='ABTSimTAP01'
ident='000000000A'+'0'*54
token='1'*32
mac='02:00:00:00:00:0a'
dhcp,auto,assigned='192.0.2.11','169.254.2.3','192.0.2.12'
station=dict(id='Dev_QA',code='AS900001',model='PXC7.E400L',ip=assigned,instance=900001,udpPort=47808)
lease=dict(tap=1,token=token,station=station,creating=False)
slot=dict(code=station['code'],model=station['model'],project='QA',firmware='B'*64,lease=lease)
write('/var/lib/abt-sim/stations.json',json.dumps({ident:slot}))
# PID 1 simula solo le risposte di stato dei due servizi interni.
def serve(path,reply):
 srv=socket.socket(socket.AF_UNIX)
 srv.bind(path)
 grant(path)
 srv.listen()
 def worker():
  while True:
   with srv.accept()[0] as c:
    size,=struct.unpack('!I',c.recv(4,socket.MSG_WAITALL))
    cmd=json.loads(c.recv(size,socket.MSG_WAITALL))
    assert cmd.get('op',cmd.get('mode'))=='status'
    body=json.dumps(reply).encode()
    c.sendall(struct.pack('!I',len(body))+body)
 threading.Thread(target=worker,daemon=True).start()
serve('/run/abt-vm/01.sock',dict(ok=True,state='running',pid=999,token=token,id=ident,protocol=1))
serve('/run/abt-bridge/control.sock',dict(network=dict(deviceId=bridge,devices=[],tapNumbers=[1],revision='test',busy=True)))
def ip(args):sh('ip',*args.split())
ip('link set lo up')
ip('link add br-abt type bridge')
ip('link set br-abt up')
ip('address add 192.0.2.1/24 dev br-abt')
ip('address add 169.254.2.1/16 dev br-abt')
ip('tuntap add dev '+tap+' mode tap user abt-sim')
fd=os.open('/dev/net/tun',os.O_RDWR)
fcntl.ioctl(fd,0x400454ca,struct.pack('16sH',tap.encode(),0x1002))
ip('link set '+tap+' alias abt-sim')
ip('link set '+tap+' master br-abt up')
index=socket.if_nametoindex(tap)
sh('bridge','fdb','replace',mac,'dev',tap,'master','static')
def neighbor(addr,m=mac):ip('neigh replace '+addr+' lladdr '+m+' nud permanent dev '+bridge)
for addr in (dhcp,auto):neighbor(addr)
# Emulazione di una AS nella sola TAP. L'Auto-IP non risponde. I due seriali
# sono indipendenti dal MAC e obbligano a rileggere il valore dopo Assign.
answers={dhcp:4194303}
serials={4194303:'QA-PRE-ASSIGN',900001:'QA-POST-ASSIGN'}
queries=[]
serialQueries=[]
def guest():
 while True:
  packet=os.read(fd,65536)
  if len(packet)<59 or packet[12:15]!=b'\x08\x00\x45' or packet[23]!=17:continue
  addr=socket.inet_ntoa(packet[30:34])
  if packet[36:38]!=b'\xba\xc0' or packet[38:40] not in (b'\x00\x19',b'\x00\x1a'):continue
  q=packet[42:42+packet[39]-8]
  if q[9:11]!=b'\x0c\x0c':continue
  if q[15:]==b'\x19\x4b':queries.append(addr)
  elif q[15:]==b'\x1a\x01\x74':
   serialQueries.append((addr,struct.unpack('!I',q[11:15])[0] & 4194303))
  else:continue
  instance=answers.get(addr)
  if instance is None:continue
  oid=struct.pack('!I',(8<<22)|instance)
  if q[15:]==b'\x19\x4b':
   reply=bytes.fromhex('810a0017010030')+q[8:11]+oid+bytes.fromhex('194b3ec4')+oid+b'\x3f'
  else:
   if q[11:15]!=oid:continue
   value=b'\x00'+serials[instance].encode('ascii')
   ack=bytes.fromhex('010030')+q[8:]+bytes([0x3e,0x75,len(value)])+value+b'\x3f'
   reply=b'\x81\x0a'+struct.pack('!H',4+len(ack))+ack
  udp=packet[36:38]+packet[34:36]+struct.pack('!HH',len(reply)+8,0)+reply
  h=struct.pack('!BBHHHBBH',69,0,20+len(udp),0,0,64,17,0)+packet[30:34]+packet[26:30]
  ck=sum(struct.unpack('!10H',h))
  while ck>>16:ck=(ck&65535)+(ck>>16)
  h=h[:10]+struct.pack('!H',65535-ck)+h[12:]
  os.write(fd,packet[6:12]+bytes.fromhex(mac.replace(':',''))+packet[12:14]+h+udp)
threading.Thread(target=guest,daemon=True).start()
helper=None
sock=Path('/run/abt-sim/helper.sock')
def restart():
 global helper
 if helper:helper.terminate();helper.wait(10)
 sock.unlink(missing_ok=True)
 helper=sp.Popen([app,'helper'],user=u.pw_uid,group=u.pw_gid,extra_groups=[],umask=0o077)
 for _ in range(120):
  if sock.exists():time.sleep(.2);return
  assert helper.poll() is None
  time.sleep(.1)
 raise AssertionError('Helper')
def status():
 body=sh('curl','-q','--noproxy','*','--max-time','5','-fsS','--unix-socket',str(sock),'-H','Content-Type: application/json',
         '-d','{"op":"status","projectId":"sessions"}','http://localhost/api',stdout=sp.PIPE).stdout
 return json.loads(body)['data']['stations'][0]
def check(observed,hint,state,expected):
 owner=hashlib.sha256((ident+'/'+token).encode()).hexdigest().upper()
 obs=dict(owner=owner,mac=mac,ip=observed,index=index,primaryHint=hint,dhcp=False)
 start=len(queries)
 serialStart=len(serialQueries)
 instance=answers[expected]
 until=time.monotonic()+13
 while time.monotonic()<until:
  obs['at']=int(time.monotonic()*1000)-100
  write('/run/abt-observer/'+tap+'.json',json.dumps(obs))
  row=status()
  assert row['state']=='running',row
  if (len(queries)>start and row['bacnet']==state and row['currentIp']==expected
      and (expected,instance) in serialQueries[serialStart:] and row.get('serialNumber')==serials[instance]):
   print('OK',observed,'->',expected,state,'Serial_Number',instance,row['serialNumber'],flush=True)
   return
  time.sleep(.25)
 raise AssertionError((row['bacnet'],row['bacnetDetail'],queries[start:],row.get('serialNumber'),serialQueries[serialStart:]))
# Le due righe ARP primarie rendono indispensabile il suggerimento della
# sessione. Alla seconda esecuzione resta solo il candidato ARP univoco.
neighbor('192.0.2.21')
if os.getenv('ABT_TEST_IDLE')=='yes':
 def observer():
  return sp.Popen(['setpriv','--reuid=abt-sim','--regid=abt-sim','--clear-groups','--no-new-privs',
   '--inh-caps=+net_raw','--ambient-caps=+net_raw',app,'observe'],umask=0o077)
 def observe(addr):
  guestmac=bytes.fromhex(mac.replace(':',''))
  seen=Path('/run/abt-observer/'+tap+'.json')
  for _ in range(35):
   os.write(fd,b'\xff'*6+guestmac+bytes.fromhex('08060001080006040001')+guestmac+
     socket.inet_aton(addr)+bytes(6)+socket.inet_aton(addr))
   time.sleep(.2)
   if seen.exists():
    d=json.loads(seen.read_text())
    if d.get('ip')==addr and d.get('primaryHint')==dhcp:return
  raise AssertionError('Attesa osservatore '+addr)
 running=observer()
 observe(dhcp)
 print('Attesa scadenza indirizzo primario sulla TAP',flush=True)
 time.sleep(121)
 observe(auto)
 running.terminate();running.wait(10)
 running=observer()
 time.sleep(1)
 observe(auto)
 restart()
 for _ in range(32):
  row=status()
  if row['bacnet']=='unassigned' and row['currentIp']==dhcp:break
  time.sleep(.25)
 assert row['bacnet']=='unassigned' and row['currentIp']==dhcp and queries==[dhcp],queries
 print('OK osservatore reale, 121 s, Auto-IP, riavvio e risposta DHCP',flush=True)
 running.terminate();running.wait(10)
restart()
check(auto,dhcp,'unassigned',dhcp)
ip('neigh del 192.0.2.21 dev '+bridge)
restart()
check(auto,None,'unassigned',dhcp)
neighbor(assigned)
answers={assigned:900001}
check(assigned,dhcp,'online',assigned)
# Un MAC differente non deve poter confermare lo stato precedente.
neighbor(assigned,'02:00:00:00:00:0b')
restart()
count=len(queries)
serialCount=len(serialQueries)
for i in range(10):
 row=status()
 assert row['bacnet'] not in ('online','unassigned','busy'),row
 time.sleep(.25)
assert assigned not in queries[count:]
assert not serialQueries[serialCount:]
print('OK conflitto ARP respinto')
helper.terminate();helper.wait(10)
PY
