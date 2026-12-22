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
    local dev ip name bridge=br-abt gateway
    dev=$(ip -4 route show default | awk '/^default/{for(i=1;i<NF;i++) if($i=="dev"){print $(i+1);exit}}')
    [[ -n $dev && $dev != br-abt ]] || die "Interfaccia di gestione non trovata."
    # Su un bridge con più reti il primo IPv4 può essere quello delle AS.
    # Usare la sorgente della rotta di gestione, anche dopo un rinnovo DHCP.
    gateway=$(ip -4 route show default dev "$dev" | awk 'NR==1 && $2=="via"{print $3}')
    ip=
    if [[ -n $gateway ]]; then
        ip=$(ip -4 route get "$gateway" oif "$dev" | awk 'NR==1{for(i=1;i<NF;i++) if($i=="src"){print $(i+1);exit}}')
    fi
    if [[ -z $ip ]]; then
        ip=$(ip -4 -o addr show dev "$dev" scope global | awk 'NR==1 {sub("/.*","",$4); print $4}')
    fi
    [[ -n $ip ]] || die "IPv4 di gestione assente."
    install -d -m 0755 /run/abt-address
    if [[ -e $cfg/shared-bridge ]]; then
        bridge=$(cat "$cfg/shared-bridge")
        [[ $bridge =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,14}$ && $bridge == "$dev" &&
           -d /sys/class/net/$bridge/bridge && ! -e /sys/class/net/$bridge/master ]] ||
            die "Il bridge condiviso deve essere il bridge di gestione attivo."
        install -m 0644 "$cfg/shared-bridge" /run/abt-address/shared-bridge
    else
        rm -f -- /run/abt-address/shared-bridge
    fi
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
    if [[ $bridge == br-abt ]]; then
        if [[ ! -d /sys/class/net/br-abt ]]; then
            ip link add br-abt type bridge
            ip link set br-abt alias abt-sim
        fi
        [[ -d /sys/class/net/br-abt/bridge && $(cat /sys/class/net/br-abt/ifalias) == abt-sim ]] ||
            die "br-abt appartiene a un altro servizio."
        for name in /sys/class/net/br-abt/brif/*; do
            [[ ! -e $name ]] && continue
            [[ $name =~ /ABTSimTAP(0[1-9]|[1-9][0-9]{1,3})$ && $(cat "/sys/class/net/${name##*/}/ifalias") == abt-sim ]] ||
                die "Il bridge di simulazione contiene una porta esterna."
        done
        ip link set br-abt up
    fi
    # abt-bridge ripristina le sole TAP registrate dopo aver letto il profilo.
}

# Trigger di systemd senza payload. I numeri delle socket aggiuntive si
# ricavano soltanto da TAP reali o dalla directory delle socket di PID 1.
# Le prime 25 restano supportate anche durante gli aggiornamenti a caldo.
sync_vm(){
    local dir n uid socket
    local pending=()
    rm -f -- /run/abt-bridge/sync-vm
    uid=$(id -u abt-sim)
    [[ $uid != 0 && $(stat -c '%u:%g:%a' /run/abt-vm) == 0:0:755 && ! -L /run/abt-vm ]] ||
        die "Directory dei canali VM non valida."
    for dir in /sys/class/net/ABTSimTAP*; do
        [[ $dir =~ /ABTSimTAP(2[6-9]|[3-9][0-9]|[1-9][0-9]{2,3})$ ]] || continue
        n=${BASH_REMATCH[1]}
        [[ -S /run/abt-vm/$n.sock ]] && continue
        [[ -e $dir/tun_flags && -e $dir/master && $(<"$dir/ifalias") == abt-sim &&
           $(<"$dir/owner") == "$uid" ]] || continue
        (( $(<"$dir/tun_flags") & 2 )) || continue
        pending+=("abt-vm@$n.socket")
    done
    if ((${#pending[@]})); then systemctl start "${pending[@]}"; fi
    for socket in /run/abt-vm/*.sock; do
        [[ -S $socket && $socket =~ /(2[6-9]|[3-9][0-9]|[1-9][0-9]{2,3})\.sock$ ]] || continue
        n=${BASH_REMATCH[1]}
        [[ ! -e /sys/class/net/ABTSimTAP$n ]] || continue
        # Mai fermare il controllore. Una socket appena utilizzata può
        # rimanere inattiva fino alla prossima sincronizzazione.
        [[ $(systemctl show -p ActiveState --value "abt-vm@$n.service") == inactive &&
           ! -e /sys/class/net/ABTSimTAP$n ]] || continue
        systemctl stop "abt-vm@$n.socket"
    done
}

# Il canale di amministrazione è la stessa socket privata usata dalla GUI.
api(){
    curl -q --noproxy '*' -fsS --max-time 30 --unix-socket "$sock" \
        -H 'Content-Type: application/json' --data-binary @- http://localhost/api
}
revision(){
    sed -n 's/.*"revision":"\([0-9a-f]\{32\}\)".*/\1/p'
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
    # La reimpostazione tramite console ripristina anche il nome utente originario.
    rm -f -- /var/lib/abt-sim/gui-access.json
    systemctl restart abt-gui.service
    echo "Password aggiornata. Accedi di nuovo alla GUI."
)

case "${1:-}" in
    setup) setup ;;
    sync-vm) sync_vm ;;
    passwd) change_password ;;
    access)
        echo "GUI https://$(cat "$addr"):47891/"
        if [[ -e /var/lib/abt-sim/gui-access.json ]]; then
            echo "Credenziali personalizzate dalla GUI. Recupero con sudo abt-manager passwd."
        else
            printf 'Utente %s\nPassword %s\n' "$(cat "$cfg/username")" "$(cat "$cfg/password")"
        fi
        openssl x509 -in "$cfg/cert.pem" -noout -fingerprint -sha256
        ;;
    pair|unpair)
        exec 9>/run/abt-install.lock
        flock -n 9 || die "Installazione in corso."
        if [[ $1 == pair ]]; then
            [[ ${2:-} =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || die "Specificare l’IPv4 del PC della GUI."
            ip -4 route get "$2" | grep -q "^$2 dev " || die "Selezionare un altro PC sulla stessa rete."
        fi
        rev=$(printf '{"op":"accessInfo"}' | api | revision)
        [[ -n $rev ]] || die "Impostazioni dell’Helper non disponibili."
        if [[ $1 == pair ]]; then
            host=$(cat "$addr")
            rev=$(printf '{"op":"accessSet","mode":"enabled","deviceId":"%s","number":47890,"value":"%s","revision":"%s","force":true}' \
                "$host" "$2" "$rev" | api | revision)
            [[ -n $rev ]] || die "Abbinamento non riuscito."
            code=$(printf '{"op":"accessCode","revision":"%s"}' "$rev" | api | sed -n 's/.*"code":"\([^"]*\)".*/\1/p')
            [[ -n $code ]] || die "Codice non disponibile."
            printf 'Helper %s porta 47890\nCodice %s\n' "$host" "$code"
        else
            printf '{"op":"accessSet","mode":"disabled","revision":"%s"}' "$rev" | api | grep -q '"ok":true' ||
                die "Revoca non riuscita."
        fi
        ;;
    *) echo "Uso: abt-manager access | passwd | pair IP_CLIENT | unpair"; exit 2 ;;
esac
