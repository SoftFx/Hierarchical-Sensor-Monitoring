#!/usr/bin/env bash
# Q4: stream fields set by the host's sink (query args or headers), their stability, and the tenant
# (and optionally the host field) forced by the proxy.
. "$(dirname "$0")/lib.sh"
reset_all base/00-global.yaml sources/10-src-app.yaml sinks/90-sink-store.yaml q4/headers.yaml

say "4.1 streams from query args (host-a) and from headers (host-b, which also sends AccountID 99 / ProjectID 7)"
write /var/log/app/q4/main/app.log 5 q4main
write /var/log/app/q4/audit/app.log 5 q4audit
write /var/log/app/sep/q4h/main/app.log 5 q4hmain
sleep 6
for acc in 11 12 99; do
  for proj in 0 7; do
    echo "-- tenant $acc:$proj streams"
    T python -c "
import urllib.request,urllib.parse
d=urllib.parse.urlencode({'query':'*','start':'0','end':'2100-01-01T00:00:00Z'}).encode()
r=urllib.request.Request('http://vl:9428/select/logsql/streams',data=d,headers={'AccountID':'$acc','ProjectID':'$proj'})
print(urllib.request.urlopen(r).read().decode())"
  done
done
echo "-- stream ids and field names of one row per file (tenant 11 and 12)"
vq 11 '* | uniq by (_stream_id, _stream, file)'
T python -c "
import urllib.request,urllib.parse
d=urllib.parse.urlencode({'query':'* | uniq by (_stream_id, _stream, file)','start':'0','end':'2100-01-01T00:00:00Z'}).encode()
print(urllib.request.urlopen(urllib.request.Request('http://vl:9428/select/logsql/query',data=d,headers={'AccountID':'12'})).read().decode())"
vq 11 '* | limit 1'

say "4.2 stability: Vector restarted, 5 more lines; then the source rewritten (other field order, one more field), 5 more"
docker restart -t 10 $P-vector-1 >/dev/null
sleep 8
write /var/log/app/q4/main/app.log 5 q4main
sleep 8
vq 11 '* | stats by (_stream_id, _stream) count() rows'
T cp /work/vector/q4/10-src-app.reordered.yaml /etc/vector/conf.d/10-src-app.yaml
sleep 5
write /var/log/app/q4/main/app.log 5 q4main
sleep 8
vq 11 '* | stats by (_stream_id, _stream, config_version) count() rows'

say "4.3 tenant through the proxy: default Caddyfile (tenant forced, host field not forced)"
T python /work/tools/probe_tenant.py dflt

say "4.4 Caddyfile.force: the proxy also forces host=<login> via VL-Extra-Fields, query extra_fields removed"
docker exec $P-caddy-1 caddy reload --config /etc/caddy/Caddyfile.force --adapter caddyfile 2>&1 | tail -1
T python /work/tools/probe_tenant.py force
docker exec $P-caddy-1 caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile 2>&1 | tail -1
