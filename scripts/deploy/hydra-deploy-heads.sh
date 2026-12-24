#!/usr/bin/env bash
# Hydra Heads deploy — Komodo Action wrapper (M-1103 slice 2).
# Migrates the host-apply portion of .github/workflows/deploy-heads.yml.
#
# Usage (Komodo Action args, key=value):
#   ref=<branch-or-tag>      git ref of ddvnguyen/hydra_vortex (default: main)
#   gpu=<all|rtx|rtx3060|p100|rtx+rtx3060>
#   image_tag=<tag|current|latest>
#   dry_run=0|1              (default: 1)
#
# Lock: /mnt/workspace/hydra-live-rig.lock (same as core; no outer flock).
# Checkout: persistent dir per mode; logs never /tmp.
set -euo pipefail

REF="${ref:-main}"
GPU="${gpu:-all}"
IMAGE_TAG="${image_tag:-current}"
DRY_RUN="${dry_run:-1}"

[[ "$REF" =~ ^[A-Za-z0-9._/-]{1,128}$ ]] || { echo "ERROR: invalid ref"; exit 2; }
case "$GPU" in all|rtx|rtx3060|p100|rtx+rtx3060) ;; *) echo "ERROR: invalid gpu"; exit 2 ;; esac
[[ "$IMAGE_TAG" =~ ^[A-Za-z0-9._-]{1,128}$ ]] || { echo "ERROR: invalid image_tag"; exit 2; }
[[ "$DRY_RUN" =~ ^[01]$ ]] || { echo "ERROR: dry_run must be 0 or 1"; exit 2; }
case "$REF" in *pr[0-9]*|*pull/*) echo "ERROR: PR refs are not allowed"; exit 2 ;; esac

LOCK_FILE="/mnt/workspace/hydra-live-rig.lock"
WORK_ROOT="/mnt/workspace"
if [ "$DRY_RUN" = "1" ]; then
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout-dry"
else
  CHECKOUT="$WORK_ROOT/hydra-vortex-checkout"
fi
REPO_URL="https://github.com/ddvnguyen/hydra_vortex.git"

if [ -z "${HYDRA_HEADS_LOCKED:-}" ]; then
  export HYDRA_HEADS_LOCKED=1
  set +e
  flock -n -o -E 75 "$LOCK_FILE" bash "$0" "$@"
  rc=$?
  set -e
  [ "$rc" -eq 75 ] && { echo "ERROR: another deploy holds $LOCK_FILE"; exit 75; }
  exit "$rc"
fi

export CI=1
export GITHUB_ACTIONS=1
TOKEN_FILE="${HYDRA_HEAD_TOKEN_FILE:-$CHECKOUT/.hydra-head-token}"
if [ -z "${HYDRA_HEAD_AUTH_TOKEN:-}" ] && [ -f "$TOKEN_FILE" ]; then
  HYDRA_HEAD_AUTH_TOKEN="$(cat "$TOKEN_FILE")"
  export HYDRA_HEAD_AUTH_TOKEN
fi
if [ -z "${HYDRA_HEAD_AUTH_TOKEN:-}" ]; then
  echo "ERROR: HYDRA_HEAD_AUTH_TOKEN unset and no token file at $TOKEN_FILE"; exit 3
fi

log() { printf '[hydra-heads %s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }
die() { log "ERROR: $*"; exit 1; }

log "ref=$REF gpu=$GPU image_tag=$IMAGE_TAG dry_run=$DRY_RUN"

# ── Checkout ─────────────────────────────────────────────────────────────────
if [ ! -d "$CHECKOUT/.git" ]; then
  git clone --depth 1 --branch "$REF" "$REPO_URL" "$CHECKOUT" 2>&1 | tail -3 || git clone "$REPO_URL" "$CHECKOUT"
fi
cd "$CHECKOUT"
git fetch --depth 1 origin "$REF" 2>&1 | tail -2 || true
git checkout "$REF" 2>&1 | tail -2 || git checkout -B "$REF" "origin/$REF" 2>&1 | tail -2

# ── Ensure SSH for P100 (correction #9) ──────────────────────────────────────
if [ "$GPU" = "all" ] || [ "$GPU" = "p100" ]; then
  grep -q "Host hydra-p100" ~/.ssh/config 2>/dev/null || cat >> ~/.ssh/config <<'EOF'

Host hydra-p100
    HostName 192.168.122.21
    User vm1
    IdentityFile ~/.ssh/vm_agent_01
    IdentitiesOnly yes
EOF
fi

# ── Determine images (correction: build-from-fork stays in GHA) ───────────────
RTX_IMG=""
P100_IMG=""
if [ "$IMAGE_TAG" != "current" ]; then
  RTX_IMG="ghcr.io/ddvnguyen/llama-server:sm86-sm120-llama-engine-${IMAGE_TAG}"
  P100_IMG="ghcr.io/ddvnguyen/llama-server:sm60-llama-engine-${IMAGE_TAG}"
fi

# ── Anonymous ghcr access (strip stale creds) ────────────────────────────────
if [ "$DRY_RUN" = "0" ]; then
  python3 - <<'PY'
import json, os
paths = set()
for env in ("REGISTRY_AUTH_FILE", "XDG_RUNTIME_DIR"):
    v = os.environ.get(env, "")
    if v: paths.add(v)
for pat in (os.path.expanduser("~/.config/containers/auth.json"),
            os.path.expanduser("~/.docker/config.json")):
    paths.add(pat)
for p in sorted(paths):
    if not os.path.exists(p): continue
    try:
        d = json.load(open(p))
        if d.get("auths", {}).pop("ghcr.io", None) is not None:
            json.dump(d, open(p, "w"))
    except Exception:
        pass
PY
fi

# ── Validate image refs exist ────────────────────────────────────────────────
if [ "$DRY_RUN" = "0" ] && { [ -n "$RTX_IMG" ] || [ -n "$P100_IMG" ]; }; then
  validate_ref() {
    local ref="$1" attempt
    for attempt in 1 2 3 4 5; do
      if podman pull "$ref" >/dev/null 2>&1; then log "OK: $ref"; return 0; fi
      sleep 30
    done
    die "Image ref not pullable: $ref"
  }
  [ -n "$RTX_IMG" ] && validate_ref "$RTX_IMG"
  [ -n "$P100_IMG" ] && validate_ref "$P100_IMG"
fi

# ── Pin write token check (correction #8): before touching rig ───────────────
PIN_TOKEN="${HYDRA_PIN_WRITE_TOKEN:-}"
if [ "$IMAGE_TAG" != "current" ] && [ -z "$PIN_TOKEN" ]; then
  die "HYDRA_PIN_WRITE_TOKEN required when image_tag != current (Owner-only fine-grained PAT). Aborting before touching rig."
fi

# ── Shared setup (build image, bring up core) for rtx/rtx3060 ────────────────
if [ "$DRY_RUN" = "0" ]; then
  case "$GPU" in all|rtx|rtx3060|rtx+rtx3060)
    log "Shared setup (build image, bring up core)"
    bash scripts/deploy-hydra-head.sh setup
    ;;
  esac
fi

# ── Pin images in node configs + commit pin PR (only when image_tag != current) ─
if [ "$IMAGE_TAG" != "current" ] && [ "$DRY_RUN" = "0" ]; then
  log "Pinning images in node configs"
  # reuse the workflow's pinning logic is complex; here we delegate to the
  # existing deploy-heads.yml pin step by re-running the sed-based pinning
  # for the matching arch. Keep minimal: pin RTX configs to RTX_IMG, P100 to P100_IMG.
  pin_image() {
    local image="$1" config="$2"
    sed -i "/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ s|^\([[:space:]]*source:[[:space:]]*\).*|\1${image}|" "$config"
    local digest
    digest=$(podman inspect "$image" --format '{{.Digest}}' 2>/dev/null || (podman pull "$image" >/dev/null 2>&1 && podman inspect "$image" --format '{{.Digest}}' 2>/dev/null) || echo "")
    if [ -n "$digest" ]; then
      if grep -q 'image_digest:' "$config"; then
        sed -i "/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ s|^\([[:space:]]*image_digest:[[:space:]]*\).*|\1${digest}|" "$config"
      fi
    fi
  }
  for config in infra/hydra-head/config/node-*.yaml; do
    src=$(sed -n '/^[[:space:]]*llama-server:/,/^[[:space:]]*binary:/ { /^[[:space:]]*source:/{ s/.*source:[[:space:]]*//; p; } }' "$config" | head -n1)
    [ -z "$src" ] && continue
    case "$src" in
      *sm60*) [ -n "$P100_IMG" ] && pin_image "$P100_IMG" "$config" ;;
      *sm86-sm120*) [ -n "$RTX_IMG" ] && pin_image "$RTX_IMG" "$config" ;;
    esac
  done

  # commit + push pin branch + PR using fine-grained PAT
  git config user.name "hydra-deploy-heads[bot]"
  git config user.email "hydra-deploy-heads[bot]@users.noreply.github.com"
  git add infra/hydra-head/config/
  if ! git diff --cached --quiet; then
    BRANCH="deploy-heads/pin-$(date +%Y%m%d-%H%M%S)"
    git checkout -b "$BRANCH"
    git commit -m "chore: pin llama-engine OCI image (deploy-heads)"
    if [ -n "$PIN_TOKEN" ]; then
      git push "https://x-access-token:${PIN_TOKEN}@github.com/ddvnguyen/hydra_vortex.git" "$BRANCH" || die "pin push failed (Action fails)"
      gh pr create --base main --head "$BRANCH" \
        --title "chore: pin llama-engine OCI image (deploy-heads)" \
        --body "Automatic image pin from deploy-heads." || die "gh pr create failed"
    else
      die "PIN_TOKEN empty at push time"
    fi
  fi
fi

# ── Deploy heads ─────────────────────────────────────────────────────────────
if [ "$DRY_RUN" = "0" ]; then
  case "$GPU" in
    all|rtx|rtx+rtx3060) bash scripts/deploy-hydra-head.sh rtx-only; bash scripts/ci/wait-for-head.sh "hydra-head-rtx" "http://localhost:9700/status" 480 ;;
  esac
  case "$GPU" in
    all|rtx3060|rtx+rtx3060) bash scripts/deploy-hydra-head.sh rtx3060-only; bash scripts/ci/wait-for-head.sh "hydra-head-rtx3060" "http://localhost:9701/status" 480 ;;
  esac
  case "$GPU" in
    all|p100) bash scripts/deploy-hydra-head.sh p100; bash scripts/ci/wait-for-head.sh "hydra-head-p100" "http://192.168.122.21:9700/status" 480 ;;
  esac
else
  log "DRY RUN: skipping head deploy"
fi

log "hydra-deploy-heads finished (dry_run=$DRY_RUN gpu=$GPU)"
exit 0
