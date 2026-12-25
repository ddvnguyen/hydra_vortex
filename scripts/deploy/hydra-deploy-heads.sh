#!/usr/bin/env bash
# Hydra Heads deploy — Komodo Action wrapper (M-1103 slice 2).
# Migrates the host-apply portion of .github/workflows/deploy-heads.yml and
# folds the manual deploy-llama path from ci.yml into one Action.
#
# Usage (Komodo Action env/args, key=value, or --flag form for break-glass):
#   ref=<branch|tag|40-hex SHA>   default: main
#   gpu=<all|rtx|rtx3060|p100|rtx+rtx3060>  default: all
#   image_tag=<current|tag>       default: current
#                                  current = deploy the pins in the node configs
#                                  tag     = derive per-arch llama-server refs,
#                                            pin configs, push pin PR, then deploy
#   dry_run=0|1                   default: 1 (dry run unless explicitly live)
#
# Env overrides: ref REF gpu GPU image_tag IMAGE_TAG dry_run DRY_RUN
#                HYDRA_HEAD_TOKEN_FILE HYDRA_PIN_WRITE_TOKEN_FILE
#                HYDRA_WORK_ROOT HYDRA_LIVE_RIG_LOCK
#
# Rollback: pass the previous explicit image_tag (not current) so the configs
# are re-pinned and the heads are recreated from that image.
# Lock: /mnt/workspace/hydra-live-rig.lock (shared with the core wrapper and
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
GPU="${gpu:-${GPU:-all}}"
IMAGE_TAG="${image_tag:-${IMAGE_TAG:-current}}"
DRY_RUN_IN="${dry_run:-${DRY_RUN:-1}}"
while [ $# -gt 0 ]; do
  case "$1" in
    --ref)
      [ $# -ge 2 ] || { echo "ERROR: --ref needs a value" >&2; exit 2; }
      REF="$2"; shift 2 ;;
    --ref=*) REF="${1#*=}"; shift ;;
    ref=*) REF="${1#ref=}"; shift ;;
    --gpu)
      [ $# -ge 2 ] || { echo "ERROR: --gpu needs a value" >&2; exit 2; }
      GPU="$2"; shift 2 ;;
    --gpu=*) GPU="${1#*=}"; shift ;;
    gpu=*) GPU="${1#gpu=}"; shift ;;
    --image-tag|--image_tag)
      [ $# -ge 2 ] || { echo "ERROR: --image-tag needs a value" >&2; exit 2; }
      IMAGE_TAG="$2"; shift 2 ;;
    --image-tag=*|--image_tag=*) IMAGE_TAG="${1#*=}"; shift ;;
    image_tag=*) IMAGE_TAG="${1#image_tag=}"; shift ;;
    --dry-run)
      [ $# -ge 2 ] || { echo "ERROR: --dry-run needs a value" >&2; exit 2; }
      DRY_RUN_IN="$2"; shift 2 ;;
    --dry-run=*) DRY_RUN_IN="${1#*=}"; shift ;;
    dry_run=*) DRY_RUN_IN="${1#dry_run=}"; shift ;;
    --help|-h)
      echo "Usage: hydra-deploy-heads.sh [--ref <branch|tag|sha>] [--gpu <all|rtx|rtx3060|p100|rtx+rtx3060>] [--image-tag <current|tag>] [--dry-run 0|1]"
      echo "       hydra-deploy-heads.sh ref=<ref> gpu=<gpu> image_tag=<current|tag> dry_run=<0|1>"
      exit 0 ;;
    *)
      echo "ERROR: unknown argument '$1' (use --ref/--gpu/--image-tag/--dry-run, key=value, or env)" >&2
      exit 2 ;;
  esac
done
DRY_RUN="$(hydra_normalize_dry_run "$DRY_RUN_IN" || true)"
[ -n "$DRY_RUN" ] || { echo "ERROR: dry_run must be 0|1 or true|false" >&2; exit 2; }

case "$GPU" in
  all|rtx|rtx3060|p100|rtx+rtx3060) ;;
  *) echo "ERROR: invalid gpu '$GPU' (expected all|rtx|rtx3060|p100|rtx+rtx3060)" >&2; exit 2 ;;
esac
[[ "$IMAGE_TAG" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$ ]] || {
  echo "ERROR: invalid image_tag '$IMAGE_TAG' (use current or a tag matching [A-Za-z0-9][A-Za-z0-9._-]*)" >&2
  exit 2
}
hydra_validate_ref_syntax "$REF" || { echo "ERROR: invalid ref '$REF'" >&2; exit 2; }

