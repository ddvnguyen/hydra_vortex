#!/usr/bin/env bash
# Hydra Core deploy — Komodo Action wrapper (M-1103 slice 2).
# Migrates the host-apply portion of .github/workflows/deploy-core.yml.
#
# Usage (Komodo Action args, key=value):
#   ref=<branch-or-tag>   git ref of ddvnguyen/hydra_vortex to deploy (default: main)
#   dry_run=0|1           1 = print plan, no mutation (default: 1)
#
# Lock: /mnt/workspace/hydra-live-rig.lock (host flock; callers must NOT add
# an outer flock on the same file — outer+inner on the same file exits 75).
# Checkout: one persistent dir per mode under /mnt/workspace/hydra-vortex-checkout
#   (live) and ...-checkout-dry (dry run), changed only while holding the lock.
# Logs: never /tmp; build logs go to $CHECKOUT/build-*.log.
set -euo pipefail

# ── Arg parsing (regex-validated) ────────────────────────────────────────────
REF="${ref:-main}"
DRY_RUN="${dry_run:-1}"

[[ "$REF" =~ ^[A-Za-z0-9._/-]{1,128}$ ]] || { echo "ERROR: invalid ref '$REF'"; exit 2; }
[[ "$DRY_RUN" =~ ^[01]$ ]] || { echo "ERROR: dry_run must be 0 or 1"; exit 2; }

# ref must be a branch or tag of ddvnguyen/hydra_vortex (public repo: no PR refs)
case "$REF" in *pr[0-9]*|*pull/*) echo "ERROR: PR refs are not allowed for ref"; exit 2 ;; esac

LOCK_FILE="/mnt/workspace/hydra-live-rig.lock"
WORK_ROOT="/mnt/workspace"
if [ "$DRY_RUN" = "1" ]; then
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout-dry"
else
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout"
fi
REPO_URL="https://github.com/ddvnguyen/hydra_vortex.git"

# ── Lock (single flock, no outer flock) ──────────────────────────────────────
mkdir -p "$WORK_ROOT"
if [ -z "${HYDRA_CORE_LOCKED:-}" ]; then
  export HYDRA_CORE_LOCKED=1
  set +e
  flock -n -o -E 75 "$LOCK_FILE" bash "$0" "$@"
  rc=$?
  set -e
  [ "$rc" -eq 75 ] && { echo "ERROR: another deploy holds $LOCK_FILE"; exit 75; }
  exit "$rc"
fi

# ── Token trap (correction #2): never mint under Komodo ──────────────────────
export CI=1
export GITHUB_ACTIONS=1
TOKEN_FILE="${HYDRA_HEAD_TOKEN_FILE:-$CHECKOUT/.hydra-head-token}"
if [ -z "${HYDRA_HEAD_AUTH_TOKEN:-}" ] && [ -f "$TOKEN_FILE" ]; then
  HYDRA_HEAD_AUTH_TOKEN="$(cat "$TOKEN_FILE")"
  export HYDRA_HEAD_AUTH_TOKEN
fi
if [ -z "${HYDRA_HEAD_AUTH_TOKEN:-}" ]; then
  echo "ERROR: HYDRA_HEAD_AUTH_TOKEN unset and no token file at $TOKEN_FILE; refusing to mint."
  exit 3
fi

log() { printf '[hydra-core %s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }
die() { log "ERROR: $*"; exit 1; }

log "ref=$REF dry_run=$DRY_RUN checkout=$CHECKOUT"

# ── Checkout (persistent dir, changed only under lock) ───────────────────────
if [ ! -d "$CHECKOUT/.git" ]; then
  log "Cloning into $CHECKOUT"
  git clone --depth 1 --branch "$REF" "$REPO_URL" "$CHECKOUT" 2>&1 | tail -3 || \
    git clone "$REPO_URL" "$CHECKOUT"
fi
cd "$CHECKOUT"
# Ensure we are on the requested ref (fetch it if shallow clone lacks it)
git fetch --depth 1 origin "$REF" 2>&1 | tail -2 || true
git checkout "$REF" 2>&1 | tail -2 || git checkout -B "$REF" "origin/$REF" 2>&1 | tail -2

# ── Build (skipped in dry run) ───────────────────────────────────────────────
if [ "$DRY_RUN" = "0" ]; then
  step() { log "==> $*"; }
  step "Selecting profile moe"
  bash scripts/set-profile.sh moe

  step "Building images"
  podman build --target core -f infra/Dockerfile -t localhost/hydra-core:latest . \
    2>&1 | tee "$CHECKOUT/build-core.log" | tail -3
  podman build -f infra/llama-rtx-node/Dockerfile_26.04_cuda13.2 -t hydra-cuda-base:latest infra/llama-rtx-node \
    2>&1 | tee "$CHECKOUT/build-cuda.log" | tail -3
  export PATH="$HOME/go-sdk/go/bin:$PATH"
  go build -C src/head -o "$CHECKOUT/bin/hydra-head" . 2>&1 | tee "$CHECKOUT/build-head.log" | tail -3
  podman build -f infra/hydra-head/Dockerfile.rtx -t localhost/hydra-head:rtx . \
    2>&1 | tee "$CHECKOUT/build-head-rtx.log" | tail -3
  log "Build complete"
else
  log "DRY RUN: skipping build"
fi

# ── Reconcile engine pins (correction: reads newest deploy-heads/pin-*) ─────
log "Reconciling engine pins (dry_run=$DRY_RUN)"
git fetch origin '+refs/heads/deploy-heads/pin-*:refs/remotes/origin/deploy-heads/pin-*' 2>&1 | tail -2 || true
LATEST_PIN=$(git for-each-ref --sort=-committerdate --format='%(refname:short)' 'refs/remotes/origin/deploy-heads/pin-*' | head -n 1 || true)
if [ -n "$LATEST_PIN" ]; then
  log "Overlaying node configs from $LATEST_PIN"
  if [ "$DRY_RUN" = "0" ]; then
    git checkout "$LATEST_PIN" -- infra/hydra-head/config/ 2>&1 | tail -2 || true
  fi
else
  log "No deploy-heads/pin-* branch; would read live heads (skipped in dry run)"
fi

# ── Deploy core (cgroup: systemd-run --user --scope; correction #7) ──────────
if [ "$DRY_RUN" = "0" ]; then
  log "Reaping dependent head containers (#590)"
  for c in $(podman ps -a --filter name=hydra-system_head- --format '{{.Names}}'); do
    podman rm -f "$c" 2>/dev/null || true
  done
  log "Force-recreating core under systemd-run scope"
  systemd-run --user --scope -- podman compose -f infra/docker-compose.hydra.yml up -d --force-recreate core
  log "Core started; waiting for health"
  for i in $(seq 1 15); do
    sleep 3
    if curl -sf http://localhost:9000/health >/dev/null 2>&1; then log "Core healthy"; break; fi
  done
  # deploy heads
  log "Deploying heads (rtx+rtx3060)"
  bash scripts/deploy-hydra-head.sh rtx+rtx3060
else
  log "DRY RUN: skipping compose up / head deploy"
fi

log "hydra-deploy-core finished (dry_run=$DRY_RUN)"
exit 0
