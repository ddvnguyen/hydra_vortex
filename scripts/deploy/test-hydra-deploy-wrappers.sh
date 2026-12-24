#!/usr/bin/env bash
# Local tests for the Hydra Komodo deploy wrappers (M-1103 slice 2).
# No live hydra deploy is performed; all wrapper invocations are dry runs.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
TEST_ROOT="$HERE/.wrapper-test-$$"
trap 'rm -rf "$TEST_ROOT"' EXIT
mkdir -p "$TEST_ROOT/work"
printf 'dummy-head-token\n' > "$TEST_ROOT/head-token"
chmod 600 "$TEST_ROOT/head-token"
printf 'dummy-pin-token\n' > "$TEST_ROOT/pin-token"
chmod 644 "$TEST_ROOT/pin-token"

export HYDRA_WORK_ROOT="$TEST_ROOT/work"
export HYDRA_HEAD_TOKEN_FILE="$TEST_ROOT/head-token"
export HYDRA_LIVE_RIG_LOCK="$TEST_ROOT/hydra-live-rig.lock"
export HYDRA_PIN_WRITE_TOKEN_FILE="$TEST_ROOT/no-pin-token"
unset HYDRA_HEAD_AUTH_TOKEN HYDRA_PIN_WRITE_TOKEN HYDRA_LIVE_RIG_LOCK_PIDFILE || true

fail=0
check() {
  local desc="$1"; shift
  if "$@"; then
    echo "PASS: $desc"
  else
    echo "FAIL: $desc"
    fail=1
  fi
}

cd "$REPO"
bash -n scripts/deploy/hydra-deploy-lib.sh scripts/deploy/hydra-deploy-core.sh \
  scripts/deploy/hydra-deploy-heads.sh scripts/deploy-hydra-head.sh \
  scripts/ci/hydra-live-rig-lock.sh
echo "PASS: shell syntax"

expect_rc() {
  local desc="$1" want="$2"; shift 2
  local rc=0
  "$@" >/dev/null 2>&1 || rc=$?
  if [ "$rc" = "$want" ]; then
    echo "PASS: $desc (rc=$rc)"
  else
    echo "FAIL: $desc (want rc=$want, got rc=$rc)"
    fail=1
  fi
}

expect_rc "core rejects PR ref" 2 bash scripts/deploy/hydra-deploy-core.sh --ref refs/pull/1/head --dry-run 1
expect_rc "core rejects bad dry_run" 2 bash scripts/deploy/hydra-deploy-core.sh --ref main --dry-run maybe
expect_rc "core rejects dropped arg" 2 bash scripts/deploy/hydra-deploy-core.sh --run-liverig true
expect_rc "heads rejects bad gpu" 2 bash scripts/deploy/hydra-deploy-heads.sh --gpu nope --dry-run 1
expect_rc "heads rejects tag with slash" 2 bash scripts/deploy/hydra-deploy-heads.sh --image-tag bad/tag --dry-run 1
expect_rc "heads rejects dropped arg" 2 bash scripts/deploy/hydra-deploy-heads.sh --model moe --dry-run 1
expect_rc "core fails closed without token file" 3 env HYDRA_HEAD_TOKEN_FILE="$TEST_ROOT/missing-token" bash scripts/deploy/hydra-deploy-core.sh --ref main --dry-run 1
chmod 644 "$TEST_ROOT/head-token"
expect_rc "core rejects 0644 token file" 3 bash scripts/deploy/hydra-deploy-core.sh --ref main --dry-run 1
chmod 600 "$TEST_ROOT/head-token"

expect_rc "pin loader rejects missing token" 1 bash -c 'source "$1"; hydra_load_pin_token' _ "$REPO/scripts/deploy/hydra-deploy-lib.sh"
expect_rc "pin loader rejects 0644 token file" 1 env HYDRA_PIN_WRITE_TOKEN_FILE="$TEST_ROOT/pin-token" bash -c 'source "$1"; hydra_load_pin_token' _ "$REPO/scripts/deploy/hydra-deploy-lib.sh"
expect_rc "core rejects nonexistent remote branch" 1 bash scripts/deploy/hydra-deploy-core.sh --ref no-such-branch-for-wrapper-test-xyz --dry-run 1

echo "== shared host lock =="
bash scripts/ci/hydra-live-rig-lock.sh acquire >/dev/null
expect_rc "helper refuses second acquire while held" 75 bash scripts/ci/hydra-live-rig-lock.sh acquire
expect_rc "core wrapper refuses while lock held" 75 bash scripts/deploy/hydra-deploy-core.sh --ref main --dry-run 1
bash scripts/ci/hydra-live-rig-lock.sh release
sleep 0.2
if bash scripts/ci/hydra-live-rig-lock.sh acquire >/dev/null; then
  echo "PASS: lock is free after release"
  bash scripts/ci/hydra-live-rig-lock.sh release
else
  echo "FAIL: lock still held after release"
  fail=1
fi

echo "== dry runs =="
out=""
if out="$(bash scripts/deploy/hydra-deploy-core.sh --ref main --dry-run 1 2>&1)" && [[ "$out" == *"DRY RUN"* ]]; then
  echo "PASS: core dry run"
else
  echo "FAIL: core dry run"; echo "$out"; fail=1
fi
if out="$(bash scripts/deploy/hydra-deploy-heads.sh --ref main --gpu all --image-tag current --dry-run 1 2>&1)" && [[ "$out" == *"DRY RUN"* ]]; then
  echo "PASS: heads dry run (current pins)"
else
  echo "FAIL: heads dry run (current pins)"; echo "$out"; fail=1
fi
if out="$(bash scripts/deploy/hydra-deploy-heads.sh --ref main --gpu rtx --image-tag 0.1.0-test --dry-run 1 2>&1)" && [[ "$out" == *"HYDRA_PIN_WRITE_TOKEN"* ]]; then
  echo "PASS: heads dry run (explicit image_tag, no token file required)"
else
  echo "FAIL: heads dry run (explicit image_tag)"; echo "$out"; fail=1
fi

echo "== static wiring checks =="
setup_body="$(awk '/^deploy_shared_setup\(\) \{/{f=1} f{print} f && /^\}/{exit}' scripts/deploy-hydra-head.sh)"
if [[ "$setup_body" == *"systemd-run --user --scope"* ]]; then
  echo "PASS: core setup runs inside systemd-run --user --scope"
else
  echo "FAIL: core setup is not systemd-scoped"; fail=1
fi
for wf in ci.yml test-live-rig.yml test-system.yml test-agent-workload.yml; do
  f=".github/workflows/$wf"
  if grep -q 'hydra-live-rig-lock.sh acquire' "$f" && grep -q 'hydra-live-rig-lock.sh release' "$f"; then
    echo "PASS: $wf takes/releases host hydra-live-rig lock"
  else
    echo "FAIL: $wf missing host lock steps"; fail=1
  fi
done

echo "== result =="
[ "$fail" -eq 0 ] && echo "ALL WRAPPER TESTS PASSED" || echo "WRAPPER TESTS FAILED"
exit "$fail"
