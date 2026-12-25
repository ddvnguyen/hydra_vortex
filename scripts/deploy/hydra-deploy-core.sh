#!/usr/bin/env bash
# Hydra Core deploy — Komodo Action wrapper (M-1103 slice 2).
# Migrates the host-apply portion of .github/workflows/deploy-core.yml.
#
# Usage (Komodo Action env/args, key=value, or --flag form for break-glass):
#   ref=<branch|tag|40-hex SHA>   default: main
#   dry_run=0|1                   default: 1 (dry run unless explicitly live)
#
# Rollback: pass ref=<previous SHA> (rebuild core + RTX heads from that SHA).
# Env overrides: ref REF dry_run DRY_RUN HYDRA_HEAD_TOKEN_FILE
# Lock: /mnt/workspace/hydra-live-rig.lock (shared with the heads wrapper and
#       the GHA hydra-live-rig jobs; callers must NOT add an outer flock on the
#       same file — flock -n on a held lock exits 75).
# Checkout: one persistent dir per mode under /mnt/workspace/hydra-vortex-checkout
#   (live) and ...-checkout-dry (dry run), reset only while holding the lock.
# Logs: never /tmp; build/deploy output goes to the Komodo Action log.
set -euo pipefail

SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
# shellcheck source=scripts/deploy/hydra-deploy-lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/hydra-deploy-lib.sh"
ORIGINAL_ARGS=("$@")

REF="${ref:-${REF:-main}}"
DRY_RUN_IN="${dry_run:-${DRY_RUN:-1}}"
while [ $# -gt 0 ]; do
  case "$1" in
    --ref)
      [ $# -ge 2 ] || { echo "ERROR: --ref needs a value" >&2; exit 2; }
      REF="$2"; shift 2 ;;
    --ref=*) REF="${1#*=}"; shift ;;
    ref=*) REF="${1#ref=}"; shift ;;
    --dry-run)
      [ $# -ge 2 ] || { echo "ERROR: --dry-run needs a value" >&2; exit 2; }
      DRY_RUN_IN="$2"; shift 2 ;;
    --dry-run=*) DRY_RUN_IN="${1#*=}"; shift ;;
    dry_run=*) DRY_RUN_IN="${1#dry_run=}"; shift ;;
    --help|-h)
      echo "Usage: hydra-deploy-core.sh [--ref <branch|tag|sha>] [--dry-run 0|1]"
      echo "       hydra-deploy-core.sh ref=<branch|tag|sha> dry_run=<0|1>"
      exit 0 ;;
    *)
      echo "ERROR: unknown argument '$1' (use --ref / --dry-run, ref= / dry_run= or env)" >&2
      exit 2 ;;
  esac
done
DRY_RUN="$(hydra_normalize_dry_run "$DRY_RUN_IN" || true)"
[ -n "$DRY_RUN" ] || { echo "ERROR: dry_run must be 0|1 or true|false" >&2; exit 2; }
hydra_validate_ref_syntax "$REF" || { echo "ERROR: invalid ref '$REF'" >&2; exit 2; }

WORK_ROOT="${HYDRA_WORK_ROOT:-/mnt/workspace}"
LOCK_FILE="${HYDRA_LIVE_RIG_LOCK:-$WORK_ROOT/hydra-live-rig.lock}"
if [ "$DRY_RUN" = "1" ]; then
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout-dry"
else
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout"
fi

