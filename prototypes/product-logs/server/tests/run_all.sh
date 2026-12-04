#!/bin/sh
# Bring the prototype up and run every test; output goes to results/<test>.txt.
# Takes about 15 minutes (outage tests wait on purpose). Git Bash on Windows or any POSIX shell
# with docker, curl and python on PATH.
set -u
cd "$(dirname "$0")/.."
docker compose -p pl-server up -d
sleep 8
for t in q1_ingest_gate q2_transport q4_ack q4b_fail_fast q4c_status_bodies q4d_intake_disk_buffer \
         q5_read_gate q5b_filter_size q7_store_ops q7a_big_request q7c_kill_after_ack; do
  echo "--- $t"
  sh "tests/$t.sh" > "results/$t.txt" 2>&1
done
echo "done; to clean up: docker compose -p pl-server --profile sender down -v"
