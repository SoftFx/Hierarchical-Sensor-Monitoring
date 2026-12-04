#!/usr/bin/env bash
# Wait until <file> contains <count> lines matching <regex>: wait_log.sh <file> <regex> <count>
until [ "$(grep -cE "$2" "$1" 2>/dev/null || echo 0)" -ge "$3" ]; do sleep 5; done
echo "done: $(grep -cE "$2" "$1") matches in $1"
