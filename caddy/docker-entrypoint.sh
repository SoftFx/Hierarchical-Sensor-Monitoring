#!/bin/sh
set -eu

fail() {
    printf 'hsm-caddy: %s\n' "$1" >&2
    exit 1
}

require_nonblank() {
    case "$1" in
        *[![:space:]]*) ;;
        *) fail "$2" ;;
    esac
}

require_bare_dns_name() {
    case "$1" in
        *:*|*[!A-Za-z0-9._-]*) fail "$2" ;;
    esac
}

require_nonblank "${HSM_DOMAIN:-}" 'HSM_DOMAIN is required'
case "$HSM_DOMAIN" in
    \[*\])
        ipv6="${HSM_DOMAIN#\[}"
        ipv6="${ipv6%\]}"
        case "$ipv6" in *[!A-Fa-f0-9:.]*|'') fail 'HSM_DOMAIN must be a bare DNS name or IP address' ;; esac
        ;;
    *) require_bare_dns_name "$HSM_DOMAIN" 'HSM_DOMAIN must be a bare DNS name or IP address' ;;
 esac

# Optional (#1585): write the DNS-01 TXT record at a delegated alias in a stub zone
# (e.g. _acme-challenge.hsm.dev.soft-fx.dev) instead of _acme-challenge.<HSM_DOMAIN>.
# Validated and applied only inside letsencrypt-dns below — outside it the setting is
# ignored, like every other HSM_DNS_* variable.
case "${HSM_CERTIFICATE:-}" in
    letsencrypt|letsencrypt-http)
        HSM_TLS_SNIPPET=tls-letsencrypt-http
        ;;
    letsencrypt-dns)
        # Blank or whitespace-only override means "no override" (the plain snippet); a
        # non-blank value must be a bare DNS name — the leading underscore label of a
        # challenge name is legal, ports and schemes are not.
        override=''
        case "${HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN:-}" in
            *[![:space:]]*)
                require_bare_dns_name "$HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN" \
                    'HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN must be a bare DNS name such as _acme-challenge.alias.example.com'
                override='-override'
                ;;
        esac
        case "${HSM_DNS_PROVIDER:-}" in
            cloudflare)
                require_nonblank "${CF_API_TOKEN:-}" 'CF_API_TOKEN is required for the cloudflare DNS provider'
                HSM_TLS_SNIPPET="tls-dns-cloudflare$override"
                ;;
            dynv6)
                require_nonblank "${DYNV6_API_TOKEN:-}" 'DYNV6_API_TOKEN is required for the dynv6 DNS provider'
                HSM_TLS_SNIPPET="tls-dns-dynv6$override"
                ;;
            '') fail 'HSM_DNS_PROVIDER is required for letsencrypt-dns' ;;
            *) fail 'HSM_DNS_PROVIDER must be cloudflare or dynv6' ;;
        esac
        ;;
    self-signed)
        HSM_TLS_SNIPPET=tls-self-signed
        ;;
    custom)
        [ -r /certs/cert.pem ] || fail 'custom mode requires readable /certs/cert.pem'
        [ -r /certs/key.pem ] || fail 'custom mode requires readable /certs/key.pem'
        HSM_TLS_SNIPPET=tls-custom
        ;;
    '') fail 'HSM_CERTIFICATE is required' ;;
    *) fail 'HSM_CERTIFICATE must be letsencrypt, letsencrypt-http, letsencrypt-dns, self-signed, or custom' ;;
 esac

export HSM_TLS_SNIPPET

# Product logs, bundled store (ADR-0026 points 6 and 24, #2036). The write logins are files that
# HSM writes into Config/LogStoreSecrets (mounted at $HSM_LOG_SECRETS): logs-<class>-<account>-<project>
# holds the password of the login tenant-<account>-<project>, which may write into that class and
# tenant only. For each class the entrypoint writes the basic_auth accounts and the login-to-tenant
# map that the hsm-logs-write snippet imports, and selects that snippet; a class without logins,
# and every class unless HSM_LOGS_MODE=bundled, gets hsm-logs-off, so a deployment without the
# bundled store has no log route at all. Rerun by a restart
# or by the entrypoint-wrapped reload, which is how a login added later is picked up.
HSM_LOG_SECRETS="${HSM_LOG_SECRETS:-/run/hsm-log-secrets}"
HSM_CADDY_RUN="${HSM_CADDY_RUN:-/run/hsm-caddy}"
mkdir -p "$HSM_CADDY_RUN"

