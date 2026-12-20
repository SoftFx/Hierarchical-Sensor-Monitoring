#!/usr/bin/env bash
# Install smoke for a built hsm-linux-probe .deb, run as root inside a CLEAN debian:13 container
# (nothing of the build environment in it), so apt has to resolve the package's Depends from the
# Debian archive exactly as on a real host:
#
#   docker run --rm -v <repo>:/src -w /src/src/probe-linux debian:13 \
#       bash packaging/smoke-deb.sh dist/hsm-linux-probe_<version>_amd64.deb [<probe-version>]
#
# (from Git Bash on Windows prefix it with MSYS_NO_PATHCONV=1.) Used by the probe CI lane and the
# probe-v* release lane (.github/workflows/probe-linux.yml, probe-release.yml).
#
# It checks what a container can prove without systemd as PID 1: the package metadata and layout,
# that apt installs it on debian:13, that the binary runs and reports <probe-version> (default: the
# package version up to a '~' suffix), that postinst created the service user and seeded the config,
# that the probe keeps running against an unreachable server and stops cleanly on SIGTERM, that a
# reinstall leaves an edited config alone with no dpkg prompt, and that purge removes what the
# package owns. For the bundled Vector (#2040): that it is the version pinned in
# src/vector/vector.pin, has the components the standard host configuration uses and accepts a
# configuration of that shape, that its licences ship, that its unit is valid and installed
# disabled, that remove drops its configuration and the log store's login but keeps its read
# positions, and that purge leaves nothing of it. The units themselves (hardening, LoadCredential,
# StateDirectory) need systemd as PID 1, so a real host: see the runbook (src/probe-linux/RUNBOOK.md).
set -euo pipefail

DEB="${1:-}"
if [[ -z "$DEB" || ! -f "$DEB" ]]; then
    echo "usage: $0 <path to hsm-linux-probe_*.deb> [<expected probe version>]" >&2
    exit 2
fi
DEB="$(cd "$(dirname "$DEB")" && pwd)/$(basename "$DEB")"

fail() {
    echo "SMOKE FAILED: $*" >&2
    exit 1
}

export DEBIAN_FRONTEND=noninteractive

echo "==> package metadata"
dpkg-deb --info "$DEB"
[[ "$(dpkg-deb -f "$DEB" Package)" == "hsm-linux-probe" ]] || fail "Package is not hsm-linux-probe"
PKG_VERSION="$(dpkg-deb -f "$DEB" Version)"
EXPECTED="${2:-${PKG_VERSION%%~*}}"
[[ "$(basename "$DEB")" == "hsm-linux-probe_${PKG_VERSION}_$(dpkg-deb -f "$DEB" Architecture).deb" ]] ||
    fail "file name $(basename "$DEB") does not match the control fields"

echo "==> package contents"
CONTENTS="$(dpkg-deb --contents "$DEB")"
echo "$CONTENTS"
for path in ./usr/bin/hsm-linux-probe ./lib/systemd/system/hsm-linux-probe.service \
    ./usr/share/hsm-linux-probe/logs-policy.example.json \
    ./usr/bin/hsm-linux-probe-io ./lib/systemd/system/hsm-linux-probe-io.service \
    ./usr/bin/hsm-linux-probe-logs ./lib/systemd/system/hsm-linux-probe-logs.service \
    ./usr/share/hsm-linux-probe/config.example.json ./usr/lib/hsm-linux-probe/docker-access.sh \
    ./usr/lib/tmpfiles.d/hsm-linux-probe.conf ./usr/share/doc/hsm-linux-probe/copyright \
    ./etc/hsm-linux-probe/ ./usr/lib/hsm-linux-probe/vector/vector ./lib/systemd/system/hsm-vector.service     ./lib/systemd/system/hsm-vector-view.service ./lib/systemd/system/hsm-linux-probe-logs-view.service \
    ./usr/share/doc/hsm-linux-probe/vector/LICENSE ./usr/share/doc/hsm-linux-probe/vector/NOTICE \
    ./usr/share/doc/hsm-linux-probe/vector/LICENSE-3rdparty.csv \
    ./usr/share/doc/hsm-linux-probe/vector/licenses/MPL-2.0; do
    grep -qF " $path" <<<"$CONTENTS" || fail "the package does not ship $path"
done
# The operator's config is not a conffile (0.3.1, #1484): nothing may ship under /etc but the
# directory itself, and the control archive must carry no conffiles list.
if grep -E ' \./etc/hsm-linux-probe/.+' <<<"$CONTENTS"; then
    fail "the package ships a file under /etc/hsm-linux-probe (the config must not be a conffile)"
fi
CONTROL="$(mktemp -d)"
dpkg-deb --control "$DEB" "$CONTROL"
[[ ! -e "$CONTROL/conffiles" ]] || fail "the package declares conffiles: $(cat "$CONTROL/conffiles")"

echo "==> apt install (Depends resolved from the debian:13 archive)"
apt-get update -qq
apt-get install -y -qq "$DEB" >/dev/null

echo "==> installed binary"
ldd /usr/bin/hsm-linux-probe
if ldd /usr/bin/hsm-linux-probe | grep -q 'not found'; then
    fail "the installed binary has an unresolved shared library"
fi
VERSION_LINE="$(hsm-linux-probe --version)"
echo "$VERSION_LINE"
[[ "$VERSION_LINE" == "hsm-linux-probe $EXPECTED "* ]] ||
    fail "--version says '$VERSION_LINE', expected probe version $EXPECTED"

