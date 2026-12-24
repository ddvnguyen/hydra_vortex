#!/usr/bin/env bash
# Hold the shared host hydra-live-rig flock for a GitHub Actions job.
#
# GitHub Actions `concurrency.group: hydra-live-rig` only serializes GHA jobs;
# Komodo Actions do not see it. Every job that touches the live rig takes the
# same /mnt/workspace/hydra-live-rig.lock flock the Komodo wrappers use:
#
#   - name: Acquire host hydra-live-rig lock
#     run: bash scripts/ci/hydra-live-rig-lock.sh acquire
#   ...
#   - name: Release host hydra-live-rig lock
#     if: always()
#     run: bash scripts/ci/hydra-live-rig-lock.sh release
#
# acquire starts a detached holder (exec sleep) that inherits the locked file
# descriptor, so the lock stays held across the job's steps without blocking
# the step. release kills that holder. If the job is cancelled or the runner
# cleans up orphan processes, the holder dies and the lock is released.
set -euo pipefail

LOCK="${HYDRA_LIVE_RIG_LOCK:-/mnt/workspace/hydra-live-rig.lock}"
PIDFILE="${HYDRA_LIVE_RIG_LOCK_PIDFILE:-${LOCK}.${GITHUB_RUN_ID:-local}.${GITHUB_JOB:-job}.pid}"

case "${1:-}" in
  acquire)
    mkdir -p "$(dirname "$LOCK")"
    # Per-attempt readiness file: a failed acquire must never clobber the
    # holder's PIDFILE (release needs it to stop the real holder).
    ATTEMPT="$PIDFILE.attempt.$$"
    rm -f "$ATTEMPT"
    # Detach the holder's stdio: a background child inheriting the step's
    # stdout pipe would make the Actions step wait for it until sleep exits.
    (
      exec 9>"$LOCK"
      if ! flock -n 9; then
        exit 75
      fi
      echo "$BASHPID" > "$ATTEMPT"
      exec sleep 86400
    ) >/dev/null 2>&1 &
    holder=$!
    for _ in $(seq 1 100); do
      if [ -s "$ATTEMPT" ]; then
        mv -f "$ATTEMPT" "$PIDFILE"
        echo "Acquired $LOCK (holder pid $(cat "$PIDFILE"))"
        exit 0
      fi
      if ! kill -0 "$holder" 2>/dev/null; then
        rc=0
        wait "$holder" || rc=$?
        rm -f "$ATTEMPT"
        if [ "$rc" -eq 75 ]; then
          echo "ERROR: hydra-live-rig lock is held by another deploy/test: $LOCK" >&2
        else
          echo "ERROR: could not acquire $LOCK (exit $rc)" >&2
        fi
        exit "${rc:-1}"
      fi
      sleep 0.1
    done
    echo "ERROR: timed out acquiring $LOCK" >&2
    kill "$holder" 2>/dev/null || true
    rm -f "$ATTEMPT"
    exit 1
    ;;
  release)
    if [ -f "$PIDFILE" ]; then
      pid="$(cat "$PIDFILE" 2>/dev/null || true)"
      if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
        kill "$pid" 2>/dev/null || true
        for _ in $(seq 1 50); do
          kill -0 "$pid" 2>/dev/null || break
          sleep 0.1
        done
      fi
      rm -f "$PIDFILE"
    fi
    ;;
  *)
    echo "Usage: $0 acquire|release" >&2
    exit 2
    ;;
esac