WORK_ROOT="${HYDRA_WORK_ROOT:-/mnt/workspace}"
LOCK_FILE="${HYDRA_LIVE_RIG_LOCK:-$WORK_ROOT/hydra-live-rig.lock}"
if [ "$DRY_RUN" = "1" ]; then
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout-dry"
else
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout"
fi

hydra_log() { printf '[hydra-heads %s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }
log() { hydra_log "$*"; }
die() { log "ERROR: $*"; exit 1; }

# ── Lock (single flock, no outer flock) ──────────────────────────────────────
mkdir -p "$WORK_ROOT"
if [ -z "${HYDRA_HEADS_LOCKED:-}" ]; then
  export HYDRA_HEADS_LOCKED=1
  set +e
  flock -n -o -E 75 "$LOCK_FILE" bash "$SELF" "${ORIGINAL_ARGS[@]}"
  rc=$?
  set -e
  [ "$rc" -eq 75 ] && { echo "ERROR: another hydra deploy/test holds $LOCK_FILE (exit 75)" >&2; exit 75; }
  exit "$rc"
fi

log "ref=$REF gpu=$GPU image_tag=$IMAGE_TAG dry_run=$DRY_RUN checkout=$CHECKOUT"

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

# ── P100 SSH prerequisites (correction #9): key + ~/.ssh/config entry ───────
if [ "$GPU" = "all" ] || [ "$GPU" = "p100" ]; then
  P100_KEY="$HOME/.ssh/vm_agent_01"
  if [ ! -f "$P100_KEY" ]; then
    die "P100 SSH key not found at $P100_KEY"
  fi
  KEY_MODE="$(stat -c '%a' "$P100_KEY" 2>/dev/null || true)"
  case "$KEY_MODE" in
    600|400) ;;
    *) die "P100 SSH key $P100_KEY has mode ${KEY_MODE:-unknown}, expected 0600" ;;
  esac
  if ! grep -q '^Host[[:space:]]\{1,\}hydra-p100\([[:space:]]\|$\)' "$HOME/.ssh/config" 2>/dev/null; then
    if [ "$DRY_RUN" = "1" ]; then
      log "DRY RUN: would add Host hydra-p100 (HostName 192.168.122.21, User vm1, IdentityFile ~/.ssh/vm_agent_01) to ~/.ssh/config"
    else
      mkdir -p "$HOME/.ssh"
      chmod 700 "$HOME/.ssh"
      cat >> "$HOME/.ssh/config" <<'EOF'

Host hydra-p100
    HostName 192.168.122.21
    User vm1
    IdentityFile ~/.ssh/vm_agent_01
    IdentitiesOnly yes
EOF
      chmod 600 "$HOME/.ssh/config"
      log "Added Host hydra-p100 to ~/.ssh/config"
    fi
  fi
fi

# ── Determine images ─────────────────────────────────────────────────────────
RTX_IMG=""
P100_IMG=""
if [ "$IMAGE_TAG" != "current" ]; then
  RTX_IMG="ghcr.io/ddvnguyen/llama-server:sm86-sm120-llama-engine-${IMAGE_TAG}"
  P100_IMG="ghcr.io/ddvnguyen/llama-server:sm60-llama-engine-${IMAGE_TAG}"
fi

# ── Pin token preflight (correction #8): BEFORE touching the rig ────────────
if [ "$IMAGE_TAG" != "current" ]; then
  if [ "$DRY_RUN" = "1" ]; then
    log "DRY RUN: image_tag=$IMAGE_TAG would require HYDRA_PIN_WRITE_TOKEN (fine-grained PAT: Contents + Pull requests write on ddvnguyen/hydra_vortex); not enforced in dry run"
  else
    hydra_load_pin_token || die "pin token unavailable (image_tag != current); aborting before touching the rig"
    hydra_validate_pin_token || die "pin token validation failed (needs fine-grained PAT: Contents + Pull requests write on ddvnguyen/hydra_vortex); aborting before touching the rig"
    log "pin token validated (fine-grained PAT with write access)"
  fi
fi

# ── Dry run: no podman mutation, no setup, no pin PR, no deploy ─────────────
if [ "$DRY_RUN" = "1" ]; then
  if [ "$IMAGE_TAG" != "current" ]; then
    log "DRY RUN: would strip stale ghcr credentials, validate/pull $RTX_IMG and $P100_IMG, pin node configs, push a deploy-heads/pin-* branch and open a PR via the fine-grained PAT"
  else
    log "DRY RUN: would validate the current node-config pins (source pull + image_digest) for gpu=$GPU"
  fi
  log "DRY RUN: would set profile moe, run deploy-hydra-head.sh $GPU (core in systemd-run --user --scope), wait for heads, and verify deployed engine digests"
  log "DRY RUN: no build, no image pull, no pin/branch mutation, no head deploy"
  log "hydra-deploy-heads finished (dry_run=1)"
  exit 0
