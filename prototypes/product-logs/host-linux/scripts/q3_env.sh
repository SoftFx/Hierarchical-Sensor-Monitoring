#!/usr/bin/env bash
# Q3: environment variables and secrets in the configuration.
source "$(dirname "$0")/lib.sh"
headers() { stub_stats | python -c "import sys,json;d=json.load(sys.stdin);print('  events', d['events']);print('  headers', d['headers'])"; }
recreate() { VECTOR_ENV_INTERP=$1 dc up -d --force-recreate vector >/dev/null 2>&1; start_vector; }

reset_all
dc exec -T vector printenv VECTOR_DANGEROUSLY_ALLOW_ENV_VAR_INTERPOLATION 2>/dev/null
say "A. default (interpolation flag false): add env_ok.yaml"
recreate false
T=$(ts)
put_conf env_ok.yaml
sleep 6
vlog_since "$T" | grep -vE 'Retrying|Internal log' | grep -E 'ERROR|WARN|reloaded|interpol|env' | head -6
headers
rm_conf env_ok.yaml; sleep 3

say "B. interpolation flag true: env_ok.yaml (set variable + default for unset)"
recreate true
stub_reset
T=$(ts)
put_conf env_ok.yaml
sleep 6
vlog_since "$T" | grep -vE 'Retrying|Internal log' | grep -E 'ERROR|WARN|reloaded|interpol' | head -6
headers
tools python -c "import json;[print('  event', l.strip()) for l in open('/stubdata/received.ndjson')]"

say "B2. flag true: env_missing.yaml (unset variable, no default)"
T=$(ts)
put_conf env_missing.yaml
sleep 6
vlog_since "$T" | grep -vE 'Retrying|Internal log' | grep -E 'ERROR|WARN|reloaded|HSM_NOT_SET' | head -6
headers
rm_conf env_missing.yaml; sleep 3

say "B3. does a reload re-read the environment? (the process env cannot change; Vector sees its own env only)"
echo "  (a running process's environment is fixed; only a restart/recreate with a new env changes it)"

say "C. secret backend 'file': value from /srv/extlogs/secrets.json"
stub_reset
tools sh -c 'echo "{\"hsm_key\": \"key-version-1\"}" > /srv/extlogs/secrets.json'
T=$(ts)
put_conf secret_file.yaml
sleep 6
vlog_since "$T" | grep -vE 'Retrying|Internal log' | grep -E 'ERROR|WARN|reloaded|secret' | head -6
headers
say "C2. change the secret file only: is it re-read? (no config file changed)"
tools sh -c 'echo "{\"hsm_key\": \"key-version-2\"}" > /srv/extlogs/secrets.json'
sleep 6
headers
say "C3. touch a config file to trigger a reload: is the new secret used?"
T=$(ts)
tools touch /etc/vector/conf.d/secret_file.yaml
sleep 6
vlog_since "$T" | grep -vE 'Retrying|Internal log' | grep -E 'ERROR|WARN|reloaded|secret' | head -6
headers
say "C3b. the reload in C3 sent no event (no component changed); now change the source text so a new event goes out"
stub_reset
tools sed -i 's/secret line/secret line two/' /etc/vector/conf.d/secret_file.yaml
sleep 6
headers
say "C3c. change the sink itself (any option) so it is rebuilt"
stub_reset
tools sed -i 's/secret line two/secret line three/; s#uri: "http://stub:8080/secret"#uri: "http://stub:8080/secret?v=3"#' /etc/vector/conf.d/secret_file.yaml
sleep 6
headers
say "C4. secret file missing the key"
T=$(ts)
tools sh -c 'echo "{}" > /srv/extlogs/secrets.json && touch /etc/vector/conf.d/secret_file.yaml'
sleep 6
vlog_since "$T" | grep -vE 'Retrying|Internal log' | grep -E 'ERROR|WARN|reloaded|secret' | head -6
rm_conf secret_file.yaml; rm_conf env_ok.yaml
recreate false
