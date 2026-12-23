#!/bin/bash
# Servizio systemd su socket locale, una richiesta per processo.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C DEBIAN_FRONTEND=noninteractive
export APT_LISTCHANGES_FRONTEND=none NEEDRESTART_MODE=l
unset APT_CONFIG DPKG_ROOT DPKG_ADMINDIR
umask 022
cd /

# Il client riceve solo l'esito. In particolare apt e dpkg non ereditano la socket.
exec 3>&1 1>/dev/null
error="Verifica dei pacchetti non riuscita."
work=
finish(){
    local code=$?
    trap - EXIT
    set +e
    if [[ $work == /tmp/abt-qemu.?????????? ]]; then rm -f -- "$work/apt.log"; rmdir -- "$work"; fi
    if ((code==0)); then
        printf 'OK\n' >&3
    else
        printf 'ERROR %s\n' "$error" >&3
        printf 'QEMU APT - %s\n' "$error" >&2
    fi
}
trap finish EXIT
fail(){ error=$1; exit 1; }

# Non accettare opzioni aggiuntive, percorsi, nomi pacchetto o selettori APT.
# read senza -d '' eliminerebbe silenziosamente gli ottetti NUL.
request=
deadline=$((SECONDS+5))
while true; do
    left=$((deadline-SECONDS))
    ((left>0)) && IFS= read -r -n 1 -d '' -t "$left" ch || fail "Richiesta mancante o scaduta."
    [[ $ch == $'\n' ]] && break
    [[ -n $ch && ${#request} -lt 136 ]] || fail "Richiesta QEMU non valida."
    request+=$ch
done
exec </dev/null
[[ $request =~ ^(install|remove)' '(([0-9]+:)?[0-9][a-zA-Z0-9.+~-]*)$ ]] || fail "Richiesta QEMU non valida."
action=${BASH_REMATCH[1]}
version=${BASH_REMATCH[2]}
((${#version} <= 128)) && dpkg --validate-version "$version" 2>/dev/null || fail "Versione Debian non valida."
readonly action version
readonly arm=qemu-system-arm:amd64 utils=qemu-utils:amd64 common=qemu-system-common:amd64
((EUID==0)) || fail "Operazione riservata al servizio di sistema."
[[ -r /etc/debian_version && $(dpkg --print-architecture) == amd64 ]] &&
    grep -Eq '^ID=(debian|"debian"|'\''debian'\'')$' /etc/os-release ||
    fail "Gestione APT disponibile solo su Debian amd64."
if command -v pveversion >/dev/null || [[ -e /etc/pve || -L /etc/pve || -d /usr/share/pve-manager || $(uname -r) == *-pve ]]; then
    fail "Modifiche a QEMU escluse sul nodo Proxmox."
fi
exec 9>/run/abt-qemu-packages.lock
flock -n 9 || fail "È già in corso una modifica dei pacchetti QEMU."
work=$(mktemp -d /tmp/abt-qemu.XXXXXXXXXX)
readonly log=$work/apt.log

# Anche dopo un arresto anomalo dell'Helper una VM può essere ancora attiva.
# Verificare le unità dei controllori e il processo, senza leggere le righe comando.
idle(){
    local units path name
    timeout 6 systemctl is-active --quiet abt-helper.service || fail "Helper non attivo."
    units=$(timeout 6 systemctl list-units --plain --no-legend --no-pager \
        --state=active,activating,reloading,deactivating 'abt-vm@*.service') ||
        fail "Stato dei controllori VM non verificabile."
    [[ -z $units ]] || fail "Attendere l'arresto di tutte le AS prima di modificare QEMU."
    for path in /proc/[0-9]*/comm; do
        # /proc/PID/comm può limitare il nome a 15 caratteri.
        if [[ ${path%/comm}/exe -ef /usr/bin/qemu-system-arm ||
              ${path%/comm}/exe -ef /usr/bin/qemu-system-aarch64 ]] ||
            { IFS= read -r name 2>/dev/null <"$path" && [[ $name == qemu-system-arm || $name == qemu-system-aar* ]]; }; then
            fail "QEMU ARM è ancora in esecuzione."
        fi
    done
}

# Soltanto i pacchetti binari negli indici locali di APT. Non aggiornare le
# sorgenti e non trattare un record del solo stato dpkg come versione scaricabile.
available(){
    timeout 15 apt-cache madison "$1" 2>/dev/null | awk -F'|' -v pkg="${1%:amd64}" -v v="$version" '
        NF==3 && $3 ~ /[[:space:]]Packages[[:space:]]*$/ {
            gsub(/[[:space:]]/,"",$1); gsub(/[[:space:]]/,"",$2)
            if (($1==pkg || $1==pkg":amd64") && "v"$2=="v"v) found=1
        }
        END {exit !found}'
}

installed(){
    local state
    state=$(dpkg-query -W -f='${Status} ${Version}' "$1" 2>/dev/null) || {
        [[ $? == 1 ]] && return 0
        return 1
    }
    case "$state" in
        'install ok installed '*) printf '%s' "${state##* }" ;;
        'deinstall ok config-files '*|*' ok not-installed '*) ;;
        *) return 1 ;;
    esac
}

check_packages(){
    local held current
    held=$(timeout 15 apt-mark showhold 2>/dev/null) || fail "Impossibile verificare i pacchetti bloccati."
    if grep -Eq '^qemu-system-arm(:amd64)?$' <<<"$held"; then
        fail "Il pacchetto qemu-system-arm è bloccato in APT."
    fi
    current=$(installed "$arm") || fail "Stato di qemu-system-arm non valido."
    if [[ $action == remove ]]; then
        [[ $current == "$version" ]] || fail "La versione installata è cambiata. Aggiornare l'elenco."
        return
    fi
    [[ -z $current && ! -e /usr/bin/qemu-system-arm && ! -L /usr/bin/qemu-system-arm ]] ||
        fail "QEMU ARM già presente. Rimuovere prima la versione installata."
    if grep -Eq '^qemu-(utils|system-common)(:amd64)?$' <<<"$held"; then
        fail "Una dipendenza QEMU è bloccata in APT."
    fi
    installed "$utils" >/dev/null && installed "$common" >/dev/null ||
        fail "Verificare lo stato di qemu-utils e qemu-system-common."
}

# Registrare solo il riepilogo delle operazioni. Gli URI e la diagnostica
# grezza di apt possono contenere dati di autenticazione delle sorgenti.
transaction(){
    local seconds=$1 result=0
    shift
    timeout --signal=INT --kill-after=30 "$seconds" "$@" >"$log" 2>&1 3>&- 9>&- || result=$?
    awk '
        /^(Inst|Conf|Remv|Purg|Unpacking|Removing) / && $2 ~ /^[a-z0-9][a-z0-9.+:-]*$/ {print "APT", $1, $2}
        /^Setting up / && $3 ~ /^[a-z0-9][a-z0-9.+:-]*$/ {print "APT configured", $3}
        /^[0-9]+ upgraded, [0-9]+ newly installed,/ {print "APT upgraded", $1, "installed", $3, "removed", $6}
    ' "$log" >&2
    if ((result!=0)); then
        if ((result==124 || result==137)); then fail "Tempo scaduto. Verificare lo stato di APT."; fi
        if grep -Eqi 'could not get lock|unable to acquire|lock.*(held|locked)|another process' "$log"; then
            fail "APT o dpkg occupato. Riprovare più tardi."
        fi
        if grep -Eqi 'failed to fetch|unable to fetch|could not resolve|404 +not found' "$log"; then
            fail "Download non riuscito. Verificare rete e indici APT sul sistema."
        fi
        fail "Operazione rifiutata. Verificare dipendenze, blocchi e stato di APT."
    fi
}

idle
check_packages
apt=(apt-get -q -o DPkg::Lock::Timeout=8 -o Acquire::Retries=1 -o Acquire::https::Timeout=20
     -o Acquire::http::Timeout=20 -o APT::Get::AutomaticRemove=false -o APT::Get::Purge=false
     -o APT::Get::allow-Downgrades=false -o APT::Get::allow-change-held-packages=false
     -o APT::Get::AllowUnauthenticated=false -o APT::Get::force-yes=false)
if [[ $action == install ]]; then
    available "$arm" && available "$utils" && available "$common" ||
        fail "Versione non disponibile per tutti i pacchetti QEMU negli indici APT locali."
    install=(--no-install-recommends --no-remove install "$arm=$version" "$utils=$version" "$common=$version")
    transaction 25 "${apt[@]}" --simulate "${install[@]}"
    if grep -Eq '^(Remv|Purg) ' "$log"; then
        fail "La transazione richiederebbe rimozioni."
    fi
    # Dopo la rimozione dell'emulatore possono restare componenti condivisi
    # più recenti. Solo questi due possono tornare alla versione scelta.
    flags=()
    if grep -q '^The following packages will be DOWNGRADED:' "$log"; then
        awk -v v="$version" '
            /^Inst / && $3 ~ /^\[/ {
                if ($2 !~ /^qemu-(system-common|utils)(:amd64)?$/ || $4!="("v) bad=1
                n++
            }
            END {exit (bad || !n)}
        ' "$log" || fail "Il cambio di versione coinvolgerebbe altri pacchetti installati."
        flags+=(--allow-downgrades)
    fi
    check_packages
    idle
    transaction 240 "${apt[@]}" --yes "${flags[@]}" "${install[@]}"
    [[ $(installed "$arm") == "$version" && $(installed "$utils") == "$version" && $(installed "$common") == "$version" ]] ||
        fail "Installazione non confermata da dpkg."
else
    transaction 25 "${apt[@]}" --simulate remove "$arm"
    awk -v v="$version" '
        /^(Inst|Purg|Conf) / {bad=1}
        /^Remv / {n++; if (($2!="qemu-system-arm" && $2!="qemu-system-arm:amd64") || $3!="["v"]") bad=1}
        END {exit (bad || n!=1)}
    ' "$log" || fail "La rimozione coinvolgerebbe altri pacchetti o una versione diversa."
    check_packages
    idle
    # Fallisce se un altro pacchetto ne dipende, anche se il piano nel frattempo
    # è cambiato. Nessuna risoluzione automatica, purge o rimozione di qemu-utils.
    transaction 120 dpkg --remove "$arm"
    after=$(installed "$arm") || fail "Stato finale di qemu-system-arm non verificabile."
    [[ -z $after ]] || fail "Rimozione di qemu-system-arm non confermata."
fi
