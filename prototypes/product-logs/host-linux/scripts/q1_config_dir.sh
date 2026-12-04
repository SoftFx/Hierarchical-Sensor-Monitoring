#!/usr/bin/env bash
# Q1: does Vector (--config-dir + --watch-config) pick up added / removed / modified / invalid files?
source "$(dirname "$0")/lib.sh"

clear_conf; stub_reset; tools sh -c 'rm -rf /var/log/hsm/*'
dc restart vector >/dev/null; sleep 3

say "ADD sink + root source files"
T0=$(ts)
put_conf sink_files_memory.yaml
put_conf file_root.yaml
write_lines /var/log/hsm/app1/main/a.log 5 q1-add
for i in $(seq 1 20); do
  n=$(stub_stats | python -c "import sys,json;print(json.load(sys.stdin)['events'].get('/files',0))")
  [ "$n" -ge 5 ] && { echo "delivered $n events after ~${i}s"; break; }; sleep 1
done
vlog_since "$T0" | grep -E 'reload|Reload|New configuration|Vector has|Starting|file_server|Found new file|error|ERROR|WARN' | head -20

say "ADD a second source file (file_extra) for another folder"
tools mkdir -p /srv/extlogs
tools sh -c 'echo "extra line 1" >> /srv/extlogs/x.log'
T1=$(ts)
tools sh -c 'cat > /etc/vector/conf.d/file_extra.yaml <<EOF
sources:
  file_extra:
    type: file
    include: ["/srv/extlogs/*.log"]
    read_from: beginning
    glob_minimum_cooldown_ms: 1000
EOF'
mark
sleep 6
vlog_since "$T1" | grep -E 'reload|Reload|configuration|file_extra|Found new file|ERROR|WARN' | head -20
stub_stats | python -c "import sys,json;d=json.load(sys.stdin);print('by_source', d['by_source'])"

say "MODIFY file_extra: change include to *.txt"
tools sh -c 'echo "txt line 1" >> /srv/extlogs/y.txt'
T2=$(ts)
tools sed -i 's/\*\.log/*.txt/' /etc/vector/conf.d/file_extra.yaml
mark
sleep 6
vlog_since "$T2" | grep -E 'reload|Reload|configuration|file_extra|Found new file|Stopped|ERROR|WARN' | head -20
stub_stats | python -c "import sys,json;d=json.load(sys.stdin);print('by_source', d['by_source'])"

say "REMOVE file_extra: does the source stop?"
T3=$(ts)
rm_conf file_extra.yaml
mark
sleep 6
vlog_since "$T3" | grep -E 'reload|Reload|configuration|file_extra|Stopp|Removing|ERROR|WARN' | head -20
tools sh -c 'echo "txt line after removal" >> /srv/extlogs/y.txt'
sleep 4
stub_stats | python -c "import sys,json;d=json.load(sys.stdin);print('by_source', d['by_source'])"
metric 'component_received_events_total\{.*file_extra' || echo "no file_extra metrics any more"

say "INVALID file: YAML syntax error"
T4=$(ts)
tools sh -c 'printf "sources:\n  file_bad:\n    type: file\n    include: [unclosed\n" > /etc/vector/conf.d/file_bad.yaml'
mark
sleep 6
vlog_since "$T4" | head -20
write_lines /var/log/hsm/app1/main/a.log 3 q1-after-invalid
echo "lines written at $(tools date -u +%T.%3N); the last good configuration should still deliver them:"
wait_recv 10 30
echo "delivered after invalid:$(stub_stats | python -c "import sys,json;print(json.load(sys.stdin)['by_source'])")"
metric "error_code=.config_load.|reloaded_total" || true

say "INVALID file: valid YAML, unknown option"
rm_conf file_bad.yaml; sleep 4
T5=$(ts)
tools sh -c 'printf "sources:\n  file_bad2:\n    type: file\n    include: [\"/x/*.log\"]\n    no_such_option: 1\n" > /etc/vector/conf.d/file_bad2.yaml'
sleep 6
vlog_since "$T5" | head -20
say "INVALID file: valid component, broken reference (sink input that does not exist)"
rm_conf file_bad2.yaml; sleep 4
T6=$(ts)
tools sh -c 'printf "sinks:\n  bad_sink:\n    type: blackhole\n    inputs: [\"does_not_exist\"]\n" > /etc/vector/conf.d/bad_sink.yaml'
sleep 6
vlog_since "$T6" | grep -vE "^ |^\"" | head -20
rm_conf bad_sink.yaml; sleep 4
metric "error_code=.config_load.|reloaded_total"
curl -s localhost:18186/health; echo

say "COLD START with an invalid file in conf.d (host reboot / agent restarts Vector)"
tools sh -c 'printf "sources:\n  file_bad:\n    type: file\n    include: [unclosed\n" > /etc/vector/conf.d/file_bad.yaml'
sleep 3
T7=$(ts)
dc restart vector >/dev/null 2>&1
sleep 6
dc ps -a vector --format '{{.Name}} {{.State}} {{.Status}}'
vlog_since "$T7" | grep -E 'ERROR|started' | head -5
rm_conf file_bad.yaml
dc restart vector >/dev/null 2>&1; sleep 3
dc ps -a vector --format '{{.Name}} {{.State}} {{.Status}}'

say "the agent's guard: validate a candidate file together with the live set before moving it into conf.d"
tools sh -c 'rm -rf /srv/extlogs/staging && mkdir -p /srv/extlogs/staging && cp /etc/vector/conf.d/*.yaml /srv/extlogs/staging/ && printf "sources:\n  file_bad:\n    type: file\n    include: [unclosed\n" > /srv/extlogs/staging/file_bad.yaml'
dc exec -T vector vector validate --no-environment --config-dir /etc/vector/base --config-dir /srv/extlogs/staging; echo "exit code $?"
tools rm /srv/extlogs/staging/file_bad.yaml
dc exec -T vector vector validate --no-environment --config-dir /etc/vector/base --config-dir /srv/extlogs/staging; echo "exit code $?"
