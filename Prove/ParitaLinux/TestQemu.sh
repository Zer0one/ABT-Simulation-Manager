#!/bin/bash
# sudo bash TestQemu.sh /opt/abt-sim/current/abt-sim
# Prova soltanto QEMU di sistema, con dati sintetici e rete isolata.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 && $# == 1 && -x $1 ]]
app=$(realpath "$1")
unshare --net --fork runuser -u abt-sim -- /bin/bash -s -- "$app" <<'SH'
set -euo pipefail
/usr/bin/qemu-system-arm --version
/usr/bin/qemu-img --version
/usr/bin/qemu-system-arm -machine help | grep -E '^virt-2\.8[[:space:]]' >/dev/null
/usr/bin/qemu-system-arm -cpu help | grep -E '^[[:space:]]*cortex-a15([[:space:]]|$)' >/dev/null
"$1" --self-test </dev/null
SH
