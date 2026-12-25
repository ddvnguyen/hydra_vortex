#!/usr/bin/env bash
# Reviewed core apply for the Hydra rig (M-1103 slice 3).
#
# This is the host-apply logic of .github/workflows/deploy-core.yml ("Deploy
# Hydra Core"), extracted so a deploy can run it from any checkout — including
# an OLD ref that predates the rebuild-aware scripts/deploy-hydra-head.sh.
# When the deployed ref already supports HYDRA_CORE_REBUILD, the core wrapper
# runs deploy-hydra-head.sh instead and this script is not used.
#
#   hydra-deploy-core-apply.sh <checkout> [--skip-heads]
#
# With --skip-heads it only recreates core (used by the old-ref fallback: the
# heads are redeployed afterwards by the same deploy, from the reconciled
# configs). Without it, core is recreated and both heads are brought back.
#
# Preconditions (fail closed):
#   - $1 is a git checkout (has .git) — never run outside it
#   - HYDRA_HEAD_AUTH_TOKEN set or the 0600 host token file exists (never mint)
#   - infra/docker-compose.hydra.yml exists in the checkout
#
# Cgroup: core runs in a transient systemd user scope (like the heads) because
# komodo-periphery has KillMode=control-group, so its conmon must not inherit
# the Periphery cgroup. Acceptance: its conmon is not in
# komodo-periphery.service.
#
# #590: the cores' containers declare `depends_on: core`, so podman refuses to
# remove/recreate core while both heads exist — both heads are reaped first and
# brought back after. `compose up --force-recreate` can print errors yet exit 0,
# and the health check then passes against the OLD core: the Created timestamp
# is compared and a missing/unchanged container is a hard failure.
#
# Logs never /tmp.
set -euo pipefail

CHECKOUT="${1:?usage: hydra-deploy-core-apply.sh <checkout> [--skip-heads]}"
SKIP_HEADS=0
for arg in "${@:2}"; do
  case "$arg" in
    --skip-heads) SKIP_HEADS=1 ;;
    *) echo "ERROR: unknown argument '$arg'" >&2; exit 2 ;;
  esac
done

if [ ! -d "$CHECKOUT/.git" ]; then
  echo "ERROR: $CHECKOUT is not a git checkout — refusing to modify it" >&2
  exit 1
fi
if [ ! -f "$CHECKOUT/infra/docker-compose.hydra.yml" ]; then
  echo "ERROR: $CHECKOUT/infra/docker-compose.hydra.yml not found" >&2
  exit 1
fi

log() { printf '[hydra-core-apply %s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }
die() { log "ERROR: $*"; exit 1; }

# ── Token trap: never mint under unattended/CI ───────────────────────────────
if [ -n "${HYDRA_HEAD_AUTH_TOKEN:-}" ]; then
  log "using HYDRA_HEAD_AUTH_TOKEN from env"
else
  TOKEN_FILE="${HYDRA_HEAD_TOKEN_FILE:-/mnt/WorkDisk/Workplace/hydra_vortex/.hydra-head-token}"
  if [ ! -f "$TOKEN_FILE" ]; then
    die "HYDRA_HEAD_AUTH_TOKEN unset and no token file at $TOKEN_FILE; refusing to mint"
  fi
  MODE="$(stat -c '%a' "$TOKEN_FILE" 2>/dev/null || true)"
  if [ "$MODE" != "600" ]; then
    die "token file $TOKEN_FILE has mode ${MODE:-unknown}, expected 0600"
  fi
  HYDRA_HEAD_AUTH_TOKEN="$(cat "$TOKEN_FILE")"
  [ -n "$HYDRA_HEAD_AUTH_TOKEN" ] || die "token file $TOKEN_FILE is empty"
  export HYDRA_HEAD_AUTH_TOKEN
  log "using existing auth token from $TOKEN_FILE (no mint)"
fi

export CI=1 GITHUB_ACTIONS=1
unset RUNNER_TRACKING_ID 2>/dev/null || true
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"

cd "$CHECKOUT"

# ── .env: compose interpolates ../ .env (repo root) as env_file ─────────────
# Recreate it from known values when missing (gitignored, so a fresh checkout
# has none and podman-compose refuses to start).
if [ ! -f .env ]; then
  log "no .env — recreating the known defaults"
  cat > .env <<'EOF'
HYDRA_HEAD_RTX_NODE_CONFIG=node-rtx.yaml
HYDRA_HEAD_RTX3060_NODE_CONFIG=node-rtx3060.yaml
HYDRA_COORD_CONFIG_FILE=/etc/hydra/config/workers.json
HYDRA_COORD_COMBINED_ENABLED=true
HYDRA_COORD_MULTI_ENGINE_POLICY=combined
HYDRA_COORD_MULTI_ENGINE_THRESHOLD=4096
HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE=true
EOF
fi

# ── Reap heads, recreate core, prove the recreate (#590) ────────────────────
CORE_BEFORE="$(podman inspect hydra-system_core_1 --format '{{.Created}}' 2>/dev/null || echo none)"
log "core before: $CORE_BEFORE"

if [ "$SKIP_HEADS" = "0" ]; then
  # #590: both heads declare depends_on: core, so podman refuses to
  # remove/recreate core while they exist. Reap both first; the caller brings
  # them back (the old manually-created 'hydra-system' pod must also go).
  for c in $(podman ps -a --filter name=hydra-system_head- --format '{{.Names}}'); do
    podman rm -f "$c" 2>/dev/null || true
  done
  for old_pod in hydra-system pod_hydra-system; do
    if podman pod exists "$old_pod" 2>/dev/null; then
      timeout 10 podman pod rm -f "$old_pod" 2>/dev/null || true
    fi
  done
else
  log "--skip-heads: leaving the heads alone (core is recreated in isolation)"
fi

log "recreating core in a transient systemd user scope (--force-recreate)"
setsid --wait systemd-run --user --scope --collect \
  --unit="hydra-core-apply-$(date +%s)-$$" \
  podman compose -f infra/docker-compose.hydra.yml up -d --force-recreate core \
  2>&1 | tail -20

CORE_AFTER="$(podman inspect hydra-system_core_1 --format '{{.Created}}' 2>/dev/null || echo none)"
[ "$CORE_AFTER" != "none" ] || die "core container missing after compose up — deploy failed (#590)"
if [ "$CORE_BEFORE" != "none" ] && [ "$CORE_AFTER" = "$CORE_BEFORE" ]; then
  die "core container was NOT recreated (stale deploy — #590): before=$CORE_BEFORE after=$CORE_AFTER"
fi
log "core recreated: $CORE_BEFORE -> $CORE_AFTER"

# ── Wait for core health ────────────────────────────────────────────────────
HEALTHY=0
for i in $(seq 1 15); do
  sleep 3
  if curl -sf http://localhost:9000/health >/dev/null 2>&1; then
    HEALTHY=1
    break
  fi
done
[ "$HEALTHY" = "1" ] || die "core health not green after 45s — check 'podman ps' and 'podman logs hydra-system_core_1'"
log "core (:9000) is healthy"

# ── Heads (unless skipped) ──────────────────────────────────────────────────
if [ "$SKIP_HEADS" = "0" ]; then
  log "deploying heads rtx+rtx3060 from the reconciled node configs"
  bash scripts/deploy-hydra-head.sh rtx+rtx3060
fi

log "hydra-deploy-core-apply finished (skip_heads=$SKIP_HEADS)"
exit 0