echo "==> the top disk I/O helper (#1547): root, as its unit runs it"
if ldd /usr/bin/hsm-linux-probe-io | grep -q 'not found'; then
    fail "the installed helper has an unresolved shared library"
fi
HELPER_LINE="$(hsm-linux-probe-io --version)"
[[ "$HELPER_LINE" == "hsm-linux-probe-io $EXPECTED" ]] ||
    fail "hsm-linux-probe-io --version says '$HELPER_LINE', expected $EXPECTED"
HELPER="$(mktemp -d)"
printf '{ "topDiskIo": { "enabled": false } }\n' >"$HELPER/off.json"
hsm-linux-probe-io --config "$HELPER/off.json" --output "$HELPER/snapshot" --once 2>"$HELPER/off.log" ||
    fail "the helper failed with topDiskIo off: $(cat "$HELPER/off.log")"
grep -q "not enabled" "$HELPER/off.log" || fail "the helper did not say it has nothing to do"
[[ ! -e "$HELPER/snapshot" ]] || fail "the helper wrote a snapshot with topDiskIo off"
printf '{ "topDiskIo": { "enabled": true, "periodMs": 60000 } }\n' >"$HELPER/on.json"
hsm-linux-probe-io --config "$HELPER/on.json" --output "$HELPER/snapshot" --once 2>"$HELPER/on.log" ||
    fail "the helper failed: $(cat "$HELPER/on.log")"
head -1 "$HELPER/snapshot" | grep -qE '^hsm-linux-probe-io 2 seq=1 mono_ns=[0-9]+ wall_ms=[0-9]+ kind=(regular|final)$' ||
    fail "unexpected snapshot header: $(head -1 "$HELPER/snapshot")"
grep -qE '^1 [0-9]+ 0 0 [01] [0-9]+ [0-9]+ ([0-9]+|-) ([0-9]+|-) [0-9]+ ' "$HELPER/snapshot" ||
    fail "the snapshot has no readable line for pid 1: $(head -3 "$HELPER/snapshot")"
[[ ! -e "$HELPER/snapshot.tmp" ]] || fail "the helper left its temp file"

echo "==> the product logs helper (#2040): no host configuration yet"
if ldd /usr/bin/hsm-linux-probe-logs | grep -q 'not found'; then
    fail "the installed logs helper has an unresolved shared library"
fi
LOGS_LINE="$(hsm-linux-probe-logs --version)"
[[ "$LOGS_LINE" == "hsm-linux-probe-logs $EXPECTED" ]] ||
    fail "hsm-linux-probe-logs --version says '$LOGS_LINE', expected $EXPECTED"
LOGS="$(mktemp -d)"
hsm-linux-probe-logs --once --host-configuration "$LOGS/none.json" --status "$LOGS/status.json" \
    --state-dir "$LOGS/state" 2>"$LOGS/stderr.log" ||
    fail "the logs helper failed without a host configuration: $(cat "$LOGS/stderr.log")"
grep -qE '"format": *"hsm-linux-probe-logs-status"' "$LOGS/status.json" ||
    fail "the logs helper wrote no status: $(cat "$LOGS/status.json" 2>&1)"
grep -qE '"running": *false' "$LOGS/status.json" ||
    fail "the status says Vector runs without a configuration: $(cat "$LOGS/status.json")"
# Vector's metrics come over the helper's unix socket (root:hsm-vector 0660), not a TCP port, in
# the one folder of the helper's state Vector's unit binds besides config/ and data/.
[[ "$(stat -c '%U:%G %a' "$LOGS/state/shared")" == "root:hsm-vector 750" ]] ||
    fail "the shared folder is $(stat -c '%U:%G %a' "$LOGS/state/shared" 2>&1), expected root:hsm-vector 750"
[[ "$(stat -c '%F %U:%G %a' "$LOGS/state/shared/metrics.sock")" == "socket root:hsm-vector 660" ]] ||
    fail "the metrics socket is $(stat -c '%F %U:%G %a' "$LOGS/state/shared/metrics.sock" 2>&1), expected a socket root:hsm-vector 660"
# Drop-ins that match the policy are not reported (postinst wrote them).
if grep -q "does not match" "$LOGS/status.json"; then
    fail "the logs helper reports the packaged drop-ins as stale: $(cat "$LOGS/status.json")"
fi
# A policy anyone but root may write is not trusted: the helper then applies nothing.
install -m 0666 /etc/hsm-linux-probe/logs-policy.json "$LOGS/open-policy.json"
hsm-linux-probe-logs --once --policy "$LOGS/open-policy.json" --host-configuration "$LOGS/none.json" \
    --status "$LOGS/status.json" --state-dir "$LOGS/state" 2>"$LOGS/stderr.log" ||
    fail "the logs helper failed on an open policy: $(cat "$LOGS/stderr.log")"
grep -q "writable by root only" "$LOGS/status.json" ||
    fail "the logs helper took a policy others may write: $(cat "$LOGS/status.json")"
if hsm-linux-probe-logs --policy "$LOGS/open-policy.json" --unit-folder "$LOGS/units" --write-unit-drop-ins 2>/dev/null; then
    fail "the logs helper wrote unit drop-ins from a policy others may write"
fi
[[ ! -e "$LOGS/units" ]] || fail "the logs helper wrote drop-ins from a policy others may write"

