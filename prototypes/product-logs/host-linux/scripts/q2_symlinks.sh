#!/usr/bin/env bash
# Q2: symbolic links: a config file that is a link; a log folder and a log file that are links.
source "$(dirname "$0")/lib.sh"
reset_all
put_conf sink_files_memory.yaml sink.yaml
put_conf file_root.yaml source_root.yaml
start_vector
sleep 2

say "config file as a symlink: conf.d/file_linked.yaml -> /srv/extlogs/conf/real.yaml"
tools sh -c 'mkdir -p /srv/extlogs/conf /srv/extlogs/linked && echo "linked cfg line 1" > /srv/extlogs/linked/a.log'
tools sh -c 'cat > /srv/extlogs/conf/real.yaml <<EOF
sources:
  file_linked:
    type: file
    include: ["/srv/extlogs/linked/*.log"]
    read_from: beginning
EOF'
T=$(ts); mark
tools ln -s /srv/extlogs/conf/real.yaml /etc/vector/conf.d/file_linked.yaml
sleep 6
vlog_since "$T" | grep -E 'Reload|reloaded|file_linked|ERROR' | head -6
stub_stats | python -c "import sys,json;print('by_source', json.load(sys.stdin)['by_source'])"

say "modify the TARGET of the config symlink (include *.txt): is the change seen?"
tools sh -c 'echo "linked txt line 1" > /srv/extlogs/linked/b.txt'
T=$(ts); mark
tools sed -i 's/\*\.log/*.txt/' /srv/extlogs/conf/real.yaml
sleep 6
vlog_since "$T" | grep -E 'Reload|reloaded|changed|file_linked|ERROR' | head -6 || true
echo "(no lines above = no reload)"
say "touch the link itself (re-create it): seen?"
T=$(ts)
tools ln -sfn /srv/extlogs/conf/real.yaml /etc/vector/conf.d/file_linked.yaml
sleep 6
vlog_since "$T" | grep -E 'Reload|reloaded|changed|file_linked|Found new|ERROR' | head -6
stub_stats | python -c "import sys,json;print('by_source', json.load(sys.stdin)['by_source'])"
rm_conf file_linked.yaml; sleep 3

say "log FOLDER as a symlink: /var/log/hsm/app2 -> /srv/extlogs/app2real (pattern /var/log/hsm/*/*/*.log)"
tools sh -c 'mkdir -p /srv/extlogs/app2real/main && ln -s /srv/extlogs/app2real /var/log/hsm/app2'
write_lines /srv/extlogs/app2real/main/d.log 3 dirlink
say "log sub-folder as a symlink: /var/log/hsm/app4/main -> /srv/extlogs/app4main"
tools sh -c 'mkdir -p /srv/extlogs/app4main /var/log/hsm/app4 && ln -s /srv/extlogs/app4main /var/log/hsm/app4/main'
write_lines /srv/extlogs/app4main/e.log 3 subdirlink
say "log FILE as a symlink: /var/log/hsm/app3/main/link.log -> /srv/extlogs/real3.log"
tools sh -c 'mkdir -p /var/log/hsm/app3/main && ln -s /srv/extlogs/real3.log /var/log/hsm/app3/main/link.log'
write_lines /srv/extlogs/real3.log 3 filelink
sleep 8
stub_stats | python -c "import sys,json;[print(' ',k,v) for k,v in json.load(sys.stdin)['by_source'].items()]"
tools ls -la /var/log/hsm/ /var/log/hsm/app3/main