hydra_log() { printf '[hydra-core %s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }
die() { hydra_log "ERROR: $*"; exit 1; }

# ── Lock (single flock, no outer flock) ──────────────────────────────────────
mkdir -p "$WORK_ROOT"
if [ -z "${HYDRA_CORE_LOCKED:-}" ]; then
  export HYDRA_CORE_LOCKED=1
  set +e
  flock -n -o -E 75 "$LOCK_FILE" bash "$SELF" "${ORIGINAL_ARGS[@]}"
  rc=$?
  set -e
  [ "$rc" -eq 75 ] && { echo "ERROR: another hydra deploy/test holds $LOCK_FILE (exit 75)" >&2; exit 75; }
  exit "$rc"
fi

log() { hydra_log "$*"; }
hydra_log "ref=$REF dry_run=$DRY_RUN checkout=$CHECKOUT"

# ── Ref containment (branch/tag of ddvnguyen/hydra_vortex, or a rollback SHA
#    reachable from main/tag; never PR refs) ─────────────────────────────────
hydra_validate_ref_contained "$REF" "$HYDRA_REPO_URL" || \
  die "ref '$REF' is not a branch/tag of ddvnguyen/hydra_vortex or a commit contained in main/a tag (PR refs are not allowed)"

# ── Token trap (correction #2): load the existing 0600 host token, never mint
hydra_load_head_token || { log "ERROR: head token unavailable (refusing to mint under Komodo)"; exit 3; }
log "auth token loaded from env/0600 host file (CI=1; no token mint)"

# ── Checkout (persistent dir, changed only under the lock) ───────────────────
hydra_checkout_ref "$HYDRA_REPO_URL" "$CHECKOUT" "$REF" || die "could not check out $REF into $CHECKOUT"
cd "$CHECKOUT"
unset RUNNER_TRACKING_ID 2>/dev/null || true

if [ "$DRY_RUN" = "1" ]; then
  log "DRY RUN: would build core/hydra-head/rtx images from ref $REF"
  log "DRY RUN: would reconcile engine pins from newest deploy-heads/pin-* (or live heads), reap dependent heads (#590), start core in systemd-run --user --scope with --force-recreate, deploy heads rtx+rtx3060, verify engine digests and coordinator health"
  log "DRY RUN: no build, no compose up, no head deploy, no pin/branch mutation"
  log "hydra-deploy-core finished (dry_run=1)"
  exit 0
fi

# ── Reconcile engine pins before head recreation (#632) ─────────────────────
extract_source() {
  sed -n '/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ { /^[[:space:]]*source:/{ s/.*source:[[:space:]]*//; p; } }' "$1"
}
extract_digest() {
  sed -n '/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ { /^[[:space:]]*image_digest:/{ s/.*image_digest:[[:space:]]*//; p; } }' "$1"
}
pin_engine() {
  local cfg="$1" src="$2" dig="$3"
  sed -i "/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ s|^\([[:space:]]*source:[[:space:]]*\).*|\1${src}|" "$cfg"
  if [ -n "$dig" ]; then
    if grep -q '^[[:space:]]*image_digest:' "$cfg"; then
      sed -i "/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ s|^\([[:space:]]*image_digest:[[:space:]]*\).*|\1${dig}|" "$cfg"
    else
      local esc_src
      esc_src=$(printf '%s' "$src" | sed 's|/|\\/|g')
      sed -i "/^[[:space:]]*source:[[:space:]]*${esc_src}$/a\\    image_digest: ${dig}" "$cfg"
    fi
  fi
}
read_live_pin() {
  local ep="$1" cfg="$2"
  local json src dig cur_src cur_dig
  json=$(curl -sf --max-time 10 "$ep/status" 2>/dev/null || true)
  if [ -z "$json" ]; then
    log "WARN: $ep unreachable — keeping checkout pin in $cfg"
    return 0
  fi
  src=$(printf '%s' "$json" | python3 -c "
import sys, json
d = json.load(sys.stdin)
b = (d.get('binaries') or {}).get('llama-server') or {}
print(b.get('source', ''))
" 2>/dev/null || true)
  dig=$(printf '%s' "$json" | python3 -c "
import sys, json
d = json.load(sys.stdin)
b = (d.get('binaries') or {}).get('llama-server') or {}
print(b.get('pulled_digest', ''))
" 2>/dev/null || true)
  if [ -z "$src" ]; then
    log "WARN: $ep reports no llama-server source — keeping checkout pin in $cfg"
    return 0
  fi
  cur_src=$(extract_source "$cfg")
  cur_dig=$(extract_digest "$cfg")
  if [ "$src" = "$cur_src" ] && [ "$dig" = "$cur_dig" ]; then
    log "$cfg already matches the deployed engine ($src)"
    return 0
  fi
  log "Re-pinning $cfg to the deployed engine: $src ($dig)"
  pin_engine "$cfg" "$src" "$dig"
}

log "Reconciling engine pins before head recreation"
git fetch --depth 1 --prune --no-tags origin '+refs/heads/deploy-heads/pin-*:refs/remotes/origin/deploy-heads/pin-*' >/dev/null 2>&1 || true
LATEST_PIN=$(git for-each-ref --sort=-committerdate --format='%(refname:short)' 'refs/remotes/origin/deploy-heads/pin-*' | head -n 1 || true)
if [ -n "$LATEST_PIN" ]; then
  log "Overlaying node configs from the latest Deploy Heads pin branch: $LATEST_PIN"
  git checkout "$LATEST_PIN" -- infra/hydra-head/config/ || die "could not overlay configs from $LATEST_PIN"
else
  log "No deploy-heads/pin-* branch found — reading the deployed engine from the live heads"
  read_live_pin http://localhost:9700 infra/hydra-head/config/node-rtx.yaml
  read_live_pin http://localhost:9701 infra/hydra-head/config/node-rtx3060.yaml
fi
PIN_SOURCE=$(extract_source infra/hydra-head/config/node-rtx.yaml || true)
EXPECTED_DIGEST=$(extract_digest infra/hydra-head/config/node-rtx.yaml || true)
[ -n "$EXPECTED_DIGEST" ] || die "no engine digest pinned (source: ${PIN_SOURCE:-none}) — cannot deploy core safely"
log "Expected engine for recreated heads: ${PIN_SOURCE} ${EXPECTED_DIGEST}"

# ── Build + core/heads deploy (core starts in a systemd user scope because
#    komodo-periphery has KillMode=control-group; --force-recreate proves a
#    fresh core, #590) ───────────────────────────────────────────────────────
if [ ! -f "$CHECKOUT/scripts/deploy-hydra-head.sh" ] || \
   ! grep -q 'HYDRA_CORE_REBUILD' "$CHECKOUT/scripts/deploy-hydra-head.sh"; then
  # The deployed ref predates the rebuild-aware script (or is a ref without
  # it): run this wrapper's own copy of the reviewed core apply, which is the
  # script of record from .github/workflows/deploy-core.yml. A
  # deploy-hydra-head.sh from that ref would still run plain `up -d core`
  # (no recreate, no systemd scope, no host cleanup) and report success
  # while the OLD core stays live (#590).
  log "deployed ref has no HYDRA_CORE_REBUILD support — running the reviewed core-apply block"
  HYDRA_CORE_REBUILD=1 bash scripts/deploy/hydra-deploy-core-apply.sh "$CHECKOUT" \
    || die "reviewed core apply failed"
  log "Verified core recreated (reviewed apply)"
else
  bash scripts/set-profile.sh moe >/dev/null
  export HYDRA_CORE_REBUILD=1
  # The core rebuild must run against THIS checkout's scripts (the same ref
  # the action deploys), not whatever the deployed ref happens to contain.
  bash scripts/deploy-hydra-head.sh rtx+rtx3060
fi

# ── Verify coordinator health and engine digests (#632 tripwire) ────────────
log "Verifying coordinator health"
STATUS="unreachable"
for i in 1 2 3 4 5; do
  sleep 3
  STATUS=$(curl -sf http://localhost:9000/health | python3 -c "import sys,json; print(json.load(sys.stdin).get('status',''))" 2>/dev/null || echo unreachable)
  if [ "$STATUS" = "healthy" ] || [ "$STATUS" = "degraded" ]; then
    log "Coordinator status=$STATUS"
    break
  fi
done
case "$STATUS" in healthy|degraded) ;; *) die "coordinator did not come up healthy after deploy (status=$STATUS)" ;; esac

verify_head() {
  local label="$1" ep="$2" expected="$3"
  local actual="" try
  for try in $(seq 1 10); do
    actual=$(curl -sf --max-time 10 "$ep/status" 2>/dev/null | python3 -c "
import sys, json
d = json.load(sys.stdin)
b = (d.get('binaries') or {}).get('llama-server') or {}
print(b.get('pulled_digest', ''))
" 2>/dev/null || true)
    [ -n "$actual" ] && break
    log "$label: pulled_digest not reported yet (try $try/10)"
    sleep 15
  done
  if [ -z "$actual" ]; then
    log "ERROR: $label: no pulled_digest after 2.5 min — engine pull/start did not complete"
    return 1
  fi
  if [ "$actual" = "$expected" ]; then
    log "OK: $label digest matches: $actual"
  else
    log "ERROR: $label digest mismatch (expected=$expected actual=$actual)"
    return 1
  fi
}
VERIFY_FAIL=0
verify_head "hydra-head-rtx" "http://localhost:9700" "$EXPECTED_DIGEST" || VERIFY_FAIL=1
verify_head "hydra-head-rtx3060" "http://localhost:9701" "$EXPECTED_DIGEST" || VERIFY_FAIL=1
[ "$VERIFY_FAIL" -eq 0 ] || die "one or more host heads failed digest verification"

log "hydra-deploy-core finished (dry_run=0)"
exit 0