echo "==> the bundled Vector (#2040)"
PIN="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/vector/vector.pin"
VECTOR_PIN="$(grep -E '^VECTOR_VERSION=' "$PIN" | cut -d= -f2 | tr -d '\r')"
[[ -n "$VECTOR_PIN" ]] || fail "no VECTOR_VERSION in $PIN"
VECTOR=/usr/lib/hsm-linux-probe/vector/vector
VECTOR_LINE="$("$VECTOR" --version)"
echo "$VECTOR_LINE"
[[ "$VECTOR_LINE" == "vector $VECTOR_PIN (x86_64-unknown-linux-musl "* ]] ||
    fail "the bundled Vector says '$VECTOR_LINE', the pin says $VECTOR_PIN (musl build)"
if ldd "$VECTOR" 2>&1 | grep -q '=>'; then
    fail "the bundled Vector loads shared libraries: $(ldd "$VECTOR" 2>&1)"
fi
COMPONENTS="$("$VECTOR" list)"
for component in file docker_logs journald internal_metrics remap route filter http socket blackhole; do
    grep -qx -- "- $component" <<<"$COMPONENTS" || fail "the bundled Vector has no component '$component'"
done
# A configuration of the standard host configuration's shape (owner, 2026-12-05: HSM only configures
# Vector, which posts straight to the log store): source -> masking -> fields -> class routing ->
# one http sink per storage class and pipeline, NDJSON with zstd to the class's VictoriaLogs
# JSON-lines endpoint, the store's write login from the file secret backend, tenant headers per
# sink. Files acknowledged with a memory buffer and every refusal retried, containers on a disk
# buffer (ADR-0026 point 7), metrics to the helper's unix socket. JSON, as the agent writes it; the agent
# validates every file the same way before it moves it into place.
VCONF="$(mktemp -d)"
cat >"$VCONF/00-base.json" <<EOF
{
  "data_dir": "$VCONF/data",
  "secret": { "store": { "type": "file", "path": "$VCONF/secrets.json" } },
  "sources": {
    "files_root": { "type": "file", "include": ["/var/log/hsm/*/*/*.log"], "read_from": "beginning",
                    "fingerprint": { "strategy": "checksum", "lines": 1 } },
    "containers": { "type": "docker_logs" },
    "journal_demo": { "type": "journald", "include_units": ["ssh.service"] },
    "vector_metrics": { "type": "internal_metrics" }
  },
  "transforms": {
    "mask_files": { "type": "remap", "inputs": ["files_*"],
                    "source": ".message = redact(string!(.message), filters: [r'password=\\\\S+'])" },
    "mask_containers": { "type": "remap", "inputs": ["containers", "journal_*"],
                         "source": ".message = redact(string!(.message), filters: [r'password=\\\\S+'])" },
    "fields_files": { "type": "remap", "inputs": ["mask_files"],
                      "source": "m, err = parse_regex(to_string(.file) ?? \"\", r'^/var/log/hsm/(?P<module>[^/]+)/(?P<kind>[^/]+)/')\nif err == null {\n.module = m.module\n.kind = m.kind\n}\n.product = \"smoke\"\n.product_type = \"backend\"\n.host = \"smoke-host\"" },
    "fields_containers": { "type": "remap", "inputs": ["mask_containers"],
                           "source": ".product = \"smoke\"\n.product_type = \"backend\"\n.host = \"smoke-host\"" },
    "route_files": { "type": "route", "inputs": ["fields_files"], "reroute_unmatched": false,
                     "route": { "long": ".kind == \"audit\"", "short": ".kind != \"audit\"" } }
  },
  "sinks": {
    "class_short_files": { "type": "http", "inputs": ["route_files.short"],
                           "uri": "https://logs.invalid/short/insert/jsonline?_stream_fields=product,host,module,kind&_msg_field=message&_time_field=timestamp",
                           "method": "post", "compression": "zstd",
                           "encoding": { "codec": "json" }, "framing": { "method": "newline_delimited" },
                           "auth": { "strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]" },
                           "request": { "headers": { "AccountID": "0", "ProjectID": "0" } },
                           "batch": { "max_bytes": 4194304 },
                           "acknowledgements": { "enabled": true },
                           "buffer": { "type": "memory", "max_events": 500, "when_full": "block" },
                           "retry_strategy": { "type": "all" } },
    "class_long_files": { "type": "http", "inputs": ["route_files.long"],
                          "uri": "https://logs.invalid/long/insert/jsonline?_stream_fields=product,host,module,kind&_msg_field=message&_time_field=timestamp",
                          "method": "post", "compression": "zstd",
                          "encoding": { "codec": "json" }, "framing": { "method": "newline_delimited" },
                          "auth": { "strategy": "bearer", "token": "SECRET[store.long_token]" },
                          "request": { "headers": { "AccountID": "0", "ProjectID": "0" } },
                          "acknowledgements": { "enabled": true },
                          "buffer": { "type": "memory", "max_events": 500, "when_full": "block" },
                          "retry_strategy": { "type": "all" } },
    "class_short_containers": { "type": "http", "inputs": ["fields_containers"],
                                "uri": "https://logs.invalid/short/insert/jsonline?_stream_fields=product,host,container_name&_msg_field=message&_time_field=timestamp",
                                "method": "post", "compression": "zstd",
                                "encoding": { "codec": "json" }, "framing": { "method": "newline_delimited" },
                                "auth": { "strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]" },
                                "request": { "headers": { "AccountID": "0", "ProjectID": "0" } },
                                "buffer": { "type": "disk", "max_size": 268435488, "when_full": "block" } },
    "metrics": { "type": "socket", "inputs": ["vector_metrics"], "mode": "unix", "path": "$VCONF/metrics.sock",
                 "encoding": { "codec": "json" }, "framing": { "method": "newline_delimited" },
                 "healthcheck": { "enabled": false } }
  }
}
EOF
"$VECTOR" validate --no-environment --deny-warnings "$VCONF/00-base.json" ||
    fail "the bundled Vector refuses a configuration of the standard shape"
