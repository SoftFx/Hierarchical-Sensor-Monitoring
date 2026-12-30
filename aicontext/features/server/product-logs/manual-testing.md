# Manual testing: Product logs on a Linux host

> Owner: server | Last reviewed: 2026-12-11 | Canonical: yes
> Scope: step-by-step scenarios a tester runs by hand against a real server, a bundled store and a Linux agent. They cover: the delivery-bound retention (ADR-0026 point 12, amendments 2026-12-07); the hidden-name rule; masking; the containers-without-log-limit sensor; and source ids (#2102): a PUT without ids keeps them, a removed source loses its read positions, a switched-off one keeps them. The automated tests are in `tests.md`; the user guide is `wiki-git/Product-Logs.md`; the operator reference (`--explain` reasons, source states) is `troubleshooting.md`.

---

## Common setup

Do this once. Every scenario starts from here.

**Server** (a test install, never production):

1. In `.env`: `COMPOSE_PROFILES=product-logs`, `HSM_LOGS_MODE=bundled`, `HSM_LOGS_SHORT_RETENTION=60d`.
2. In `Config/appsettings.json`: `"LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short", "Tenants": "0:0", "PublicUrl": "" } }`.
3. `docker compose up -d`. Expected: the containers `hsm-logs-short`, `hsm-server` and Caddy run. Within about 2 minutes, `Log store/short/Available` in the server's own product is true. (The first sample is taken a minute after the start, then every 5 minutes.)
4. Create a root product `LogsTest` and a product type `logs-test template` (`POST /api/v1/logProductTypes`, `{"name": "logs-test template"}`). Give the product the type (`PUT /api/v1/products/<id>/logs/type`, `{"productType": "logs-test template"}`).
5. Grant `canSendLogs` to the access key the host's own agent uses: `GET /api/v1/products/<id>/accessKeys/<keyId>`, then `PATCH` the same URL with `{"permissions": [<its permissions>, "canSendLogs"]}`. For another product on the same host take the key of **Product logs** → **Details** → **Log key**.

API calls use an administrator's API token:

```bash
HSM=https://hsm.example.test        # the test server
TOKEN=hsm_pat_...                   # an administrator's API token
PRODUCT=<product id>
api() { curl -sk -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' "$@"; }
```

**Linux test machine** (a throwaway VM; Linux agent 0.18.3 or later, connected to `LogsTest` with that key):

1. In `/etc/hsm-linux-probe/config.json`, top level: `"productLogs": {"enabled": true}`; `sudo systemctl restart hsm-linux-probe`.
2. In `/etc/hsm-linux-probe/logs-policy.json`: `"sinkHosts": ["hsm.example.test"]`, the rest as seeded (`readRoots` and `deletionRoots` `["/var/log/hsm"]`, `minRetentionSecs` 3600, `deleteUndelivered` true).
3. ```bash
   sudo hsm-linux-probe-logs --write-unit-drop-ins && sudo systemctl daemon-reload
   sudo systemctl enable --now hsm-linux-probe-logs
   sudo systemctl try-restart hsm-vector
   sudo mkdir -p /var/log/hsm/testapp/main
   ```
4. Wait about a minute. Expected: `<module>/Product logs/Configuration` reads `<version> applied`, and `Vector running` is true. `api "$HSM/api/v1/products/$PRODUCT/logs/hosts"` shows the host with `"applied": true, "current": true`.

**Helpers on the test machine:**

```bash
D=/var/log/hsm/testapp/main
explain() { sudo hsm-linux-probe-logs --explain | grep -F "$1"; }
status()  { sudo cat /run/hsm-linux-probe-logs/status.json; }
```

`--explain` sees the host's mount view. If a line says `OutsideRoot` or `Error` unexpectedly, run it in the unit's view: `sudo nsenter -t "$(systemctl show -p MainPID --value hsm-linux-probe-logs)" -m hsm-linux-probe-logs --explain`.

**Reading the store.** Open `https://hsm.example.test/logs/short/select/vmui/` as an administrator and run LogsQL there.

**Rules for every scenario:**

- Give every test file a unique first line (the scenario letter and the time). Two files with the same first line are `RepeatedFirstLine`, which changes the result.
- Do not restart the helper during a scenario: `deletedTotal` and `undeliveredDeletedTotal` count from its start.
- A deletion pass runs every 5 minutes. After a verdict changes, allow up to 5 minutes plus 30 s for the status.
- `touch -d` is used to make a file look old. The rule ages a file by its modification time only, so this is the same as waiting.

---

## (a) A delivered file goes about an hour after its last change

**Setup.** Common setup. The store is up.

**Steps.**

1. Note the counter: `status | grep deletedTotal`.
2. Write the file:
   ```bash
   printf 'test-a %s first\nline 2\nline 3\n' "$(date -Is)" | sudo tee $D/a.log >/dev/null
   ```
3. After about a minute, in vmui:
   ```
   _time:15m {product="LogsTest", module="testapp", kind="main"} "test-a"
   ```
   Expected: 1 line. And `_time:15m {product="LogsTest", module="testapp", kind="main"} | stats count()` counts all 3 lines of the file (plus any earlier test lines in that window).
4. `explain a.log`. Expected, at the end of the line:
   ```
   read position src-root at <size>: KEEP ChangedRecently: delivered, but changed <N> s ago, within the quiet period of 3600 s: goes in about <M> s
   ```
   The read position equals `size`.
5. Wait `M` seconds plus up to 5 minutes. Run `explain a.log` meanwhile: once `M` is reached it reads `DELETE: delivered (read to its end in its source only) and unchanged for longer than the quiet period of 3600 s`.

**Expected.**

- `ls -a $D` shows neither `a.log` nor `.a.log.hsm-deleting*`.
- `status | grep deletedTotal` is 1 higher than in step 1. `undeliveredDeletedTotal` did not change.
- The 3 lines are still in the store (step 3's query, widened to `_time:2h`).
- `journalctl -u hsm-linux-probe-logs --since -2h | grep 'deleted undelivered'` shows nothing for `a.log`.

---

## (b) The store is down longer than the retention: the file is deleted as undelivered

> **Warning: this setup destroys data and reaches other hosts.** Run it only on a throwaway install that has no other agents connected.
> - Recreating `logs-short` with a 1-day retention drops every stored partition older than a day, for good. Setting 60d again later does not bring them back.
> - The server sends the class retention to every agent of every product as `retentionSecs` 86400, not only to the test machine.
> - While the store is stopped, any host with `deleteUndelivered: true` then deletes its undelivered files older than a day.

**Setup.** Give the test install a short retention: `HSM_LOGS_SHORT_RETENTION=1d` in `.env`, then `docker compose up -d`. One day is the server's floor: below it, folder sources are skipped. Wait until `Configuration` shows a new version `applied`. Check: `sudo hsm-linux-probe-logs --explain | grep '^source src-root'` shows `retentionSecs 86400 (server 86400, …)`.

**Steps.**

1. Note `status | grep -i undeliveredDeletedTotal`.
2. Stop the store: `docker compose stop logs-short` (on the server).
3. Write the file:
   ```bash
   printf 'test-b %s first\nline 2\n' "$(date -Is)" | sudo tee $D/b.log >/dev/null
   ```
4. After a minute, `explain b.log`. Expected: `KEEP NoReadPosition: not delivered (Vector has no read position for it: …); deleted once unchanged for longer than its retention of 86400 s, in about <N> s`. (`KEEP NotFullyRead { … }` is also correct: the store acknowledged only part of it.)
5. Make the file older than the retention instead of waiting a day: `sudo touch -d '2 days ago' $D/b.log`.
6. `explain b.log`. Expected: `DELETE UNDELIVERED: unchanged for longer than its retention of 86400 s; Vector has no read position for it: the log store acknowledged none of it`.
7. Wait up to 5 minutes.

**Expected.**

- `b.log` is gone, and no `.b.log.hsm-deleting*` is left.
- `journalctl -u hsm-linux-probe-logs --since -15min | grep 'deleted undelivered'` shows one line:
  ```
  hsm-linux-probe-logs: deleted undelivered /var/log/hsm/testapp/main/b.log of source 'src-root' (<size> bytes, unchanged for <about 172800> s, retention 86400 s): Vector has no read position for it: …
  ```
- `status`: `undeliveredDeletedTotal` is 1 higher; `lastUndeliveredDeleted` is the same text; `sources.src-root.state` is `undelivered_deleted`.
- On the server, within about 2 minutes: `<module>/Product logs/Undelivered files deleted` posts 1, status Error, with the same text in the comment; the next minute it posts 0. The default alert sends `[LogsTest]…: 1 log files deleted without delivery after their retention`.
- `<module>/Product logs/Sources/src-root` reads `undelivered deleted` until the next pass.

**Clean up.** `docker compose start logs-short`. Put `HSM_LOGS_SHORT_RETENTION=60d` back and `docker compose up -d`. This restores the retention for new lines only: the partitions the 1-day retention dropped do not come back.

Not confirmed: whether lines Vector already holds in memory for `b.log` reach the store after it is back. No test pins either outcome; do not mark the scenario failed on it.

---

## (c) `deleteUndelivered: false` keeps the file

**Setup.** As (b): retention `1d`, store stopped. In the policy set `"deleteUndelivered": false`, then:

```bash
sudo hsm-linux-probe-logs --write-unit-drop-ins && sudo systemctl daemon-reload \
  && sudo systemctl try-restart hsm-linux-probe-logs hsm-vector
```

**Steps.**

1. `sudo hsm-linux-probe-logs --explain | head -3`. Expected: the policy line ends with `deleteUndelivered false`.
2. Note `status | grep -i undeliveredDeletedTotal` (the restart set it to 0).
3. Write `c.log` as in (b) step 3 (first line `test-c …`), then `sudo touch -d '2 days ago' $D/c.log`.
4. `explain c.log`. Expected: `KEEP NoReadPosition: not delivered (…); deleteUndelivered is false: kept for good` (or `KEEP NotFullyRead { … }` with the same ending).
5. Wait 11 minutes (two passes).

**Expected.**

- `c.log` is still there.
- `undeliveredDeletedTotal` did not change. No `deleted undelivered` line for `c.log` in the journal.
- `Undelivered files deleted` stays 0.

**Clean up.** Set `deleteUndelivered` back to `true` and run the command above. Optional check: the next pass deletes `c.log` as in (b). Then start the store and restore the retention; as in (b), the dropped partitions do not come back.

---

## (d) A file held open for writing stays

**Setup.** Common setup. The store is up.

**Steps.**

1. Write the file and keep it open for writing in the background:
   ```bash
   sudo sh -c 'printf "test-d %s first\n" "$(date -Is)" >> /var/log/hsm/testapp/main/d.log; exec 3>>/var/log/hsm/testapp/main/d.log; exec sleep 100000' &
   ```
2. After a minute, make it older than the quiet period, so the writer is the only reason left: `sudo touch -d '2 hours ago' $D/d.log`.
3. `explain d.log`. Expected:
   ```
   read position src-root at <size>: KEEP OpenForWriting: a process holds it open for writing (/proc/*/fd)
   ```
4. Wait 6 minutes. Expected: `d.log` is still there; `deletedTotal` did not change.
5. End the writer: `sudo pkill -f 'sleep 100000'`.
6. `explain d.log`. Expected: `DELETE: delivered … quiet period of 3600 s`.

**Expected.** Within 5 minutes of step 5, `d.log` is gone and `deletedTotal` is 1 higher.

---

## (e) A file not fully read stays; an incomplete survey deletes nothing

### (e1) Not fully read

**Setup.** Common setup, retention 60d. The store is up.

**Steps.**

1. Write `e.log` (first line `test-e …`, two lines). After a minute, `explain e.log` shows the read position equal to the size.
2. Stop the store: `docker compose stop logs-short`.
3. Append and age the file:
   ```bash
   echo "test-e appended $(date -Is)" | sudo tee -a $D/e.log >/dev/null
   sudo touch -d '2 hours ago' $D/e.log
   ```
4. After a minute, `explain e.log`. Expected:
   ```
   KEEP NotFullyRead { position: <P>, size: <S> }: not delivered (<S-P> of its <S> bytes not acknowledged by the log store (store down or refusing, or Vector behind)); deleted once unchanged for longer than its retention of 5184000 s, in about <N> s
   ```
5. Wait 6 minutes. Expected: `e.log` is still there. `status` shows `lag.undeliveredBytes` above 0.
6. Start the store: `docker compose start logs-short`.

**Expected.** Within a few minutes the read position equals the size, `explain e.log` reads `DELETE: delivered …`, and the next pass deletes it. The appended line is in the store.

### (e2) An incomplete survey

There is no safe way to cause a survey doubt by hand: the helper runs as root and reads past file modes, and the doubts come from damaged state (an unreadable checkpoint file, a folder that cannot be opened, a `/proc` scan error). The automated tests cover it (`src/probe-linux/hsm-linux-probe-logs/tests/deletion.rs`). If a doubt appears in the field, expect:

- `--explain` prints `survey doubt: <what>: nothing is deleted in such a pass`, and every file line reads `KEEP SurveyIncomplete: the survey could not see every file (see its doubts): nothing is deleted`;
- `status` has `lag.incomplete` and a `survey incomplete: …` problem;
- `Undelivered bytes` and `Oldest undelivered` are Error with `survey incomplete, counts only the files it could see: …` in the comment;
- no file is deleted while it lasts.

---

## (f) A second source that would read the hidden name

**Setup.** Common setup. The store is up.

**Steps.**

1. Read the product's sources and keep their ids: `api "$HSM/api/v1/products/$PRODUCT/logs" > logs.json`. Note `revision` and `productTypeRevision`.
2. Add a folder source that reads the hidden names but not the file itself. It is artificial; it exists only to trigger the rule. Send every existing own source with its id, plus:
   ```json
   {"id": "hidden-test", "kind": "folder", "module": "hiddentest", "logKind": "main",
    "path": "/var/log/hsm/testapp/main", "include": ["*hsm-deleting*"]}
   ```
   ```bash
   api -X PUT "$HSM/api/v1/products/$PRODUCT/logs/sources" \
     -d '{"sources": [<existing own sources>, <the source above>], "disabledTypeSourceIds": [<as read>], "expectedRevision": <revision>}'
   ```
   Wait until `Configuration` shows the new version `applied`.
3. Write `f.log` (first line `test-f …`). After a minute (delivered), age it: `sudo touch -d '2 hours ago' $D/f.log`.
4. `explain f.log`. Expected: the verdict is `KEEP HiddenNameReadByOtherSource { source: "src-hidden-test" }`, and the hint gives two remedies, in the words of `rule::hidden_name_remedy`:
   ```
   …; add to the exclude of source 'src-hidden-test' a mask that ends in *.hsm-deleting* and points at the file's folder '/var/log/hsm/testapp/main', written relative to that source's own folder (the conventional root's folder is /var/log/hsm), for example 'testapp/main/*.hsm-deleting*' when it is the conventional root; the exclude only drops the hidden names. Or narrow its include so it no longer matches .<name>.hsm-deleting*, and it then stops reading whatever the narrowed include drops
   ```
   The folder of `hidden-test` is the file's own folder, so for it the mask is `*.hsm-deleting*`.
5. Wait 6 minutes. Expected: `f.log` is still there. `<module>/Product logs/Sources/src-root` reads `deletion off`; its comment names the file and the same remedies.
6. Apply the first remedy, the exclude. The mask is the file's folder relative to the source's folder, then `/*.hsm-deleting*`; here both folders are the same, so add `"exclude": ["*.hsm-deleting*"]` to `hidden-test` (its include stays `*hsm-deleting*`) and PUT the sources again with the new `expectedRevision`. Expected: 200 with the new revision; `GET .../logs` shows the exclude on `hidden-test`. The composed source excludes `/var/log/hsm/testapp/main/*.hsm-deleting*`.

**Expected after step 6.** Once the new version is `applied`, `explain f.log` reads `DELETE: delivered …`. Within 5 minutes `f.log` is gone, no `.f.log.hsm-deleting*` is left, `deletedTotal` is 1 higher, and `Sources/src-root` reads `ok` again.

**Clean up.** Remove `hidden-test` from the product's sources (PUT with the remaining ids).

---

## (g) Masking: a credential is stored as `***`

**Setup.** Common setup. The store is up.

**Steps.**

1. Set the masking rules of all types (read them first and keep any that exist):
   ```bash
   api -X PUT "$HSM/api/v1/logs/maskingRules" -d '{"rules": [
     {"id": "mask-password", "kind": "jsonKeys", "keys": ["password"]},
     {"id": "mask-fix-password", "kind": "fixTags", "tags": [554]}]}'
   ```
2. Add a masking rule to the type. `GET /api/v1/logProductTypes/logs-test%20template` first: the PUT replaces the whole rule set, so send its parsing rules, class routes and default class back unchanged.
   ```bash
   api -X PUT "$HSM/api/v1/logProductTypes/logs-test%20template/rules" -d '{"parsingRules": [<as read>],
     "maskingRules": [{"id": "mask-token", "kind": "regex", "pattern": "token=[A-Za-z0-9]+", "replacement": "token=***"}],
     "classRoutes": [<as read>], "defaultClass": <as read>, "expectedRevision": <revision>}'
   ```
3. Wait until `Configuration` shows the new version `applied`.
4. Write the test lines:
   ```bash
   printf '%s\n' "test-g $(date -Is)" \
     '{"user":"tester","password":"S3cretValue1"}' \
     '8=FIX.4.4|35=A|554=S3cretValue2|' \
     'login ok token=S3cretValue3' | sudo tee $D/g.log >/dev/null
   ```
5. After a minute, in vmui:
   ```
   _time:15m {product="LogsTest", module="testapp", kind="main"} (tester OR "35=A" OR "login ok")
   ```

**Expected.**

- The stored messages are:
  - `{"user":"tester","password":"***"}`
  - `8=FIX.4.4|35=A|554=***|`
  - `login ok token=***`
- `_time:1h S3cretValue*` finds no line.
- None of the lines carries `hsm_masking_failed`.

**Clean up.** Put the masking rules back as they were. `g.log` is deleted by the rule about an hour later.

---

## (h) Containers without a log size limit

**Setup.** A Linux test machine with Docker, where the agent has Docker access. The agent has it when `/etc/systemd/system/hsm-linux-probe.service.d/docker.conf` exists; otherwise run `sudo /usr/lib/hsm-linux-probe/docker-access.sh install && sudo systemctl daemon-reload && sudo systemctl restart hsm-linux-probe`. Check the daemon's default: `cat /etc/docker/daemon.json`. If `log-opts` sets `max-size`, new `json-file` containers have a limit, and step 2 shows no change.

**Steps.**

1. Note the value and comment of `.probe/Docker/Containers without log size limit`.
2. Start a Compose project with one container without a limit and one with:
   ```yaml
   # logtest/compose.yaml
   services:
     nolimit:
       image: alpine
       command: sleep 100000
       logging:
         driver: json-file
     limited:
       image: alpine
       command: sleep 100000
       logging:
         driver: json-file
         options:
           max-size: 10m
   ```
   `docker compose -p logtest -f logtest/compose.yaml up -d`
3. Check what Docker reports: `docker inspect -f '{{.HostConfig.LogConfig}}' logtest-nolimit-1` shows `{json-file map[]}`; for `logtest-limited-1` it shows `max-size:10m`.
4. Wait about a minute (the state poll is every 60 s).

**Expected after step 4.**

- The value is 1 higher. The status is Ok.
- The comment names `logtest-nolimit-1 (logtest/nolimit)` and not `logtest-limited-1`.
- One warning (⚠) notification: `[LogsTest]…: <value> container(s) without a log size limit: <comment>`. It is not repeated while the set stays the same.

5. Fix it: add `options: {max-size: 10m}` to `nolimit` and run `up -d` again (Compose recreates the container).

**Expected after step 5.** Within about a minute the value is back to the value of step 1 and the comment no longer names the container. No new notification when the value is 0.

6. Optional, only on a machine where restarting Docker is fine: set `"log-opts": {"max-size": "10m"}` in `/etc/docker/daemon.json` and restart Docker. Containers created before stay counted until they are recreated; only new ones get the limit.

Not covered by hand: the `; log driver not reported for: <names>` part of the comment. The daemon always fills in the log driver, so it cannot be caused on a healthy daemon.

**Clean up.** `docker compose -p logtest -f logtest/compose.yaml down`.

---

## (i) Source ids: a PUT without ids keeps them; a switched-off source's read positions stay, a removed source's go

Needs Linux agent 0.18.3 or later (#2102).

**Setup.** Common setup. The store is up. A folder the conventional root does not read (it reads `/var/log/hsm/<module>/<kind>/<file>`), with 100 lines:

```bash
sudo mkdir -p /var/log/hsm/idtest
seq -f "test-i $(date -Is) line %g" 1 100 | sudo tee /var/log/hsm/idtest/i.log >/dev/null
```

**Steps.**

1. Add a folder source without an id. Read the product first (`api "$HSM/api/v1/products/$PRODUCT/logs" > logs.json`; note `revision`) and send every existing own source with its id, plus:
   ```json
   {"kind": "folder", "module": "idtest", "logKind": "main", "path": "/var/log/hsm/idtest", "include": ["*.log"]}
   ```
   Expected: 200. `GET .../logs` shows the source with a new 32-character id; note it as `<id>`, and note the new `revision`.
2. Wait until `Configuration` shows the new version `applied`, then a minute more. In vmui:
   ```
   {product="LogsTest", module="idtest"} | stats count() rows
   ```
   Expected: `rows` is 100. On the machine, `sudo ls /var/lib/hsm-vector/data` lists `src-<id>`.
3. PUT the same sources again, every id removed except the `convention:` ones:
   ```bash
   api "$HSM/api/v1/products/$PRODUCT/logs" > logs.json
   api -X PUT "$HSM/api/v1/products/$PRODUCT/logs/sources" -d "$(jq '{
     sources: [.sources[] | if (.id | startswith("convention:")) then . else del(.id) end],
     disabledTypeSourceIds, expectedRevision: .revision}' logs.json)"
   ```
   Expected: 200, and the answer's `revision` is one higher.

**Expected after step 3.**

- `GET .../logs` shows every own source with the id it had before step 3; `idtest` still has `<id>`.
- `api "$HSM/api/v1/products/$PRODUCT/logs/hosts"`: the composed version is the one applied before step 3 (nothing changed for the host), still `"current": true`.
- Two minutes later the vmui query still gives 100 rows: nothing was read again. Before 0.18.3 and the server change, each source got a new id here and `rows` doubled.
- Changing the source and sending it without an id keeps the id too: add `"exclude": ["*.gz"]` to `idtest` (no id) and PUT. Expected: `idtest` keeps `<id>`; the new version is applied; `rows` stays 100.

4. Switch `idtest` off: PUT the sources with their ids and `"enabled": false` on `idtest`. Once the new version is `applied`, add 50 lines (`seq -f "test-i $(date -Is) more %g" 1 50 | sudo tee -a /var/log/hsm/idtest/i.log >/dev/null`), then switch it on again (the same PUT with `"enabled": true`).

**Expected after step 4.**

- While it is off: `sudo ls /var/lib/hsm-vector/data` still lists `src-<id>`, and the journal has no `removed the read positions src-<id>` line.
- Once it is on again and applied, two minutes later the vmui query gives 150 rows: it read on where it stopped (only the 50 new lines). Before the fix of the bot's finding on PR #2107, the switch-off removed `src-<id>` and `rows` became 250.

5. Remove the `idtest` source: PUT the remaining sources with their ids.

**Expected after step 5.** Once the new version is `applied`:

- `sudo ls /var/lib/hsm-vector/data` no longer lists `src-<id>`; `buffer` and the other `src-` folders are still there.
- `sudo journalctl -u hsm-linux-probe-logs --since -10min | grep 'removed the read positions'` shows `removed the read positions src-<id>: its source is no longer configured`.
- `status` has no `read positions … not removed` problem.

6. Optional: add the same source back (same `module` and `logKind`, without an id). It gets a new id and reads `i.log` from the start: `rows` becomes 300. That is expected: a removed source re-added later reads again.

**Clean up.** Remove `idtest` from the product's sources if it is there (PUT with the remaining ids). `sudo rm -r /var/log/hsm/idtest` (the source never deletes it: it is outside the conventional root and `deleteUploaded` is off).

---

## (j) Container logs over a stop, a rotation, a crash loop and an upgrade

**Setup.** A Linux test machine with Docker and the agent 0.19.0; a product whose module `jtest` reads the container `jtest`, and the policy's `containers` allows it.

**Steps.**

1. `sudo docker run -d --name jtest --log-opt max-size=50k --log-opt max-file=5 debian:13 perl -e '$|=1; for(1..100000){print "j $_\n"; select(undef,undef,undef,0.005)}'`.
2. While it writes: `sudo systemctl stop hsm-vector; sleep 5; sudo systemctl start hsm-vector`.
3. `sudo docker stop -t 0 jtest`, then count in the store: `_time:1h {module="jtest"} "j " | stats count() lines, count_uniq(_msg) distinct`.
4. A crash loop: `sudo docker rm jtest; sudo docker run -d --name jtest --restart always debian:13 sh -c 'echo start; echo end; exit 1'`, wait a minute, `sudo docker stop jtest; sudo docker logs jtest 2>&1 | wc -l`.
5. `sudo docker rm jtest; sudo docker run -d --name jtest --log-driver local debian:13 sleep 1000`.
6. `P=$(systemctl show -p MainPID --value hsm-vector); grep Groups /proc/$P/status; sudo ls /proc/$P/root/run/docker.sock`.

**Expect.** Step 3: both numbers are the last `j` the container wrote. Step 4: as many new lines in the store as `docker logs` counts. Step 5: the source turns `error` within a minute and names the driver `local`. Step 6: only Vector's own group, and no such file.

**Clean up.** `sudo docker rm -f jtest`, remove the module's container.