fi

# ── Strip stale ghcr credentials (package is public; anonymous pulls win) ────
strip_ghcr_auth() {
  python3 - <<'PY'
import json, os
paths = set()
for env in ("REGISTRY_AUTH_FILE", "XDG_RUNTIME_DIR"):
    v = os.environ.get(env, "")
    if v:
        paths.add(v)
for pat in (os.path.expanduser("~/.config/containers/auth.json"),
            os.path.expanduser("~/.docker/config.json"),
            f"/run/user/{os.getuid()}/containers/auth.json"):
    paths.add(pat)
for p in sorted(paths):
    if not os.path.exists(p):
        continue
    try:
        d = json.load(open(p))
        if d.get("auths", {}).pop("ghcr.io", None) is not None:
            json.dump(d, open(p, "w"))
            print(f"stripped ghcr.io from {p}")
    except Exception as e:
        print(f"skip {p}: {e}")
PY
}

extract_source() {
  sed -n '/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ { /^[[:space:]]*source:/{ s/.*source:[[:space:]]*//; p; } }' "$1" | head -n1
}
extract_digest() {
  sed -n '/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ { /^[[:space:]]*image_digest:/{ s/.*image_digest:[[:space:]]*//; p; } }' "$1" | head -n1
}

validate_image_ref() {
  local ref="$1" attempt
  for attempt in 1 2 3 4 5; do
    if podman pull "$ref" >/dev/null 2>&1; then
      log "OK: $ref pullable (attempt $attempt)"
      return 0
    fi
    log "retry $attempt/5: $ref not visible yet — waiting 30s (GHCR propagation)"
    sleep 30
  done
  die "image ref not pullable after 5 attempts: $ref"
}

pin_image() {
  local image="$1" config="$2"
  log "Pinning $image in $config"
  sed -i "/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ s|^\\([[:space:]]*source:[[:space:]]*\\).*|\\1${image}|" "$config"
  local digest
  digest=$(podman inspect "$image" --format '{{.Digest}}' 2>/dev/null || \
           (podman pull "$image" >/dev/null 2>&1 && podman inspect "$image" --format '{{.Digest}}' 2>/dev/null) || \
           echo "")
  if [ -n "$digest" ]; then
    log "Resolved digest: $digest"
    if grep -q '^[[:space:]]*image_digest:' "$config"; then
      sed -i "/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ s|^\\([[:space:]]*image_digest:[[:space:]]*\\).*|\\1${digest}|" "$config"
    else
      local esc_image
      esc_image=$(printf '%s' "$image" | sed 's|/|\\/|g')
      sed -i "/^[[:space:]]*source:[[:space:]]*${esc_image}$/a\\    image_digest: ${digest}" "$config"
    fi
  else
    log "WARNING: could not resolve digest for $image — keeping existing image_digest (if any)"
  fi
}

check_current_pin() {
  local config="$1" src digest actual
  src=$(extract_source "$config")
  digest=$(extract_digest "$config")
  [ -n "$src" ] || die "$config: no source pinned under llama-server:"
  log "Checking current pin $config: $src"
  podman pull "$src" >/dev/null 2>&1 || die "$config: $src not pullable"
  if [ -n "$digest" ]; then
    actual=$(podman inspect "$src" --format '{{.Digest}}' 2>/dev/null || true)
    if [ "$actual" != "$digest" ]; then
      die "$config: pinned digest mismatch (pinned=$digest actual=${actual:-none}); pass an explicit image_tag to re-pin, or fix the config"
    fi
    log "OK: digest matches $actual"
  fi
}

# ── Validate / pin images before any deploy starts ───────────────────────────
strip_ghcr_auth