# And refuses a broken one, which is what the agent's check before a rename relies on.
printf '{ "sources": { "x": { "type": "file" } } }\n' >"$VCONF/broken.json"
if "$VECTOR" validate --no-environment "$VCONF/broken.json" >/dev/null 2>&1; then
    fail "the bundled Vector accepted a file source without include"
fi

echo "==> the Vector unit: valid, installed disabled"
[[ ! -e /etc/systemd/system/multi-user.target.wants/hsm-vector.service ]] ||
    fail "the package enabled hsm-vector.service"
apt-get install -y -qq --no-install-recommends systemd >/dev/null 2>&1 ||
    fail "cannot install systemd for systemd-analyze"
systemd-analyze verify /lib/systemd/system/hsm-vector.service ||
    fail "systemd-analyze rejects hsm-vector.service"
[[ ! -e /etc/systemd/system/multi-user.target.wants/hsm-linux-probe-logs.service ]] ||
    fail "the package enabled hsm-linux-probe-logs.service"
systemd-analyze verify /lib/systemd/system/hsm-linux-probe-logs.service ||
    fail "systemd-analyze rejects hsm-linux-probe-logs.service"
for view in hsm-vector-view hsm-linux-probe-logs-view; do
    systemd-analyze verify "/lib/systemd/system/$view.service" || fail "systemd-analyze rejects $view.service"
done
# The helper reloads Vector with `systemctl kill --kill-whom=main --signal=SIGHUP`.
systemctl --help | grep -q -- '--kill-whom' || fail "this systemctl has no --kill-whom"

echo "==> postinst results"
PASSWD="$(getent passwd hsm-probe)" || fail "postinst did not create the hsm-probe user"
echo "$PASSWD"
[[ "$PASSWD" == *":/nonexistent:/usr/sbin/nologin" ]] || fail "hsm-probe has an unexpected home or shell"
getent group hsm-probe >/dev/null || fail "postinst did not create the hsm-probe group"
cmp /usr/share/hsm-linux-probe/config.example.json /etc/hsm-linux-probe/config.json ||
    fail "postinst did not seed /etc/hsm-linux-probe/config.json from the skeleton"
# No docker group in this container, so docker-access.sh must not have written the probe's drop-in.
[[ ! -e /etc/systemd/system/hsm-linux-probe.service.d/docker.conf ]] ||
    fail "the Docker drop-in was written on a host without a docker group"
