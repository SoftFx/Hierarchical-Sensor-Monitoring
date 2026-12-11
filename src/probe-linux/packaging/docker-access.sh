#!/bin/sh
# Grant or revoke a unit's access to the Docker Engine API socket: the probe's (#1416) or, for
# container logs, the Vector the probe runs (hsm-vector.service, #2040).
#
# The socket (/var/run/docker.sock, srw-rw---- root:docker) is root-equivalent: anyone who can
# write to it can start a privileged container. The probe only ever issues four read-only GETs
# (initiative docs/initiatives/linux-docker-probe.md §4.3), and Vector's docker_logs source only
# reads container logs (the helper refuses docker_host and tls in the configuration it generates),
# but that restriction is by construction and review, not by the kernel — so access is granted
# only where a docker group exists, and only to these units.
#
# Why a drop-in and not SupplementaryGroups= in the unit itself: systemd refuses to start a unit
# whose supplementary group does not exist, so hardcoding it would break the unit on every host
# without Docker. This script writes the drop-in only when `getent group docker` succeeds.
#
# Installed as /usr/lib/hsm-linux-probe/docker-access.sh and called by the package's postinst
# (`install`: for the probe on a fresh install and on the upgrade from before 0.3.0 only, so an
# operator's removal sticks; for Vector on a fresh install and on the upgrade from before 0.16.0
# only, and only where the probe's drop-in is there, i.e. where the operator left the agent Docker
# access); postrm deletes the same drop-ins itself on remove/purge (this script is gone by then),
# and `remove` is here for an operator taking the socket away by hand. After installing Docker on a
# host that already has the probe, run it by hand:
#   sudo /usr/lib/hsm-linux-probe/docker-access.sh install && sudo systemctl restart hsm-linux-probe
#   sudo /usr/lib/hsm-linux-probe/docker-access.sh install hsm-vector && sudo systemctl restart hsm-vector
#
# For Vector the group is only half of it: its unit sees the socket at all only where the product
# logs policy (/etc/hsm-linux-probe/logs-policy.json) names container prefixes in "containers"
# (hsm-vector.service.d/policy.conf, `hsm-linux-probe-logs --write-unit-drop-ins`).
#
# The caller reloads systemd; this script only writes or removes the file.
set -eu

UNIT="${2:-hsm-linux-probe}"
case "$UNIT" in
hsm-linux-probe)
    DROPIN_DIR="${HSM_PROBE_DROPIN_DIR:-/etc/systemd/system/hsm-linux-probe.service.d}"
    PURPOSE="the Docker source (#1416)"
    LOSS="the probe then logs one error and reports no Docker sensors"
    ;;
hsm-vector)
    DROPIN_DIR="${HSM_VECTOR_DROPIN_DIR:-/etc/systemd/system/hsm-vector.service.d}"
    PURPOSE="container logs (Vector's docker_logs source, #2040)"
    LOSS="Vector then ships no container logs"
    ;;
*)
    echo "usage: $0 install|remove [hsm-linux-probe|hsm-vector]" >&2
    exit 2
    ;;
esac
DROPIN="$DROPIN_DIR/docker.conf"

case "${1:-}" in
install)
    if getent group docker >/dev/null 2>&1; then
        mkdir -p "$DROPIN_DIR"
        tmp="$DROPIN.tmp.$$"
        cat >"$tmp" <<EOF
# Written by hsm-linux-probe's package (docker-access.sh) because this host has a docker group.
# Grants read access to the Docker Engine API socket for $PURPOSE.
# Remove this file (and daemon-reload) to take the socket away; $LOSS, everything else keeps
# working. Package upgrades do not re-create it;
# /usr/lib/hsm-linux-probe/docker-access.sh install $UNIT does.
[Service]
SupplementaryGroups=docker
EOF
        chmod 0644 "$tmp"
        mv -f "$tmp" "$DROPIN"
        echo "$UNIT: docker group found; Docker socket access granted via $DROPIN"
    else
        # A stale drop-in from a host that has since lost its docker group would stop the unit.
        rm -f "$DROPIN"
        rmdir "$DROPIN_DIR" 2>/dev/null || true
        echo "$UNIT: no docker group on this host; no Docker socket access"
    fi
    ;;
remove)
    rm -f "$DROPIN"
    rmdir "$DROPIN_DIR" 2>/dev/null || true
    ;;
*)
    echo "usage: $0 install|remove [hsm-linux-probe|hsm-vector]" >&2
    exit 2
    ;;
esac
