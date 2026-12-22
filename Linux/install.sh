#!/bin/bash
# ABT Simulation Manager — Linux x86_64 con systemd.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
version=0.1.19
digest=54bf22eb17c5c8332483718c39410a2cb7e221ceb22af5cc6e2a18ad24a25f22
package=ABTSimManager-linux-x64.tar.gz
url=https://github.com/Zer0one/ABT-Simulation-Manager/releases/download/linux-v$version/$package
app=/opt/abt-sim
cfg=/etc/abt-sim
state=/var/lib/abt-sim
tool=/usr/local/sbin/abt-manager
units=/etc/systemd/system
services=(abt-helper.service abt-gui.service)
network_units=(abt-vm-pool.path abt-bridge.service abt-observer.service abt-qemu.socket)
previous_network=()
templates=(abt-vm@.socket abt-vm@.service abt-vm-pool.service abt-qemu@.service)
sockets=(abt-vm@{01..25}.socket)
vm_dir=/run/abt-vm
switch=0
new_sockets=0
old=
die(){ echo "$*" >&2; exit 1; }

cleanup(){
    local err=$?
    trap - EXIT
    set +e
    if ((err && switch)); then
        echo "Installazione non riuscita. Ripristino dei servizi precedenti." >&2
        systemctl stop abt-gui abt-helper
        # Rimuovere solo le unità appena introdotte, senza toccare la rete
        # e i processi QEMU delle AS.
        for unit in "${network_units[@]}"; do
            [[ -f $units/$unit ]] || continue
            systemctl stop "$unit"
            if [[ ! -f $work/$unit ]]; then
                systemctl disable "$unit" >/dev/null 2>&1
                rm -f -- "$units/$unit"
            fi
        done
        if [[ ! -f $work/abt-vm-pool.service ]]; then
            systemctl stop abt-vm-pool.service 2>/dev/null
            rm -f -- "$units/abt-vm-pool.service"
        fi
        if [[ ! -f $work/abt-qemu@.service ]]; then
            rm -f -- "$units/abt-qemu@.service"
        fi
        # Solo la prima installazione o la migrazione da 0.1.3 possono
        # aver aggiunto le socket. Quelle già esistenti non vengono fermate.
        if ((new_sockets)); then
            if systemctl is-active --quiet abt-vm@{01..25}.service; then
                echo "VM attive durante la migrazione. Lascio i processi e le socket in esecuzione." >&2
            else
                systemctl disable --now "${sockets[@]}" >/dev/null 2>&1
                rm -f -- "$units"/abt-vm@.{socket,service}
            fi
        fi
        if [[ -n $old ]]; then
            ln -sfnT "$old" "$app/current"
            for unit in "${services[@]}" "${network_units[@]}" "${templates[@]}"; do
                [[ ! -f $work/$unit ]] || install -m 644 "$work/$unit" "$units/$unit"
            done
            systemctl daemon-reload
            if ((${#previous_network[@]})); then systemctl start "${previous_network[@]}"; fi
            systemctl start "${services[@]}"
        else
            systemctl disable abt-setup.service "${services[@]}" >/dev/null 2>&1
            systemctl stop abt-setup >/dev/null 2>&1
            for unit in "${services[@]}"; do rm -f -- "$units/$unit"; done
            rm -f -- "$units/abt-setup.service" "$app/current" "$tool"
            systemctl daemon-reload
        fi
    fi
    [[ $work != /var/tmp/abt-install.???????? ]] || rm -rf -- "$work"
    exit "$err"
}

dependencies(){
    local deps=() p icu archiver=p7zip-full
    if [[ -f /etc/debian_version ]] && command -v apt-get >/dev/null; then
        if [[ ${ID:-} == debian && ${VERSION_ID:-0} =~ ^[0-9]+$ && ${VERSION_ID:-0} -ge 13 ]]; then
            archiver=7zip
        fi
        for p in ca-certificates curl openssl iproute2 zlib1g libstdc++6; do
            if ! dpkg-query -W -f='${Status}' "$p" 2>/dev/null | grep -qx 'install ok installed'; then
                deps+=("$p")
            fi
        done
        [[ -x /usr/bin/7z ]] || deps+=("$archiver")
        if (("${#deps[@]}")) || ! ldconfig -p | grep -E 'libicuuc\.so\.[0-9]+ .*x86-64' >/dev/null; then
            export DEBIAN_FRONTEND=noninteractive
            apt-get update -q </dev/null
            if ! ldconfig -p | grep -E 'libicuuc\.so\.[0-9]+ .*x86-64' >/dev/null; then
                icu=$(apt-cache pkgnames libicu | grep -E '^libicu[0-9]+$' | sort -V | tail -1)
                [[ -n $icu ]] || die "Librerie ICU non disponibili."
                deps+=("$icu")
            fi
            apt-get install -qy --no-install-recommends "${deps[@]}" </dev/null
        fi
    fi
    for p in curl openssl ip bridge tar sha256sum runuser useradd seq /usr/bin/7z; do
        command -v "$p" >/dev/null || die "Prerequisito mancante: $p"
    done
    [[ -c /dev/net/tun ]] || die "Abilitare TUN/TAP sulla macchina Linux."
}

create_setup_unit(){
    cat > "$units/abt-setup.service" <<'SETUP'
[Unit]
Description=ABT Simulation Manager - bridge e TAP
Wants=network-online.target
After=network-online.target
Before=abt-helper.service abt-gui.service

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/abt-manager setup
RemainAfterExit=yes

[Install]
WantedBy=multi-user.target
SETUP
    chmod 644 "$units/abt-setup.service"
}

create_network_units(){
    # La gestione dei pacchetti parte solo su richiesta dell'account abt-sim.
    # Installare il Manager non richiede né installa QEMU.
    cat > "$units/abt-qemu.socket" <<'SOCKET'
[Unit]
Description=ABT Simulation Manager - canale pacchetti QEMU

[Socket]
ListenStream=/run/abt-qemu.sock
Accept=yes
SocketUser=abt-sim
SocketGroup=abt-sim
SocketMode=0600
RemoveOnStop=yes

[Install]
WantedBy=sockets.target
SOCKET
    cat > "$units/abt-qemu@.service" <<UNIT
[Unit]
Description=ABT Simulation Manager - pacchetti QEMU

[Service]
Type=oneshot
User=root
Group=root
ExecStart=$app/current/qemu-packages.sh
StandardInput=socket
StandardOutput=socket
StandardError=journal
TimeoutStartSec=420
UMask=0022
UNIT
    chmod 644 "$units/abt-qemu.socket" "$units/abt-qemu@.service"
    cat > "$units/abt-vm-pool.path" <<'PATHUNIT'
[Unit]
Description=ABT Simulation Manager - richiesta canali VM

[Path]
PathExists=/run/abt-bridge/sync-vm
Unit=abt-vm-pool.service

[Install]
WantedBy=multi-user.target
PATHUNIT
    cat > "$units/abt-vm-pool.service" <<'SYNCUNIT'
[Unit]
Description=ABT Simulation Manager - canali VM aggiuntivi
StartLimitIntervalSec=5
StartLimitBurst=40

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/abt-manager sync-vm
TimeoutStartSec=15
CapabilityBoundingSet=CAP_DAC_OVERRIDE
RestrictAddressFamilies=AF_UNIX
IPAddressDeny=any
NoNewPrivileges=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectHome=yes
ProtectSystem=strict
ReadWritePaths=/run/abt-bridge
ProtectControlGroups=yes
ProtectKernelTunables=yes
InaccessiblePaths=/etc/abt-sim /var/lib/abt-sim -/run/credentials -/run/abt-sim
SYNCUNIT
    chmod 644 "$units"/abt-vm-pool.{path,service}
    # Solo questi due processi ricevono capability di rete. Il gestore del
    # bridge lavora su netlink e restituisce lo stato sulla socket locale.
    cat > "$units/abt-bridge.service" <<UNIT
[Unit]
Description=ABT Simulation Manager - collegamento delle TAP
Requires=abt-setup.service
Wants=abt-vm-pool.path
After=abt-setup.service abt-vm-pool.path
Before=abt-helper.service

[Service]
User=abt-bridge
Group=abt-sim
WorkingDirectory=$app/current
Environment=PATH=/usr/sbin:/usr/bin:/sbin:/bin
ExecStart=$app/current/abt-sim bridge
ExecStartPost=/bin/sh -ec 'until test -S /run/abt-bridge/control.sock; do sleep 0.1; done'
TimeoutStartSec=45
Restart=on-failure
RestartSec=4
RuntimeDirectory=abt-bridge
RuntimeDirectoryMode=0750
StateDirectory=abt-bridge
StateDirectoryMode=0700
UMask=0007
LimitCORE=0
CapabilityBoundingSet=CAP_NET_ADMIN
AmbientCapabilities=CAP_NET_ADMIN
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6 AF_NETLINK
IPAddressDeny=any
NoNewPrivileges=yes
PrivateTmp=yes
ProtectHome=yes
ProtectSystem=strict
ProtectControlGroups=yes
ProtectKernelTunables=yes
InaccessiblePaths=$cfg $state -/run/credentials -/run/abt-sim
ReadOnlyPaths=-/run/abt-vm

[Install]
WantedBy=multi-user.target
UNIT

    # stations.json viene sostituito per rename. Montare in sola lettura
    # la directory e nascondere le credenziali, i dischi e le importazioni.
    cat > "$units/abt-observer.service" <<UNIT
[Unit]
Description=ABT Simulation Manager - osservazione della rete delle AS
Requires=abt-setup.service
After=abt-setup.service abt-bridge.service
Before=abt-helper.service

[Service]
User=abt-sim
Group=abt-sim
WorkingDirectory=$app/current
ExecStart=$app/current/abt-sim observe
Restart=on-failure
RestartSec=4
RuntimeDirectory=abt-observer
RuntimeDirectoryMode=0700
RuntimeDirectoryPreserve=yes
UMask=0077
LimitCORE=0
CapabilityBoundingSet=CAP_NET_RAW
AmbientCapabilities=CAP_NET_RAW
RestrictAddressFamilies=AF_PACKET AF_INET AF_INET6 AF_NETLINK AF_UNIX
NoNewPrivileges=yes
PrivateTmp=yes
ProtectHome=yes
ProtectSystem=strict
ProtectControlGroups=yes
ProtectKernelTunables=yes
ReadOnlyPaths=$state
InaccessiblePaths=$cfg -/run/credentials -/run/abt-sim -/run/abt-vm
InaccessiblePaths=-$state/Vault -$state/Disks -$state/Incoming
InaccessiblePaths=-$state/gui-access.json -$state/gui-helper.json -$state/helper-access.json

[Install]
WantedBy=multi-user.target
UNIT
    chmod 644 "$units"/abt-{bridge,observer}.service
}

create_units(){
    create_network_units
    # La directory è creata da PID 1 anche dopo un riavvio a freddo.
    # Nessuna RuntimeDirectory condivisa con abt-helper: arrestarlo non
    # deve rimuovere i canali dei processi che controllano QEMU.
    cat > "$units/abt-vm@.socket" <<'SOCKET'
[Unit]
Description=ABT Simulation Manager - canale VM %i

[Socket]
ListenStream=/run/abt-vm/%i.sock
Accept=no
SocketUser=abt-sim
SocketGroup=abt-sim
SocketMode=0600
DirectoryMode=0755
RemoveOnStop=yes

[Install]
WantedBy=sockets.target
SOCKET
    cat > "$units/abt-vm@.service" <<UNIT
[Unit]
Description=ABT Simulation Manager - controllo VM %i

[Service]
User=abt-sim
Group=abt-sim
WorkingDirectory=$app/current
ExecStart=$app/current/abt-sim vm %i
KillMode=mixed
TimeoutStopSec=150
UMask=0077
LimitCORE=0
PrivateTmp=yes
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
ReadWritePaths=$state /srv/abt-sim
UNIT
    for part in helper gui; do
        local extra= after=
        if [[ $part == helper ]]; then
            extra=$'RuntimeDirectory=abt-sim\nRuntimeDirectoryMode=0700\nReadWritePaths=/srv/abt-sim\nLoadCredential=simulator-vault:/etc/abt-sim/simulator-vault.key'
            after="${network_units[*]} ${sockets[*]}"
        else
            after=abt-helper.service
        fi
        cat > "$units/abt-$part.service" <<UNIT
[Unit]
Description=ABT Simulation Manager - $part
Requires=abt-setup.service
After=abt-setup.service $after

[Service]
User=abt-sim
Group=abt-sim
WorkingDirectory=$app/current
ExecStart=$app/current/abt-sim $part
Restart=on-failure
RestartSec=4
KillMode=mixed
TimeoutStopSec=150
UMask=0077
LimitCORE=0
PrivateTmp=yes
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
ReadWritePaths=$state
$extra

[Install]
WantedBy=multi-user.target
UNIT
    done
    chmod 644 "$units"/abt-{gui,helper}.service "$units"/abt-vm@.{socket,service}
}

credentials(){
    local file
    for file in username password pair-token; do
        [[ ! -L $cfg/$file ]] || die "Configurazione non valida: $file"
        [[ ! -e $cfg/$file || ( -f $cfg/$file && -s $cfg/$file ) ]] ||
            die "Configurazione incompleta: $file"
    done
    if [[ ! -e $cfg/password ]]; then
        [[ -z $old && ! -e $cfg/username && ! -e $cfg/pair-token ]] ||
            die "Password GUI mancante. Ripristinare la configurazione prima di aggiornare."
        (umask 077; printf 'admin\n' > "$cfg/username"; printf 'admin\n' > "$cfg/password")
    elif [[ ! -e $cfg/username ]]; then
        # La versione 0.1.0 usava il nome fisso abt.
        [[ -z $old || $old == "$app/0.1.0-"* ]] || die "Utente GUI mancante."
        (umask 077; printf 'abt\n' > "$cfg/username")
    fi
    if [[ ! -e $cfg/pair-token ]]; then
        (umask 077; openssl rand -hex 32 | tr 'a-f' 'A-F' > "$cfg/pair-token")
    fi
    for file in username password pair-token; do
        chown root:abt-sim "$cfg/$file"
        chmod 640 "$cfg/$file"
    done
}

vault_key_valid(){
    [[ -f $1 && ! -L $1 && $(stat -c '%u:%g:%a:%s' "$1") == 0:0:600:32 ]]
}

vault_key()(
    local file=$cfg/simulator-vault.key tmp
    [[ ! -L $cfg ]] || die "Directory di configurazione non valida."
    if [[ -e $file || -L $file ]]; then
        vault_key_valid "$file" ||
            die "Chiave di protezione non valida. Sono richiesti un file di 32 byte, root:root e permessi 0600."
        exit 0
    fi
    [[ ! -L $state/Vault && ( ! -e $state/Vault || -d $state/Vault ) ]] ||
        die "Directory delle chiavi del simulatore non valida."
    shopt -s nullglob dotglob
    local saved=("$state"/Vault/*.json)
    ((${#saved[@]} == 0)) && [[ ! -e $state/helper-root.json && ! -L $state/helper-root.json ]] ||
        die "Chiave di protezione mancante. Ripristinare $file dal backup per leggere le chiavi già salvate."
    [[ ${1:-} != check ]] || exit 0

    # Il file completo diventa visibile in un solo passo. ln senza -f
    # impedisce di sostituire una chiave creata nel frattempo.
    umask 077
    tmp=$(mktemp "$cfg/.simulator-vault.key.XXXXXXXX")
    trap 'rm -f -- "$tmp"' EXIT
    openssl rand -out "$tmp" 32 || die "Generazione della chiave di protezione non riuscita."
    chown root:root "$tmp"
    chmod 600 "$tmp"
    vault_key_valid "$tmp" || die "Chiave di protezione incompleta."
    ln -T -- "$tmp" "$file" || die "Pubblicazione della chiave di protezione non riuscita."
)

socket_directory(){
    [[ -d $vm_dir && ! -L $vm_dir && $(stat -c '%u:%g:%a' "$vm_dir") == 0:0:755 ]]
}

sockets_ready(){
    local path
    socket_directory || return 1
    # is-active --quiet su più unità verifica soltanto che almeno una sia
    # attiva. Controllare tutte le istanze senza attivare i relativi servizi.
    [[ $(systemctl is-active "${sockets[@]}" | grep -cx active) == ${#sockets[@]} ]] || return 1
    [[ $(systemctl is-enabled "${sockets[@]}" | grep -cx enabled) == ${#sockets[@]} ]] || return 1
    for path in "$vm_dir"/{01..25}.sock; do
        [[ -S $path && ! -L $path && $(stat -c '%U:%G:%a' "$path") == abt-sim:abt-sim:600 ]] || return 1
    done
}

network_ready(){
    local socket=/run/abt-bridge/control.sock packages=/run/abt-qemu.sock
    systemctl is-active --quiet abt-qemu.socket &&
    systemctl is-enabled --quiet abt-qemu.socket &&
    [[ -S $packages && ! -L $packages && $(stat -c '%U:%G:%a' "$packages") == abt-sim:abt-sim:600 ]] &&
    systemctl is-active --quiet abt-vm-pool.path &&
    systemctl is-active --quiet abt-bridge.service &&
        systemctl is-active --quiet abt-observer.service &&
        [[ -S $socket && ! -L $socket && $(stat -c '%U:%G' "$socket") == abt-bridge:abt-sim ]] &&
        runuser -u abt-sim -- test -w "$socket"
}

healthy(){
    # Verifica i servizi locali anche se la GUI è collegata a un altro
    # Helper. Non occorre leggere la password attiva né pubblicare progetti.
    local result url="https://$(cat /run/abt-address/ip):47891"
    systemctl is-active --quiet abt-helper && systemctl is-active --quiet abt-gui || return 1
    network_ready || return 1
    sockets_ready || return 1
    result=$(curl -q --noproxy '*' -fsS --max-time 10 --unix-socket /run/abt-sim/helper.sock \
        -H 'Content-Type: application/json' -d '{"op":"health"}' http://localhost/api) || return 1
    [[ $result == *'"ok":true'* && $result == *"\"version\":\"$version\""* &&
       $result == *'"unreachable":0'* ]] || return 1
    [[ $(curl -q --noproxy '*' -sS --max-time 10 --cacert "$cfg/cert.pem" \
        -o /dev/null -w '%{http_code}' "$url/") == 401 ]]
}

finish(){
    echo "ABT Simulation Manager Linux $version pronto su https://$(cat /run/abt-address/ip):47891/"
    echo "Credenziali e impronta TLS con sudo abt-manager access"
    if [[ ! -e $state/gui-access.json && $(cat "$cfg/password") == admin ]]; then
        echo "Password GUI predefinita. Cambiala con sudo abt-manager passwd prima di usare una rete condivisa."
    fi
}

check_host(){
    [[ $(uname -s) == Linux && $(uname -m) == x86_64 ]] ||
        die "Questo pacchetto richiede Linux x86_64."
    getconf GNU_LIBC_VERSION >/dev/null 2>&1 || die "Questo pacchetto richiede glibc."
    ! command -v pveversion >/dev/null || die "Usare una VM o una macchina dedicata. Installazione sul nodo Proxmox esclusa."
    [[ -d /run/systemd/system ]] || die "È necessario systemd."
    local manager
    manager=$(systemctl show -p Version --value)
    [[ $manager =~ ^([0-9]+) ]] && (( BASH_REMATCH[1] >= 247 )) ||
        die "Per la chiave del simulatore serve systemd 247 o successivo con LoadCredential."
}

service_user(){
    local user=$1 home=$2
    if ! id "$user" &>/dev/null; then
        useradd --system --user-group --no-create-home --home-dir "$home" --shell /usr/sbin/nologin "$user"
    fi
    [[ $(getent passwd "$user" | cut -d: -f6-7) == "$home:/usr/sbin/nologin" &&
       $(id -u "$user") != 0 && $(id -g "$user") != 0 && $(id -gn "$user") == "$user" ]] ||
        die "Account di servizio $user già in uso."
}

check_directory(){
    local dir=$1 owner=$2
    [[ ! -L $dir && ( ! -e $dir || ( -d $dir && $(stat -c '%U:%G' "$dir") == "$owner" ) ) ]] ||
        die "Proprietario o percorso non valido per $dir."
}

main(){
    [[ $EUID == 0 ]] || die "Eseguire con sudo sulla macchina Linux."
    . /etc/os-release
    check_host
    umask 022
    exec 9>/run/abt-install.lock
    flock -n 9 || die "Installazione già in corso."
    exec 8>/run/abt-qemu-packages.lock
    flock -n 8 || die "Gestione dei pacchetti QEMU in corso. Riprovare al termine."
    local dest=$app/$version-${digest:0:12}
    vault_key check
    if [[ -L $app/current ]]; then
        old=$(readlink "$app/current")
        [[ $old == "$app/"* && -x $old/abt-sim ]] || die "Installazione precedente non riconosciuta."
        if [[ $old == "$dest" ]] && vault_key_valid "$cfg/simulator-vault.key" && healthy 2>/dev/null; then finish; return; fi
        [[ $(readlink "$tool") == "$app/current/manager.sh" ]] || die "Percorso abt-manager non riconosciuto."
        systemctl is-active --quiet abt-setup.service ||
            die "abt-setup non è attivo. Verificare la rete di simulazione prima di aggiornare."
    else
        for path in "$app/current" "$tool" "$units"/abt-{setup,gui,helper}.service; do
            [[ ! -e $path && ! -L $path ]] || die "Percorso già in uso: $path"
        done
    fi
    if [[ -e $vm_dir || -L $vm_dir ]]; then
        socket_directory || die "Directory $vm_dir non valida. Sono richiesti root:root e permessi 0755."
    fi
    if [[ ! -e $units/abt-vm@.socket && ! -e $units/abt-vm@.service ]]; then
        new_sockets=1
        for path in "$vm_dir"/{01..25}.sock; do
            [[ ! -e $path && ! -L $path ]] || die "Canale VM già in uso: $path"
        done
    elif [[ -z $old || ! -f $units/abt-vm@.socket || ! -f $units/abt-vm@.service ]]; then
        die "Unità abt-vm già in uso o incomplete."
    fi
    for unit in "${services[@]}" "${network_units[@]}" "${templates[@]}"; do
        [[ ! -L $units/$unit ]] || die "Collegamento inatteso: $units/$unit"
    done
    local marker lookup
    for unit in "${network_units[@]}" abt-vm-pool.service abt-qemu@.service; do
        lookup=$unit
        case "$unit" in
            abt-vm-pool.path) marker='PathExists=/run/abt-bridge/sync-vm' ;;
            abt-vm-pool.service) marker='ExecStart=/usr/local/sbin/abt-manager sync-vm' ;;
            abt-qemu.socket) marker='ListenStream=/run/abt-qemu.sock' ;;
            abt-qemu@.service) marker="ExecStart=$app/current/qemu-packages.sh"; lookup=abt-qemu@check.service ;;
            *) marker="ExecStart=$app/current/abt-sim " ;;
        esac
        if [[ -e $units/$unit ]]; then
            [[ -n $old && -f $units/$unit ]] && grep -Fq "$marker" "$units/$unit" ||
                die "Servizio già in uso: $unit"
            if [[ $unit != abt-vm-pool.service && $unit != abt-qemu@.service ]]; then previous_network+=("$unit"); fi
        elif [[ -n $(systemctl show -p FragmentPath --value "$lookup" 2>/dev/null || :) ]]; then
            die "Servizio già in uso: $unit"
        fi
    done
    if [[ -e /run/abt-qemu.sock || -L /run/abt-qemu.sock ]]; then
        [[ -f $units/abt-qemu.socket && -S /run/abt-qemu.sock && ! -L /run/abt-qemu.sock ]] &&
            systemctl is-active --quiet abt-qemu.socket || die "Canale già in uso: /run/abt-qemu.sock"
    fi
    work=$(mktemp -d /var/tmp/abt-install.XXXXXXXX)
    trap cleanup EXIT
    echo "Installazione di GUI e Helper Linux $version"
    dependencies
    curl -q --proto '=https' --proto-redir '=https' -fLsS --retry 3 "$url" -o "$work/$package"
    printf '%s  %s\n' "$digest" "$work/$package" | sha256sum -c -
    install -d -m 755 "$app"
    if [[ ! -e $dest ]]; then
        local stage
        stage=$(mktemp -d "$app/.new.XXXXXXXX")
        tar --no-same-owner --no-same-permissions -xzf "$work/$package" -C "$stage"
        chmod 755 "$stage" "$stage/abt-sim" "$stage/manager.sh" "$stage/qemu-packages.sh"
        mv -T "$stage" "$dest"
    fi
    service_user abt-sim "$state"
    service_user abt-bridge /var/lib/abt-bridge
    [[ $(id -u abt-bridge) != "$(id -u abt-sim)" && $(id -G abt-bridge) == "$(id -g abt-bridge)" ]] ||
        die "L’account abt-bridge deve essere dedicato al servizio di rete."
    check_directory /var/lib/abt-bridge abt-bridge:abt-sim
    check_directory /run/abt-bridge abt-bridge:abt-sim
    check_directory /run/abt-observer abt-sim:abt-sim
    check_directory "$state" abt-sim:abt-sim
    check_directory "$state/Vault" abt-sim:abt-sim
    check_directory /srv/abt-sim abt-sim:abt-sim
    [[ ! -L /srv ]] || die "Verificare il percorso /srv prima di installare."
    install -d -m 700 -o abt-sim -g abt-sim /srv/abt-sim
    install -d -m 700 -o abt-sim -g abt-sim "$state"
    install -d -m 700 -o abt-sim -g abt-sim "$state/Vault"
    install -d -m 750 -o root -g abt-sim "$cfg"
    credentials
    cd /
    [[ -f $dest/qemu-packages.sh && ! -L $dest/qemu-packages.sh && $(stat -c '%u:%a' "$dest/qemu-packages.sh") == 0:755 ]] ||
        die "Verificare il servizio di gestione dei pacchetti QEMU."
    for unit in "${services[@]}" "${network_units[@]}" "${templates[@]}"; do
        [[ ! -f $units/$unit ]] || cp "$units/$unit" "$work/"
    done
    if systemctl is-active --quiet abt-helper.service; then
        curl -q -fsS --noproxy '*' --max-time 120 --unix-socket /run/abt-sim/helper.sock \
            -H 'Content-Type: application/json' -d '{"op":"prepareUpdate","number":1}' http://localhost/api |
            grep -F '"ok":true' >/dev/null || {
                if ((new_sockets)); then
                    die "Aggiornamento bloccato. Fino alla versione 0.1.3 occorre fermare tutte le AS prima di aggiornare."
                fi
                die "Aggiornamento bloccato. Verificare l’Helper e la raggiungibilità di tutte le VM."
            }
    fi
    switch=1
    if [[ -n $old ]]; then systemctl stop abt-gui abt-helper; else create_setup_unit; fi
    if ((${#previous_network[@]})); then systemctl stop "${previous_network[@]}"; fi
    # Dopo l’arresto dell’Helper ricontrollare che non abbia salvato altre chiavi.
    vault_key
    ln -sfnT "$dest" "$app/current.next"
    mv -Tf "$app/current.next" "$app/current"
    ln -sfnT "$app/current/manager.sh" "$tool"
    create_units
    systemctl daemon-reload
    systemctl enable "${network_units[@]}" "${services[@]}"
    if [[ -z $old ]]; then systemctl enable --now abt-setup.service; fi
    systemctl enable --now "${sockets[@]}"
    sockets_ready || die "Verifica dei canali di base abt-vm fallita."
    systemctl start "${network_units[@]}"
    network_ready || die "Verificare abt-bridge, abt-observer, abt-qemu.socket e le relative socket."
    systemctl start abt-helper abt-gui
    for attempt in {1..60}; do
        if healthy 2>/dev/null; then
            switch=0
            finish
            return
        fi
        sleep 1
    done
    die "Controllo dei servizi fallito. Verificare journalctl -u abt-setup -u abt-bridge -u abt-observer -u abt-helper -u abt-gui."
}

main "$@"