# Vector gets neither the Docker socket nor the docker group (#2208): not from its units, not from
# a drop-in. (Comments aside: they say why.)
no_docker_for_vector() {
    local files=(/lib/systemd/system/hsm-vector.service /lib/systemd/system/hsm-vector-view.service)
    files+=(/etc/systemd/system/hsm-vector.service.d/*)
    if grep -HnE '^[^#]*(docker\.sock|SupplementaryGroups)' "${files[@]}"; then
        fail "$1: Vector's unit has the Docker socket or a group of its own"
    fi
    [[ ! -e /etc/systemd/system/hsm-vector.service.d/docker.conf ]] ||
        fail "$1: Vector's Docker drop-in is there"
    if id -nG hsm-vector | grep -qw docker; then
        fail "$1: hsm-vector is in the docker group"
    fi
}
no_docker_for_vector "fresh install"
# Product logs (#2040): Vector's own user, its state folder, the policy and the helper's drop-in.
VPASSWD="$(getent passwd hsm-vector)" || fail "postinst did not create the hsm-vector user"
[[ "$VPASSWD" == *":/nonexistent:/usr/sbin/nologin" ]] || fail "hsm-vector has an unexpected home or shell"
[[ "$(stat -c '%U:%G %a' /var/lib/hsm-vector)" == "root:hsm-vector 750" ]] ||
    fail "/var/lib/hsm-vector is $(stat -c '%U:%G %a' /var/lib/hsm-vector), expected root:hsm-vector 750"
# The local folder (#2118 part 8): Vector's second --config-dir, empty, root's, Vector's group reads.
[[ "$(stat -c '%U:%G %a' /var/lib/hsm-vector/local)" == "root:hsm-vector 750" ]] ||
    fail "/var/lib/hsm-vector/local is $(stat -c '%U:%G %a' /var/lib/hsm-vector/local), expected root:hsm-vector 750"
cmp /usr/share/hsm-linux-probe/logs-policy.example.json /etc/hsm-linux-probe/logs-policy.json ||
    fail "postinst did not seed /etc/hsm-linux-probe/logs-policy.json"
[[ "$(stat -c '%U %a' /etc/hsm-linux-probe/logs-policy.json)" == "root 644" ]] ||
    fail "the logs policy is $(stat -c '%U %a' /etc/hsm-linux-probe/logs-policy.json), expected root 644"
# `vector validate` runs under a user of its own in Vector's group, never under Vector's uid.
VVPASSWD="$(getent passwd hsm-vector-validate)" || fail "postinst did not create the hsm-vector-validate user"
[[ "$VVPASSWD" == *":/nonexistent:/usr/sbin/nologin" ]] || fail "hsm-vector-validate has an unexpected home or shell"
[[ "$(id -gn hsm-vector-validate)" == "hsm-vector" ]] || fail "hsm-vector-validate is not in Vector's group"
[[ "$(id -u hsm-vector-validate)" != "$(id -u hsm-vector)" ]] || fail "hsm-vector-validate has Vector's uid"
# The helper writes deletion roots only through their view (BindPaths=), never ReadWritePaths=,
# which follows a link put in a root's place.
HDROP=/etc/systemd/system/hsm-linux-probe-logs.service.d/policy.conf
[[ "$(grep -E '^(Bind|ReadWrite)' "$HDROP" 2>&1)" == "BindPaths=-/run/hsm-linux-probe-view/delete/var/log/hsm:/var/log/hsm" ]] ||
    fail "the logs helper's policy drop-in is missing or wrong: $(cat "$HDROP" 2>&1)"
# Vector's view of the host from the default policy: /var/log/hsm and the agent's own logs, from its view, no journal,
# no Docker socket.
VDROP=/etc/systemd/system/hsm-vector.service.d/policy.conf
[[ "$(grep -E '^Bind' "$VDROP" 2>&1)" == "BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm:/var/log/hsm
BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm-linux-probe:/var/log/hsm-linux-probe" ]] ||
    fail "Vector's policy drop-in is missing or wrong: $(cat "$VDROP" 2>&1)"
grep -qx 'Environment=MALLOC_CONF=narenas:2' /lib/systemd/system/hsm-vector.service ||
    fail "hsm-vector.service does not limit the allocator's arenas"
grep -qx 'TemporaryFileSystem=/:ro' /lib/systemd/system/hsm-vector.service ||
    fail "hsm-vector.service does not start from an empty root"
grep -qx 'PrivatePIDs=yes' /lib/systemd/system/hsm-vector.service ||
    fail "hsm-vector.service shares the host's PID namespace"
grep -q '^ExecStop=+/bin/sh -c .exec 2>&-; kill -TERM "$MAINPID"' /lib/systemd/system/hsm-vector.service ||
    fail "hsm-vector.service does not wait for Vector to stop (PrivatePIDs= with systemd 257)"
grep -qx 'BindReadOnlyPaths=/var/lib/hsm-vector/config /var/lib/hsm-vector/local /var/lib/hsm-vector/shared' /lib/systemd/system/hsm-vector.service ||
    fail "hsm-vector.service binds more of the helper's state than config/ and shared/"
# A policy that names containers: Docker's containers folder too, from the same view, not the socket.
CONTAINERS="$(mktemp -d)"
sed 's/"containers": \[\]/"containers": ["app-"]/' /etc/hsm-linux-probe/logs-policy.json >"$CONTAINERS/policy.json"
chmod 0644 "$CONTAINERS/policy.json"
hsm-linux-probe-logs --policy "$CONTAINERS/policy.json" --unit-folder "$CONTAINERS/units" --write-unit-drop-ins ||
    fail "the logs helper wrote no drop-ins for a policy with containers"
CDROP="$CONTAINERS/units/hsm-vector.service.d/policy.conf"
[[ "$(grep -E '^[^#[]' "$CDROP" 2>&1)" == "BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm:/var/log/hsm
BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm-linux-probe:/var/log/hsm-linux-probe
BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/lib/docker/containers:/var/lib/docker/containers" ]] ||
    fail "Vector's drop-in for a policy with containers is wrong: $(cat "$CDROP" 2>&1)"
# Each unit requires the unit that makes its view, which is part of it.
for unit in hsm-vector:read hsm-linux-probe-logs:delete; do
    name="${unit%%:*}"
    if ! grep -qx "Requires=$name-view.service" "/lib/systemd/system/$name.service" ||
        ! grep -qx "PartOf=$name.service" "/lib/systemd/system/$name-view.service" ||
        ! grep -qx "ExecStart=/usr/bin/hsm-linux-probe-logs --prepare-view ${unit#*:}" "/lib/systemd/system/$name-view.service" ||
        ! grep -qx "ExecStop=/usr/bin/hsm-linux-probe-logs --clear-view ${unit#*:}" "/lib/systemd/system/$name-view.service"; then
        fail "$name.service does not get its view from $name-view.service"
    fi
done

echo "==> allowing a folder on the host in one action (#2118 part 7)"
# On a copy of the policy and a unit folder of its own, so the checks above and below keep the
# packaged files. No systemd as PID 1 here: a systemctl first in PATH records what it is asked.
ALLOW="$(mktemp -d)"
install -m 0644 /etc/hsm-linux-probe/logs-policy.json "$ALLOW/policy.json"
mkdir -p "$ALLOW/bin" /srv/billing/logs/api /srv/open
printf '#!/bin/sh\necho "$*" >>%s/systemctl.log\n' "$ALLOW" >"$ALLOW/bin/systemctl"
chmod 0755 "$ALLOW/bin/systemctl"
allow_folder() {
    PATH="$ALLOW/bin:$PATH" hsm-linux-probe-logs --policy "$ALLOW/policy.json" --unit-folder "$ALLOW/units" \
        --allow-folder "$@"
}
allow_folder /srv/billing/logs/ >"$ALLOW/out.log" 2>&1 || fail "--allow-folder failed: $(cat "$ALLOW/out.log")"
cat "$ALLOW/out.log"
grep -qF '"readRoots": ["/var/log/hsm","/srv/billing/logs"]' "$ALLOW/policy.json" ||
    fail "--allow-folder did not add the folder to readRoots: $(cat "$ALLOW/policy.json")"
for kept in '"sinkHosts": []' '"deletionRoots": ["/var/log/hsm"]' '"minRetentionSecs": 3600' \
    '"deleteUndelivered": true' '"journaldUnits": []' '"containers": []'; do
    grep -qF "$kept" "$ALLOW/policy.json" || fail "--allow-folder lost $kept: $(cat "$ALLOW/policy.json")"
done
[[ "$(stat -c '%U %a' "$ALLOW/policy.json")" == "root 644" ]] ||
    fail "--allow-folder left the policy $(stat -c '%U %a' "$ALLOW/policy.json"), expected root 644"
grep -qx 'BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/srv/billing/logs:/srv/billing/logs' \
    "$ALLOW/units/hsm-vector.service.d/policy.conf" ||
    fail "Vector's drop-in does not bind the allowed folder: $(cat "$ALLOW/units/hsm-vector.service.d/policy.conf" 2>&1)"
[[ "$(cat "$ALLOW/systemctl.log")" == $'daemon-reload\ntry-restart hsm-linux-probe-logs hsm-vector' ]] ||
    fail "--allow-folder asked systemd for: $(cat "$ALLOW/systemctl.log")"
# Again, and for a folder below it: nothing to do, nothing written, systemd not asked.
cp -p "$ALLOW/policy.json" "$ALLOW/before.json"
for folder in /srv/billing/logs /srv/billing/logs/api; do
    allow_folder "$folder" >"$ALLOW/out.log" 2>&1 || fail "--allow-folder $folder failed: $(cat "$ALLOW/out.log")"
    grep -q "already allowed" "$ALLOW/out.log" || fail "--allow-folder $folder: $(cat "$ALLOW/out.log")"
done
cmp -s "$ALLOW/before.json" "$ALLOW/policy.json" || fail "--allow-folder changed the policy for a covered folder"
[[ "$(wc -l <"$ALLOW/systemctl.log")" -eq 2 ]] || fail "--allow-folder asked systemd again for a covered folder"
# Refused, the policy untouched: a relative folder, a missing one, one another user could replace
# (the view would leave it out), and a caller that is not root.
chmod 0777 /srv/open
mkdir -p /srv/open/logs
for folder in srv/logs /srv/missing /srv/open/logs; do
    if allow_folder "$folder" >"$ALLOW/out.log" 2>&1; then
        fail "--allow-folder took $folder: $(cat "$ALLOW/out.log")"
    fi
    grep -q "nothing was changed" "$ALLOW/out.log" || fail "--allow-folder $folder: $(cat "$ALLOW/out.log")"
done
if setpriv --reuid=hsm-vector --regid=hsm-vector --clear-groups \
    hsm-linux-probe-logs --policy "$ALLOW/policy.json" --allow-folder /srv/other >"$ALLOW/out.log" 2>&1; then
    fail "--allow-folder ran without root"
fi
grep -q "run it as root" "$ALLOW/out.log" || fail "--allow-folder without root: $(cat "$ALLOW/out.log")"
cmp -s "$ALLOW/before.json" "$ALLOW/policy.json" || fail "a refused --allow-folder changed the policy"
rm -rf /srv/billing /srv/open
# (end of the --allow-folder checks)

echo "==> allowing the computer's own log in one action (#2034)"
# The policy as --allow-folder left it: only journaldUnits changes, to the whole journal.
: >"$ALLOW/systemctl.log"
allow_system_log() {
    PATH="$ALLOW/bin:$PATH" hsm-linux-probe-logs --policy "$ALLOW/policy.json" --unit-folder "$ALLOW/units" \
        --allow-system-log "$@"
}
allow_system_log >"$ALLOW/out.log" 2>&1 || fail "--allow-system-log failed: $(cat "$ALLOW/out.log")"
cat "$ALLOW/out.log"
grep -qF '"journaldUnits": ["*"]' "$ALLOW/policy.json" ||
    fail "--allow-system-log did not add the whole journal: $(cat "$ALLOW/policy.json")"
for kept in '"sinkHosts": []' '"readRoots": ["/var/log/hsm","/srv/billing/logs"]' '"deletionRoots": ["/var/log/hsm"]' \
    '"minRetentionSecs": 3600' '"deleteUndelivered": true' '"containers": []'; do
    grep -qF "$kept" "$ALLOW/policy.json" || fail "--allow-system-log lost $kept: $(cat "$ALLOW/policy.json")"
done
[[ "$(stat -c '%U %a' "$ALLOW/policy.json")" == "root 644" ]] ||
    fail "--allow-system-log left the policy $(stat -c '%U %a' "$ALLOW/policy.json"), expected root 644"
[[ "$(cat "$ALLOW/systemctl.log")" == $'daemon-reload\ntry-restart hsm-linux-probe-logs hsm-vector' ]] ||
    fail "--allow-system-log asked systemd for: $(cat "$ALLOW/systemctl.log")"
# Again: nothing to do, nothing written, systemd not asked.
cp -p "$ALLOW/policy.json" "$ALLOW/before.json"
allow_system_log >"$ALLOW/out.log" 2>&1 || fail "--allow-system-log again failed: $(cat "$ALLOW/out.log")"
grep -q "already allowed" "$ALLOW/out.log" || fail "--allow-system-log again: $(cat "$ALLOW/out.log")"
cmp -s "$ALLOW/before.json" "$ALLOW/policy.json" || fail "--allow-system-log changed an allowing policy"
[[ "$(wc -l <"$ALLOW/systemctl.log")" -eq 2 ]] || fail "--allow-system-log asked systemd again"
# Never without root; and the server has no way to it: the command takes no other argument.
if setpriv --reuid=hsm-vector --regid=hsm-vector --clear-groups \
    hsm-linux-probe-logs --policy "$ALLOW/policy.json" --allow-system-log >"$ALLOW/out.log" 2>&1; then
    fail "--allow-system-log ran without root"
fi
grep -q "run it as root" "$ALLOW/out.log" || fail "--allow-system-log without root: $(cat "$ALLOW/out.log")"
if allow_system_log --allow-folder /srv >"$ALLOW/out.log" 2>&1; then
    fail "--allow-system-log took another action with it"
fi
cmp -s "$ALLOW/before.json" "$ALLOW/policy.json" || fail "a refused --allow-system-log changed the policy"
# (end of the --allow-system-log checks)

echo "==> run against an unreachable server, then SIGTERM"
WORK="$(mktemp -d)"
(umask 077 && printf 'smoke-not-a-real-key\n' >"$WORK/access-key")
cat >"$WORK/config.json" <<EOF
{
  "hsm": { "address": "https://127.0.0.1", "port": 9, "accessKeyFile": "$WORK/access-key" },
  "logging": { "directory": "$WORK/log", "level": "info" }
}
EOF
# STATE_DIRECTORY stands in for the unit's StateDirectory=, which only systemd creates.
mkdir -m 0700 "$WORK/state"
STATE_DIRECTORY="$WORK/state" hsm-linux-probe --config "$WORK/config.json" >"$WORK/stderr.log" 2>&1 &
PID=$!
sleep 6
if ! kill -0 "$PID" 2>/dev/null; then
    cat "$WORK/stderr.log"
    fail "the probe exited within 6 s against an unreachable server (it must keep running)"
fi
kill -TERM "$PID"
STATUS=0
wait "$PID" || STATUS=$?
cat "$WORK/stderr.log"
[[ "$STATUS" -eq 0 ]] || fail "the probe exited with $STATUS after SIGTERM, expected 0"
ls "$WORK"/log/hsm-linux-probe_*.log >/dev/null 2>&1 || fail "no log file in the configured directory"
if grep -q 'smoke-not-a-real-key' "$WORK/stderr.log" "$WORK"/log/*.log; then
    fail "the access key appears in the log"
fi

echo "==> reinstall keeps an edited config (no conffile prompt)"
sed -i 's/"level": "info"/"level": "warn"/' /etc/hsm-linux-probe/config.json
EDITED="$(sha256sum /etc/hsm-linux-probe/config.json)"
# The local folder (#2118 part 8) loosened by hand, with a file in it: the configure puts the
# folder back to root:hsm-vector 0750 and leaves the file as it is.
chown nobody /var/lib/hsm-vector/local
chmod 0777 /var/lib/hsm-vector/local
printf '# kept\n' > /var/lib/hsm-vector/local/kept.toml
# A host with Docker where an earlier package gave the probe and Vector the docker group: the
# configure takes it from Vector and leaves the probe's.
groupadd --system docker
/usr/lib/hsm-linux-probe/docker-access.sh install
cp /etc/systemd/system/hsm-linux-probe.service.d/docker.conf /etc/systemd/system/hsm-vector.service.d/docker.conf
apt-get install -y -qq --reinstall "$DEB" </dev/null >/dev/null
[[ "$(stat -c '%U:%G %a' /var/lib/hsm-vector/local)" == "root:hsm-vector 750" ]] ||
    fail "the reinstall left /var/lib/hsm-vector/local $(stat -c '%U:%G %a' /var/lib/hsm-vector/local)"
[[ "$(cat /var/lib/hsm-vector/local/kept.toml)" == "# kept" ]] || fail "the reinstall changed a local file"
rm /var/lib/hsm-vector/local/kept.toml
[[ "$(sha256sum /etc/hsm-linux-probe/config.json)" == "$EDITED" ]] || fail "the reinstall changed the operator's config"
if ls /etc/hsm-linux-probe/*.dpkg-* >/dev/null 2>&1; then
    fail "dpkg left conffile debris: $(ls /etc/hsm-linux-probe/)"
fi
no_docker_for_vector "an upgrade over Vector's docker.conf"
[[ -e /etc/systemd/system/hsm-linux-probe.service.d/docker.conf ]] || fail "the reinstall took the probe's Docker access"
# As the first install and as the upgrade from before product logs, which once gave it to Vector.
for from in "" 0.15.0; do
    "$CONTROL/postinst" configure "$from" >/dev/null || fail "postinst configure '$from' failed"
    no_docker_for_vector "postinst configure '$from' on a host with Docker"
done
if /usr/lib/hsm-linux-probe/docker-access.sh install hsm-vector 2>/dev/null; then
    fail "docker-access.sh still takes hsm-vector"
fi
no_docker_for_vector "docker-access.sh install hsm-vector"

echo "==> remove keeps Vector's read positions, drops its configuration and the store login"
# What the agent and Vector create at run time (later parts of #2040).
mkdir -p /var/lib/hsm-vector/config /var/lib/hsm-vector/data/files_root /var/lib/hsm-vector/staging /var/lib/hsm-vector/incoming
printf '{}\n' >/var/lib/hsm-vector/config/00-base.json
mkdir -p /var/lib/hsm-vector/shared
printf '{"short_user":"writer","short_password":"smoke-not-a-real-password"}\n' >/var/lib/hsm-vector/shared/secrets.json
# Where trial builds kept it: remove takes it away too.
printf '{"short_user":"writer","short_password":"smoke-not-a-real-password"}\n' >/var/lib/hsm-vector/secrets.json
# A view left behind by a stop that did not clear it: folders only, nothing mounted.
mkdir -p /run/hsm-linux-probe-view/read/var/log/hsm /run/hsm-linux-probe-view/delete/var/log/hsm
printf '{"version":"1","checkpoints":[]}\n' >/var/lib/hsm-vector/data/files_root/checkpoints.json
printf '{"version":"v1","files":{}}\n' >/var/lib/hsm-vector/applied.json
printf '[]\n' >/var/lib/hsm-vector/deleting.json
mkdir -p /etc/systemd/system/hsm-vector.service.d
printf '[Service]\nSupplementaryGroups=docker\n' >/etc/systemd/system/hsm-vector.service.d/docker.conf
mkdir -p /var/lib/hsm-linux-probe/product-logs /run/hsm-linux-probe-logs
printf '{}\n' >/var/lib/hsm-linux-probe/product-logs/host-configuration.json
printf '{}\n' >/run/hsm-linux-probe-logs/status.json
mkdir -p /etc/systemd/system/multi-user.target.wants
ln -sf /lib/systemd/system/hsm-vector.service /etc/systemd/system/multi-user.target.wants/hsm-vector.service
ln -sf /lib/systemd/system/hsm-linux-probe-logs.service \
    /etc/systemd/system/multi-user.target.wants/hsm-linux-probe-logs.service
apt-get remove -y -qq hsm-linux-probe >/dev/null
[[ ! -e /usr/lib/hsm-linux-probe/vector/vector ]] || fail "remove left the Vector binary"
[[ ! -e /lib/systemd/system/hsm-vector.service ]] || fail "remove left the Vector unit"
[[ ! -L /etc/systemd/system/multi-user.target.wants/hsm-vector.service ]] || fail "remove left the Vector enablement link"
[[ ! -e /var/lib/hsm-vector/config ]] || fail "remove left Vector's configuration"
[[ ! -e /var/lib/hsm-vector/staging ]] || fail "remove left Vector's staging folder"
[[ ! -e /var/lib/hsm-vector/incoming ]] || fail "remove left the folder Vector's configuration is written in"
[[ ! -e /var/lib/hsm-vector/secrets.json ]] || fail "remove left the log store's write login in secrets.json"
[[ ! -e /var/lib/hsm-vector/shared ]] || fail "remove left the shared folder: $(ls -A /var/lib/hsm-vector/shared)"
[[ -d /var/lib/hsm-vector/local ]] || fail "remove dropped the administrator's local Vector folder"
[[ ! -e /run/hsm-linux-probe-view ]] || fail "remove left the views: $(find /run/hsm-linux-probe-view)"
[[ -e /var/lib/hsm-vector/data/files_root/checkpoints.json ]] || fail "remove dropped Vector's read positions"
[[ ! -e /var/lib/hsm-vector/applied.json ]] || fail "remove left the record of the applied configuration"
[[ ! -e /var/lib/hsm-linux-probe/product-logs ]] ||
    fail "remove left the host configuration (it carries the write logins)"
[[ ! -e /run/hsm-linux-probe-logs ]] || fail "remove left the logs helper's status"
[[ ! -e /usr/bin/hsm-linux-probe-logs ]] || fail "remove left the logs helper"
[[ ! -L /etc/systemd/system/multi-user.target.wants/hsm-linux-probe-logs.service ]] ||
    fail "remove left the logs helper's enablement link"
[[ ! -e /etc/systemd/system/hsm-vector.service.d ]] || fail "remove left Vector's drop-ins"
[[ ! -e /etc/systemd/system/hsm-linux-probe-logs.service.d ]] || fail "remove left the logs helper's policy drop-in"
[[ -e /var/lib/hsm-vector/deleting.json ]] ||
    fail "remove dropped the journal of hidden files (a reinstall puts them back)"

echo "==> purge"
# The top-CPU drop-in the server bundle's install.sh writes (#1479): postrm must remove it.
mkdir -p /etc/systemd/system/hsm-linux-probe.service.d
printf '[Service]\nProtectProc=default\n' >/etc/systemd/system/hsm-linux-probe.service.d/top-cpu.conf
# The top disk I/O helper's preserved snapshot (#1547): postrm must remove it too.
mkdir -p /run/hsm-linux-probe-io
printf 'hsm-linux-probe-io 1 seq=1 mono_ns=1 wall_ms=1 kind=regular\n' >/run/hsm-linux-probe-io/snapshot
apt-get purge -y -qq hsm-linux-probe >/dev/null
[[ ! -e /var/lib/hsm-vector ]] || fail "purge left Vector's state: $(ls -A /var/lib/hsm-vector)"
[[ ! -e /usr/lib/hsm-linux-probe ]] || fail "purge left /usr/lib/hsm-linux-probe: $(ls -AR /usr/lib/hsm-linux-probe)"
[[ ! -e /usr/share/doc/hsm-linux-probe ]] || fail "purge left the documentation folder"
[[ ! -e /run/hsm-linux-probe-io ]] || fail "purge left the helper's snapshot: $(ls -A /run/hsm-linux-probe-io)"
[[ ! -e /usr/bin/hsm-linux-probe ]] || fail "purge left /usr/bin/hsm-linux-probe"
[[ ! -e /usr/bin/hsm-linux-probe-io ]] || fail "purge left /usr/bin/hsm-linux-probe-io"
[[ ! -e /lib/systemd/system/hsm-linux-probe-io.service ]] || fail "purge left the helper's unit"
[[ ! -e /etc/systemd/system/hsm-linux-probe.service.d ]] ||
    fail "purge left the unit's drop-ins: $(ls -A /etc/systemd/system/hsm-linux-probe.service.d)"
[[ ! -e /etc/hsm-linux-probe ]] || fail "purge left /etc/hsm-linux-probe: $(ls -A /etc/hsm-linux-probe)"

echo "SMOKE OK: hsm-linux-probe $PKG_VERSION installs, runs, stops, reinstalls and purges on $(grep '^PRETTY_NAME=' /etc/os-release | cut -d= -f2- | tr -d '"')"
