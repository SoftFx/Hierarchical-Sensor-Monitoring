"""LogsQL query against the store directly (administrator view). Usage: vq.py <account> <query> [endpoint]

endpoint: query (default), streams, hits, field_names ... (under /select/logsql/).
"""
import sys
import urllib.parse
import urllib.request

account, query = sys.argv[1], sys.argv[2]
endpoint = sys.argv[3] if len(sys.argv) > 3 else "query"
data = urllib.parse.urlencode({"query": query, "start": "0", "end": "2100-01-01T00:00:00Z"}).encode()
req = urllib.request.Request(f"http://vl:9428/select/logsql/{endpoint}", data=data, headers={"AccountID": account})
with urllib.request.urlopen(req, timeout=60) as r:
    sys.stdout.write(r.read().decode())
