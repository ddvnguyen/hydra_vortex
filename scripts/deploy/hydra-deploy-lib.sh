#!/usr/bin/env bash
# Shared helpers for the Hydra Komodo deploy wrappers (M-1103 slice 2).
# Sourced by scripts/deploy/hydra-deploy-core.sh and hydra-deploy-heads.sh.

HYDRA_REPO_URL="${HYDRA_REPO_URL:-https://github.com/ddvnguyen/hydra_vortex.git}"
HYDRA_DEFAULT_HEAD_TOKEN_FILE="/mnt/WorkDisk/Workplace/hydra_vortex/.hydra-head-token"
HYDRA_DEFAULT_PIN_TOKEN_FILE="/mnt/WorkDisk/Workplace/hydra_vortex/.hydra-pin-write-token"

hydra_log() {
  printf '[%s %s] %s\n' "${HYDRA_LOG_TAG:-hydra}" "$(date -u +%H:%M:%SZ)" "$*"
}

hydra_die() {
  hydra_log "ERROR: $*"
  exit "${HYDRA_DIE_CODE:-1}"
}

hydra_normalize_dry_run() {
  case "${1:-}" in
    1|true|TRUE|yes|YES) printf '1' ;;
    0|false|FALSE|no|NO) printf '0' ;;
    *) return 1 ;;
  esac
}