if [ "$IMAGE_TAG" != "current" ]; then
  validate_image_ref "$RTX_IMG"
  validate_image_ref "$P100_IMG"

  for config in infra/hydra-head/config/node-*.yaml; do
    [ -e "$config" ] || continue
    src=$(extract_source "$config")
    if [ -z "$src" ]; then
      log "Skipping $config: no llama-server: source line (no engine block)"
      continue
    fi
    case "$src" in
      *sm60*) pin_image "$P100_IMG" "$config" ;;
      *sm86-sm120*) pin_image "$RTX_IMG" "$config" ;;
      *) log "Skipping $config: unrecognized source ref '$src'" ;;
    esac
  done

  git config user.name "hydra-deploy-heads[bot]"
  git config user.email "hydra-deploy-heads[bot]@users.noreply.github.com"
  git add infra/hydra-head/config/
  if ! git diff --cached --quiet; then
    BRANCH="deploy-heads/pin-$(date -u +%Y%m%d-%H%M%S)"
    git checkout -B "$BRANCH" >/dev/null 2>&1
    git commit -m "chore: pin llama-engine OCI image (hydra-deploy-heads)" >/dev/null
    if ! hydra_git_push_branch "$CHECKOUT" "$BRANCH"; then
      die "pin branch push failed (Action fails; refusing to deploy so the next core deploy cannot restore an older pin)"
    fi
    log "Pushed pin branch $BRANCH"
    PR_BODY="Automatic image pin from hydra-deploy-heads (ref=${REF}, image_tag=${IMAGE_TAG}). The deploy applies this pin; merge this PR to persist it on main."
    hydra_create_pin_pr "$BRANCH" "$REF" "$IMAGE_TAG" "$PR_BODY" || \
      die "pin PR create failed after pushing $BRANCH (Action fails so the pin is not silently left unpersisted)"
  else
    log "Node configs already pinned to $IMAGE_TAG; no pin branch needed"
  fi
else
  case "$GPU" in
    all|rtx|rtx+rtx3060) check_current_pin infra/hydra-head/config/node-rtx.yaml ;;
  esac
  case "$GPU" in
    all|rtx3060|rtx+rtx3060) check_current_pin infra/hydra-head/config/node-rtx3060.yaml ;;
  esac
  case "$GPU" in
    all|p100) check_current_pin infra/hydra-head/config/node-p100.yaml ;;
  esac
fi

# ── Deploy heads (deploy-hydra-head.sh starts core in systemd-run scope,
#    reaps/recreates heads, and each head compose-up is systemd-scoped too) ──
bash scripts/set-profile.sh moe >/dev/null
log "Deploying heads (gpu=$GPU)"
case "$GPU" in
  all) bash scripts/deploy-hydra-head.sh all ;;
  rtx) bash scripts/deploy-hydra-head.sh rtx ;;
  rtx3060) bash scripts/deploy-hydra-head.sh rtx3060 ;;
  p100) bash scripts/deploy-hydra-head.sh p100 ;;
  rtx+rtx3060) bash scripts/deploy-hydra-head.sh rtx+rtx3060 ;;
esac

wait_for_head() {
  local label="$1" url="$2" container="${3:-}"
  if [ -n "$container" ]; then
    bash scripts/ci/wait-for-head.sh "$label" "$url" 480 "$container"
  else
    bash scripts/ci/wait-for-head.sh "$label" "$url" 480
  fi
}

case "$GPU" in
  all|rtx|rtx+rtx3060) wait_for_head "hydra-head-rtx" "http://localhost:9700/status" "hydra-system_head-rtx5060ti_1" ;;
esac
case "$GPU" in
  all|rtx3060|rtx+rtx3060) wait_for_head "hydra-head-rtx3060" "http://localhost:9701/status" "hydra-system_head-rtx3060_1" ;;
esac
case "$GPU" in
  all|p100) wait_for_head "hydra-head-p100" "http://192.168.122.21:9700/status" ;;
esac

# ── Verify deployed engine digests (mirrors deploy-heads.yml tripwire) ───────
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
    if [ -n "$actual" ]; then
      break
    fi
    log "$label: pulled_digest not reported yet (try $try/10) — engine may still be pulling"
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

verify_config_head() {
  local label="$1" ep="$2" config="$3"
  local expected
  expected=$(extract_digest "$config")
  if [ -z "$expected" ]; then
    if [ "$IMAGE_TAG" != "current" ]; then
      log "ERROR: no image_digest pinned in $config for $label"
      return 1
    fi
    log "WARN: no image_digest pinned in $config; skipping digest verification for $label (image_tag=current)"
    return 0
  fi
  verify_head "$label" "$ep" "$expected"
}

VERIFY_FAIL=0
case "$GPU" in
  all|rtx|rtx+rtx3060) verify_config_head "hydra-head-rtx" "http://localhost:9700" infra/hydra-head/config/node-rtx.yaml || VERIFY_FAIL=1 ;;
esac
case "$GPU" in
  all|rtx3060|rtx+rtx3060) verify_config_head "hydra-head-rtx3060" "http://localhost:9701" infra/hydra-head/config/node-rtx3060.yaml || VERIFY_FAIL=1 ;;
esac
case "$GPU" in
  all|p100) verify_config_head "hydra-head-p100" "http://192.168.122.21:9700" infra/hydra-head/config/node-p100.yaml || VERIFY_FAIL=1 ;;
esac
[ "$VERIFY_FAIL" -eq 0 ] || die "one or more heads failed digest verification"

log "hydra-deploy-heads finished (dry_run=0)"
exit 0
