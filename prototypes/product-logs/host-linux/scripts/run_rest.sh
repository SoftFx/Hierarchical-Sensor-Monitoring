#!/usr/bin/env bash
# Runs the given test scripts one after another, each into results/<name>.txt
cd "$(dirname "$0")/.."
mkdir -p results
for t in "$@"; do
  bash "scripts/$t.sh" > "results/$t.txt" 2>&1
  echo "##### finished $t"
done