hydra_validate_ref_syntax() {
  local ref="$1"
  [[ "$ref" =~ ^[A-Za-z0-9][A-Za-z0-9._/-]{0,127}$ ]] || return 1
  case "$ref" in
    -*|*..*|*//*|*/|*.lock) return 1 ;;
    refs/pull/*|pull/*|*/pull/*) return 1 ;;
  esac
  return 0
}

# Accepts a branch name, a tag name, or a full 40-hex commit SHA that is
# contained in main or a tag. PR refs are never accepted.
hydra_validate_ref_contained() {
  local ref="$1" repo_url="${2:-$HYDRA_REPO_URL}"

  hydra_validate_ref_syntax "$ref" || return 1

  if [[ "$ref" =~ ^[0-9a-f]{40}$ ]]; then
    # Rollback refs are previous SHAs. They must belong to the public repo's
    # history (ancestor of main) or be the peeled target of a tag.
    if command -v python3 >/dev/null 2>&1; then
      if REF="$ref" python3 - <<'PY'
import json, os, sys, urllib.error, urllib.request
ref = os.environ["REF"]
url = f"https://api.github.com/repos/ddvnguyen/hydra_vortex/compare/{ref}...main"
req = urllib.request.Request(
    url,
    headers={"Accept": "application/vnd.github+json", "User-Agent": "hydra-deploy-wrapper"},
)
try:
    with urllib.request.urlopen(req, timeout=15) as r:
        d = json.load(r)
except Exception:
    sys.exit(1)
sys.exit(0 if d.get("status") in ("ahead", "identical") else 1)
PY
      then
        return 0
      fi
    fi
    if git ls-remote --tags "$repo_url" 2>/dev/null | awk '{print $1}' | grep -qx "$ref"; then
      return 0
    fi
    return 1
  fi

  if git ls-remote --exit-code --heads "$repo_url" "refs/heads/$ref" >/dev/null 2>&1; then
    return 0
  fi
  if git ls-remote --exit-code --tags "$repo_url" "refs/tags/$ref" >/dev/null 2>&1; then
    return 0
  fi
  return 1
}

# Sets CI=1 (so deploy-hydra-head.sh can never mint a replacement token under
# Komodo) and loads the existing 0600 host token file. Fails closed if empty.
# An explicit HYDRA_HEAD_AUTH_TOKEN is honoured for break-glass callers.
hydra_load_head_token() {
  export CI=1
  export GITHUB_ACTIONS=1

  local token_file="${HYDRA_HEAD_TOKEN_FILE:-$HYDRA_DEFAULT_HEAD_TOKEN_FILE}"
  if [ -n "${HYDRA_HEAD_AUTH_TOKEN:-}" ]; then
    return 0
  fi
  if [ ! -f "$token_file" ]; then
    echo "ERROR: HYDRA_HEAD_AUTH_TOKEN unset and no token file at $token_file; refusing to mint." >&2
    return 3
  fi
  local mode
  mode="$(stat -c '%a' "$token_file" 2>/dev/null || true)"
  if [ "$mode" != "600" ]; then
    echo "ERROR: token file $token_file has mode ${mode:-unknown}, expected 0600; refusing to use it." >&2
    return 3
  fi
  if [ ! -s "$token_file" ]; then
    echo "ERROR: token file $token_file is empty; refusing to mint." >&2
    return 3
  fi
  HYDRA_HEAD_AUTH_TOKEN="$(cat "$token_file")"
  if [ -z "$HYDRA_HEAD_AUTH_TOKEN" ]; then
    echo "ERROR: token file $token_file is empty; refusing to mint." >&2
    return 3
  fi
  export HYDRA_HEAD_AUTH_TOKEN
}

# Dedicated persistent checkout, reset to the exact requested ref while the
# caller holds the hydra-live-rig lock. Live and dry-run use separate dirs.
hydra_checkout_ref() {
  local repo_url="$1" checkout="$2" ref="$3"
  mkdir -p "$(dirname "$checkout")"
  if [ -e "$checkout" ] && [ ! -d "$checkout/.git" ]; then
    echo "ERROR: checkout path $checkout exists but is not a git checkout; refusing to modify it." >&2
    return 1
  fi
  if [ ! -d "$checkout/.git" ]; then
    GIT_TERMINAL_PROMPT=0 git clone --depth 1 --no-checkout "$repo_url" "$checkout" >/dev/null 2>&1 || return 1
  fi
  (
    cd "$checkout" || exit 1
    git remote set-url origin "$repo_url" || exit 1
    GIT_TERMINAL_PROMPT=0 git fetch --depth 1 origin "$ref" >/dev/null 2>&1 || exit 1
    git checkout -f --detach FETCH_HEAD >/dev/null 2>&1 || exit 1
    git clean -ffdx >/dev/null 2>&1 || true
  )
}

# Loads the fine-grained PAT used to push deploy-heads/pin-* branches and open
# the pin PR. Never falls back to the host's gh login.
hydra_load_pin_token() {
  local token_file="${HYDRA_PIN_WRITE_TOKEN_FILE:-$HYDRA_DEFAULT_PIN_TOKEN_FILE}"
  if [ -z "${HYDRA_PIN_WRITE_TOKEN:-}" ] && [ -f "$token_file" ]; then
    local mode
    mode="$(stat -c '%a' "$token_file" 2>/dev/null || true)"
    if [ "$mode" != "600" ]; then
      echo "ERROR: pin token file $token_file has mode ${mode:-unknown}, expected 0600." >&2
      return 1
    fi
    if [ -s "$token_file" ]; then
      HYDRA_PIN_WRITE_TOKEN="$(cat "$token_file")"
    fi
  fi
  if [ -z "${HYDRA_PIN_WRITE_TOKEN:-}" ]; then
    echo "ERROR: HYDRA_PIN_WRITE_TOKEN unset and no token file at $token_file. A fine-grained PAT with Contents + Pull requests write on ddvnguyen/hydra_vortex is required when image_tag != current." >&2
    return 1
  fi
  export HYDRA_PIN_WRITE_TOKEN
}

# Verifies the pin token against GitHub before the wrapper touches the rig.
# Uses the token directly (no host gh auth config). A classic PAT (non-empty
# X-OAuth-Scopes) is rejected: the host expects a fine-grained PAT scoped to
# ddvnguyen/hydra_vortex with Contents + Pull requests write.
hydra_validate_pin_token() {
  if ! HYDRA_PIN_TOKEN_CHECK="${HYDRA_PIN_WRITE_TOKEN:-}" python3 - <<'PY'
import json, os, sys, urllib.error, urllib.request
token = os.environ.get("HYDRA_PIN_TOKEN_CHECK", "")
if not token:
    print("ERROR: pin token is empty", file=sys.stderr)
    sys.exit(1)
req = urllib.request.Request(
    "https://api.github.com/repos/ddvnguyen/hydra_vortex",
    headers={
        "Authorization": f"Bearer {token}",
        "Accept": "application/vnd.github+json",
        "User-Agent": "hydra-deploy-heads",
    },
)
try:
    with urllib.request.urlopen(req, timeout=15) as r:
        d = json.load(r)
        scopes = r.headers.get("X-OAuth-Scopes", "") or ""
except urllib.error.HTTPError as e:
    print(f"ERROR: pin token rejected by GitHub API (HTTP {e.code})", file=sys.stderr)
    sys.exit(1)
except Exception as e:
    print(f"ERROR: could not verify pin token: {e}", file=sys.stderr)
    sys.exit(1)
if scopes.strip():
    print("ERROR: pin token is a classic PAT (X-OAuth-Scopes present); use a fine-grained PAT scoped to ddvnguyen/hydra_vortex with Contents + Pull requests: write", file=sys.stderr)
    sys.exit(1)
if not (d.get("permissions") or {}).get("push"):
    print("ERROR: pin token lacks write access to ddvnguyen/hydra_vortex (needs Contents + Pull requests: write)", file=sys.stderr)
    sys.exit(1)
PY
  then
    return 1
  fi
}

# Pushes a branch to ddvnguyen/hydra_vortex using the fine-grained PAT without
# putting the token in argv or the URL. Uses GIT_ASKPASS inside the checkout.
hydra_git_push_branch() {
  local checkout="$1" branch="$2"
  local askpass="$checkout/.git/hydra-pin-askpass.$$"
  cat > "$askpass" <<'SH'
#!/bin/sh
case "$1" in
  *Username*) printf '%s\n' 'x-access-token' ;;
  *Password*) printf '%s\n' "$HYDRA_PIN_WRITE_TOKEN" ;;
esac
SH
  chmod 700 "$askpass"
  local rc=0
  (
    cd "$checkout" || exit 1
    GIT_ASKPASS="$askpass" GIT_TERMINAL_PROMPT=0 \
      HYDRA_PIN_WRITE_TOKEN="$HYDRA_PIN_WRITE_TOKEN" \
      git push "https://github.com/ddvnguyen/hydra_vortex.git" "HEAD:refs/heads/$branch"
  ) || rc=$?
  rm -f "$askpass"
  return "$rc"
}

# Opens the pin PR through the GitHub API with the fine-grained PAT. Never
# falls back to the host's gh login.
hydra_create_pin_pr() {
  local branch="$1" ref="$2" image_tag="$3" body="$4"
  HYDRA_PIN_BRANCH="$branch" HYDRA_PIN_REF="$ref" HYDRA_PIN_IMAGE_TAG="$image_tag" \
    HYDRA_PIN_PR_BODY="$body" HYDRA_PIN_TOKEN="$HYDRA_PIN_WRITE_TOKEN" python3 - <<'PY'
import json, os, sys, urllib.error, urllib.request
token = os.environ["HYDRA_PIN_TOKEN"]
payload = {
    "title": "chore: pin llama-engine OCI image (hydra-deploy-heads)",
    "head": os.environ["HYDRA_PIN_BRANCH"],
    "base": "main",
    "body": os.environ["HYDRA_PIN_PR_BODY"],
}
req = urllib.request.Request(
    "https://api.github.com/repos/ddvnguyen/hydra_vortex/pulls",
    data=json.dumps(payload).encode(),
    headers={
        "Authorization": f"Bearer {token}",
        "Accept": "application/vnd.github+json",
        "Content-Type": "application/json",
        "User-Agent": "hydra-deploy-heads",
    },
    method="POST",
)
try:
    with urllib.request.urlopen(req, timeout=30) as r:
        d = json.load(r)
    print(f"Created pin PR: {d.get('html_url', '(no url)')}")
except urllib.error.HTTPError as e:
    print(f"ERROR: GitHub PR create failed (HTTP {e.code}): {e.read().decode()[:500]}", file=sys.stderr)
    sys.exit(1)
except Exception as e:
    print(f"ERROR: could not create pin PR: {e}", file=sys.stderr)
    sys.exit(1)
PY
}
