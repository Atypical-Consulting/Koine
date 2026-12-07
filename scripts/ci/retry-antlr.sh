#!/usr/bin/env bash
# Run a command (which triggers Koine.Compiler's ANTLR codegen) up to 3 times with backoff.
# Works around the transient `ANT02: Could not find or load main class org.antlr.v4.Tool`
# JVM-launch flake on GitHub runners (issues #1044, #1079). Retry only the one command.
# Usage: scripts/ci/retry-antlr.sh <command> [args...]
set -u
for attempt in 1 2 3; do
  "$@" && exit 0
  if [ "$attempt" -eq 3 ]; then
    echo "::error::'$*' failed after ${attempt} attempts (ANT02 JVM-launch flake? issue #1044)."
    exit 1
  fi
  echo "'$*' failed (attempt ${attempt}); retrying in $((attempt * 5))s..." >&2
  sleep "$((attempt * 5))"
done
