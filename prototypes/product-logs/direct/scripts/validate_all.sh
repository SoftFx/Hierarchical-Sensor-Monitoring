#!/usr/bin/env bash
# Validate every config set of the prototype with the pinned Vector (no environment checks).
. "$(dirname "$0")/lib.sh"
V="$(cd "$HERE/vector" && pwd -W 2>/dev/null || pwd)"
run() {
  echo "## $*"
  args=""
  for f in "$@"; do args="$args /v/$f"; done
  docker run --rm -v "$V:/v:ro" timberio/vector:0.63.0-debian validate --no-environment $args 2>&1 | tail -12
}
S="base/00-global.yaml sinks/90-sink-store.yaml"
run $S sources/10-src-app.yaml
run $S q3/a/10-src-q3a.yaml
run $S q3/b/10-src-q3.yaml
run $S q3/c/10-src-q3.yaml guard/80-guard.yaml
run $S load/base/20-src-fix.yaml load/base/21-src-json.yaml
run $S load/rules/20-src-fix.yaml load/rules/21-src-json.yaml
