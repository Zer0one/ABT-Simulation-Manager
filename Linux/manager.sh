#!/bin/bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 ]] || { echo "Eseguire con sudo." >&2; exit 1; }
umask 077
cfg=/etc/abt-sim
addr=/run/abt-address/ip
sock=/run/abt-sim/helper.sock
die(){ echo "$*" >&2; exit 1; }

setup(){
    local dev ip name n
    dev=$(ip -4 route show default | awk '/^default/{for(i=1;i<NF;i++) if($i=="dev"){print $(i+1);exit}}')
    [[ -n $dev && $dev != br-abt ]] || die "Interfaccia di gestione non trovata."
    ip=$(ip -4 -o addr show dev "$dev" scope global | awk 'NR==1 {sub("/.*","",$4); print $4}')
    [[ -n $ip ]] || die "IPv4 di gestione assente."
    install -d -m 0755 /run/abt-address
    echo "$ip" > "$addr"
    chmod 644 "$addr"
    if [[ ! -s $cfg/key.pem || ! -s $cfg/cert.pem ]] ||
        ! openssl x509 -in "$cfg/cert.pem" -checkend 604800 -noout >/dev/null ||
        ! openssl x509 -in "$cfg/cert.pem" -checkip "$ip" -noout | grep -q 'does match'; then
        openssl req -x509 -newkey rsa:3072 -nodes -days 365 -subj '/CN=ABT Simulation Manager' \
            -addext "subjectAltName=IP:$ip" -addext "basicConstraints=critical,CA:FALSE" \
            -keyout "$cfg/key.pem.new" -out "$cfg/cert.pem.new" 2>/dev/null
        for name in key.pem cert.pem; do
            chown root:abt-sim "$cfg/$name.new"
            chmod 640 "$cfg/$name.new"
            mv -f "$cfg/$name.new" "$cfg/$name"
        done
    fi
    [[ -c /dev/net/tun ]] || die "Dispositivo TUN/TAP assente."
    if [[ ! -d /sys/class/net/br-abt ]]; then
        ip link add br-abt type bridge
        ip link set br-abt alias abt-sim
    fi
    [[ -d /sys/class/net/br-abt/bridge && $(cat /sys/class/net/br-abt/ifalias) == abt-sim ]] ||
        die "br-abt appartiene a un altro servizio."
    for name in /sys/class/net/br-abt/brif/*; do
        [[ ! -e $name ]] && continue
        [[ $name =~ /ABTSimTAP(0[1-9]|1[0-9]|2[0-5])$ && $(cat "/sys/class/net/${name##*/}/ifalias") == abt-sim ]] ||
            die "Il bridge di simulazione contiene una porta esterna."
    done
    for n in $(seq -w 1 25); do
        name=ABTSimTAP$n
        if [[ ! -d /sys/class/net/$name ]]; then
            ip tuntap add dev "$name" mode tap user abt-sim
            ip link set "$name" alias abt-sim
        fi
        [[ $(cat "/sys/class/net/$name/ifalias") == abt-sim &&
           $(cat "/sys/class/net/$name/owner") == "$(id -u abt-sim)" ]] ||
            die "$name già in uso da un altro servizio."
        if [[ -e /sys/class/net/$name/master ]]; then
            [[ -e /sys/class/net/br-abt/brif/$name ]] || die "$name collegata a un altro bridge."
        else
            ip link set "$name" master br-abt
        fi
        ip link set "$name" up
    done
    ip link set br-abt up
}

prepare(){
    if systemctl is-active --quiet abt-helper.service; then
        curl -q -fsS --noproxy '*' --max-time 120 --unix-socket "$sock" -H 'Content-Type: application/json' \
            -d '{"op":"prepareUpdate"}' http://localhost/api | grep -q '"ok":true' ||
            die "Helper occupato. Fermare le AS e verificare lo stato del servizio."
    fi
}

change_password()(
    local first again tmp
    exec 9>/run/abt-install.lock
    flock -n 9 || die "Installazione in corso."
    IFS= read -rs -p "Nuova password della GUI: " first
    echo
    [[ $first =~ [^[:space:]] && ! $first =~ [[:cntrl:]] ]] || die "Password non valida."
    IFS= read -rs -p "Ripeti la password: " again
    echo
    [[ $first == "$again" ]] || die "Le password non coincidono."
    tmp=$(mktemp "$cfg/.password.XXXXXXXX")
    trap 'rm -f -- "$tmp"' EXIT
    printf '%s\n' "$first" > "$tmp"
    chown root:abt-sim "$tmp"
    chmod 640 "$tmp"
    mv -fT "$tmp" "$cfg/password"
    systemctl restart abt-gui.service
    echo "Password aggiornata. Accedi di nuovo alla GUI."
)

case "${1:-}" in
    setup) setup ;;
    passwd) change_password ;;
    access)
        echo "GUI https://$(cat "$addr"):47891/"
        printf 'Utente %s\nPassword %s\n' "$(cat "$cfg/username")" "$(cat "$cfg/password")"
        openssl x509 -in "$cfg/cert.pem" -noout -fingerprint -sha256
        ;;
    pair|unpair)
        exec 9>/run/abt-install.lock
        flock -n 9 || die "Installazione in corso."
        if [[ $1 == pair ]]; then
            [[ ${2:-} =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || die "Specificare l’IPv4 del PC della GUI."
            ip -4 route get "$2" | grep -q "^$2 dev " || die "Selezionare un altro PC sulla stessa rete."
        fi
        prepare
        trap 'systemctl restart abt-helper.service' EXIT
        # La sostituzione o revoca dell'abbinamento invalida l'ultima copia.
        rm -f -- /var/lib/abt-sim/remote-project.json
        openssl rand -hex 32 | tr 'a-f' 'A-F' > "$cfg/pair-token"
        chown root:abt-sim "$cfg/pair-token"
        chmod 640 "$cfg/pair-token"
        if [[ $1 == pair ]]; then
            echo "$2" > "$cfg/client"
            chown root:abt-sim "$cfg/client"
            chmod 640 "$cfg/client"
            pin=$(openssl x509 -in "$cfg/cert.pem" -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :)
            echo "Helper $(cat "$addr") porta 47890"
            echo "Codice $2/$pin.$(cat "$cfg/pair-token")"
        else
            rm -f -- "$cfg/client"
        fi
        ;;
    *) echo "Uso: abt-manager access | passwd | pair IP_CLIENT | unpair"; exit 2 ;;
esac
