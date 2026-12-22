#!/bin/bash
# sudo bash TestPool.sh /opt/abt-sim/current/abt-sim
# Debian con gli utenti del Manager. Nessun servizio o disco della VM reale.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $# == 1 && -x $1 ]]
app=$(realpath "$1")
unshare --net --mount --propagation private --fork /bin/bash -se "$app" <<'TEST'
set -eu
export LC_ALL=C
app=$1
mount -t sysfs -o ro,nosuid,nodev,noexec sysfs /sys
[[ $(ls /sys/class/net) == lo ]]
for path in /run /var/lib/abt-bridge /var/lib/abt-sim /etc/abt-sim; do
    mount -t tmpfs -o mode=0755 tmpfs "$path"
done
test ! -e /run/systemd/private
cd /
install -d -m 755 /run/abt-address /run/abt-vm
install -d -m 750 -o abt-bridge -g abt-sim /run/abt-bridge
chown abt-bridge:abt-sim /var/lib/abt-bridge
install -d -m 700 -o abt-sim -g abt-sim /var/lib/abt-sim /run/abt-sim
echo 192.0.2.2 >/run/abt-address/ip
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=Test' \
    -keyout /etc/abt-sim/key.pem -out /etc/abt-sim/cert.pem 2>/dev/null
chown abt-sim:abt-sim /etc/abt-sim/*.pem
ip link add name br-abt type bridge
ip link set br-abt alias abt-sim
ip link set br-abt up
# Situazione critica di aggiornamento dalla versione con 25 TAP predefinite.
for n in {01..25}; do
    tap=ABTSimTAP$n
    ip tuntap add dev "$tap" mode tap user abt-sim
    ip link set "$tap" alias abt-sim
    ip link set "$tap" master br-abt up
done
helper= bridge=
finish(){
    if [[ -n $helper ]]; then kill "$helper" 2>/dev/null || true; wait "$helper" || true; fi
    if [[ -n $bridge ]]; then kill "$bridge" 2>/dev/null || true; wait "$bridge" || true; fi
}
trap finish EXIT
start(){
    setpriv --reuid=abt-bridge --regid=abt-sim --clear-groups --no-new-privs \
        --inh-caps=+net_admin --ambient-caps=+net_admin "$app" bridge &
    bridge=$!
    for _ in {1..100}; do test -S /run/abt-bridge/control.sock && break; sleep .1; done
    test -S /run/abt-bridge/control.sock
    setpriv --reuid=abt-sim --regid=abt-sim --clear-groups --no-new-privs "$app" helper &
    helper=$!
    for _ in {1..100}; do test -S /run/abt-sim/helper.sock && break; sleep .1; done
    test -S /run/abt-sim/helper.sock
}
start
python3 - <<'PY'
import fcntl,http.client,json,socket,struct,subprocess
class Local(http.client.HTTPConnection):
 def connect(self):
  self.sock=socket.socket(socket.AF_UNIX)
  self.sock.settimeout(30)
  self.sock.connect('/run/abt-sim/helper.sock')
def post(op='status',expected=True,**kw):
 c=Local('localhost')
 c.request('POST','/api',json.dumps(dict(op=op,**kw)),{'Content-Type':'application/json'})
 d=json.loads(c.getresponse().read())
 c.close()
 assert d['ok']==expected, (op,d.get('error'))
 return d['data']
def taps():
 return {t['number']:t for t in post()['taps']}
def remove(t,allowed):
 post('removeTap',allowed,number=t['number'],revision=t['revision'])
p=dict(id='A'*64,name='QA',version='6.1',stations=[
  dict(id='Dev_1',code='AS1',model='PXC5.E003',ip='192.0.2.100',instance=101,udpPort=47808)])
kw=dict(projectId=p['id'],snapshot=p)
assert post()['tapManagement'] and not post()['network']['issue']
assert len(taps())==25
# Un canale Unix fittizio verifica il limite precedente senza contattare PID 1.
sock=socket.socket(socket.AF_UNIX)
sock.bind('/run/abt-vm/26.sock')
post('createTap')
assert taps()[26]['status']=='free'
old=taps()[24]
remove(taps()[2],True)
remove(old,False)
assert set(taps())==set(range(1,27))-{2}
post('createTap')
assert set(taps())==set(range(1,27))
with open('/dev/net/tun','r+b',buffering=0) as port:
 fcntl.ioctl(port,0x400454ca,struct.pack('16sH22x',b'ABTSimTAP03',0x1002))
 blocked=taps()[3]
 assert blocked['status']=='blocked'
 remove(blocked,False)
def pin(n):
 current=post(**kw)['stations'][0]
 post('pin',number=n,stationId='Dev_1',revision=current['revision'],**kw)
pin(26)
assert taps()[26]['status']=='reserved'
remove(taps()[26],False)
subprocess.check_call(['ip','link','set','dev','ABTSimTAP26','down'])
assert taps()[26]['status']=='blocked'
subprocess.check_call(['ip','link','set','dev','ABTSimTAP26','up'])
pin(None)
remove(taps()[26],True)
pin(25)
subprocess.check_call(['ip','tuntap','del','dev','ABTSimTAP25','mode','tap'])
assert taps()[25]['status']=='missing' and taps()[25]['fixed']
assert taps()[24]['status']=='free' and not post()['network']['issue']
remove(taps()[4],True)
print('OK migrazione, creazione, rimozione, revisione, uso, riserva e TAP assente')
PY
finish
helper= bridge=
rm -f -- /run/abt-bridge/control.sock /run/abt-sim/helper.sock
start
curl -qsSf --noproxy '*' --unix-socket /run/abt-sim/helper.sock \
    -H 'Content-Type: application/json' --data '{"op":"status"}' http://localhost/api |
    python3 -c 'import json,sys; v=json.load(sys.stdin)["data"]; assert len(v["taps"])==24 and not v["network"]["issue"] and v["taps"][-1]["status"]=="reserved"'
test ! -e /sys/class/net/ABTSimTAP04
test ! -e /sys/class/net/ABTSimTAP26
test -d /sys/class/net/br-abt/brif/ABTSimTAP25
echo 'OK persistenza del pool sparso e della riserva dopo riavvio di Helper e servizio bridge'
TEST
