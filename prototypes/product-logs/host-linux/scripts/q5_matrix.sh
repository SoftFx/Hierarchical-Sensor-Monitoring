#!/usr/bin/env bash
# Runs q5_case.sh for the given "sink:source:failure" triples; output to results/q5_<...>.txt
# Example: q5_matrix.sh sink_files_memory.yaml:file_root.yaml:stop sink_files_memory.yaml:file_root.yaml:400
cd "$(dirname "$0")/.."
mkdir -p results
for c in "$@"; do
  IFS=: read -r sink src fail <<<"$c"
  out="results/q5_${sink%.yaml}__${src%.yaml}__${fail}.txt"
  bash scripts/q5_case.sh "$sink" "$src" "$fail" 2>&1 | grep -vE 'Retrying after response|Internal log' > "$out"
  echo "##### $out"; cat "$out"
done
