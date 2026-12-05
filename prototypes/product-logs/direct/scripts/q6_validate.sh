#!/usr/bin/env bash
# Q6: cost of `vector validate --no-environment` and of `vector test` on a host config directory
# with 1, 20 and 60 log sources carrying the rules. Runs the pinned Vector binary inside the tools
# container (same Debian 13 base) so getrusage gives its CPU time and peak RSS.
. "$(dirname "$0")/lib.sh"
dc up -d tools >/dev/null 2>&1
docker run --rm -v ${P}_tools-data:/ledger --entrypoint cp timberio/vector:0.63.0-debian /usr/bin/vector /ledger/vector
T /ledger/vector --version
say "host: $(docker info --format '{{.NCPU}} CPUs, {{.KernelVersion}}')"
for n in 1 20 60; do
  T python /work/tools/gen_q6.py /ledger/q6/conf$n $n
  say "validate, $n source(s), 10 runs"
  T python /work/tools/measure.py 10 /ledger/vector validate --no-environment --config-dir /ledger/q6/conf$n
done
say "validate, 20 sources, base + staging as two --config-dir (as the agent would run it), 10 runs"
T sh -c 'mkdir -p /ledger/q6/base20 /ledger/q6/stage20 && rm -f /ledger/q6/base20/* /ledger/q6/stage20/* && cp /ledger/q6/conf20/* /ledger/q6/base20/ && mv /ledger/q6/base20/29-src-json19.yaml /ledger/q6/stage20/'
T python /work/tools/measure.py 10 /ledger/vector validate --no-environment --config-dir /ledger/q6/base20 --config-dir /ledger/q6/stage20
say "validate, 20 sources, one source with a VRL error"
T sh -c "mkdir -p /ledger/q6/bad20; cp /ledger/q6/conf20/* /ledger/q6/bad20/; sed -i 's/parse_regex(/parse_regexx(/' /ledger/q6/bad20/10-src-fix00.yaml"
T python /work/tools/measure.py 3 /ledger/vector validate --no-environment --config-dir /ledger/q6/bad20
say "validate WITH environment checks (healthchecks, data dir), 20 sources, 3 runs"
T python /work/tools/measure.py 3 /ledger/vector validate --config-dir /ledger/q6/conf20

for n in 1 20 60; do
  T python /work/tools/gen_q6.py /ledger/q6/test$n $n --tests
  say "vector test, $n source(s) with 2 sample-line tests each, 5 runs"
  T python /work/tools/measure.py 5 sh -c "/ledger/vector test /ledger/q6/test$n/*.yaml"
done
T sh -c '/ledger/vector test /ledger/q6/test1/*.yaml 2>&1 | tail -8'
T python /work/tools/gen_q6.py /ledger/q6/testfail 20 --tests --failing-test
say "vector test, 20 sources, plus one test the rules fail (a tag that is not masked)"
T sh -c 'out=$(/ledger/vector test /ledger/q6/testfail/*.yaml 2>&1); rc=$?; echo "$out" | tail -25; echo "exit code $rc"'
T python /work/tools/measure.py 3 sh -c "/ledger/vector test /ledger/q6/testfail/*.yaml"