logs_class() {
    class="$1"
    users="$HSM_CADDY_RUN/logs-$class-users.caddy"
    tenants="$HSM_CADDY_RUN/logs-$class-tenants.caddy"
    : >"$users.tmp"
    : >"$tenants.tmp"
    logins=0
    for file in "$HSM_LOG_SECRETS"/logs-"$class"-*; do
        [ -f "$file" ] || continue
        rest="${file##*/logs-$class-}"
        account="${rest%%-*}"
        project="${rest#*-}"
        case "$account" in ''|*[!0-9]*) continue ;; esac
        case "$project" in ''|*[!0-9]*) continue ;; esac
        # A tenant is two uint32 numbers; anything longer the store refuses.
        if [ "${#account}" -gt 10 ] || [ "${#project}" -gt 10 ] \
            || [ "$account" -gt 4294967295 ] || [ "$project" -gt 4294967295 ]; then
            printf 'hsm-caddy: %s is not a tenant of uint32 numbers; skipped\n' "${file##*/}" >&2
            continue
        fi
        password="$(cat "$file")"
        password="${password%"${password##*[![:space:]]}"}"
        if [ -z "$password" ]; then
            printf 'hsm-caddy: %s is empty; skipped\n' "${file##*/}" >&2
            continue
        fi
        # From stdin, not --plaintext, so the password is never in a process's arguments; hash-password reads one line.
        hash="$(printf '%s\n' "$password" | caddy hash-password --algorithm bcrypt --bcrypt-cost 8)" \
            || fail "could not hash the write login ${file##*/}"
        printf 'tenant-%s-%s %s\n' "$account" "$project" "$hash" >>"$users.tmp"
        printf 'tenant-%s-%s %s %s\n' "$account" "$project" "$account" "$project" >>"$tenants.tmp"
        logins=$((logins + 1))
    done
    mv -f "$users.tmp" "$users"
    mv -f "$tenants.tmp" "$tenants"
    if [ "$logins" -gt 0 ]; then
        printf 'hsm-caddy: product logs class %s: %s write login(s)\n' "$class" "$logins" >&2
        logs_snippet=hsm-logs-write
    else
        logs_snippet=hsm-logs-off
    fi
}

# The files alone open nothing: the routes exist only while HSM_LOGS_MODE=bundled (.env, read by the
# app as well). Files left behind after the bundled store was turned off must not keep a write route
# open, nor answer 502 under /logs/ once the store is gone. Any other value is reported and keeps the
# routes off: Caddy still starts, because it fronts the whole server.
HSM_LOGS_SNIPPET_SHORT=hsm-logs-off
HSM_LOGS_SNIPPET_LONG=hsm-logs-off
case "${HSM_LOGS_MODE:-}" in
    bundled)
        logs_class short
        HSM_LOGS_SNIPPET_SHORT="$logs_snippet"
        logs_class long
        HSM_LOGS_SNIPPET_LONG="$logs_snippet"
        ;;
    ''|off) ;;
    *) printf "hsm-caddy: HSM_LOGS_MODE must be empty, off or bundled (was '%s'); product log routes stay off\n" "$HSM_LOGS_MODE" >&2 ;;
esac
export HSM_LOGS_SNIPPET_SHORT HSM_LOGS_SNIPPET_LONG

# Compatibility with customised Caddyfiles copied from a pre-2.11.4-4 image: the docs of
# those releases told operators to keep `import {$HSM_VL_SNIPPET}` in their copies, and
# an unset variable expands to nothing, leaving a bare `import` that Caddy refuses to
# load — taking down every listener Caddy fronts, sensor ingestion included. Those copies
# define their own empty (victorialogs-off) snippet, so pinning the value makes them start
# cleanly with no log routes (fail closed). The log-store routes themselves are gone since
# 2.11.4-6 (ADR-0015): copies merged from 2.11.4-4/-5 carry their own snippet definition
# and import, still load, and answer 502 on /logs/* with no store behind it.
HSM_VL_SNIPPET=victorialogs-off
export HSM_VL_SNIPPET

exec "$@"