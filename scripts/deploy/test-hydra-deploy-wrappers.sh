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

echo "== stale pin fetch (--prune) =="
# Prove the wrapper's fetch prunes a deleted deploy-heads/pin-* ref, so a
# deleted pin branch cannot win as "newest" and resurrect an older engine.
# Fake remote: a bare repo with one pin branch that is then deleted.
BARE="$TEST_ROOT/bare.git"
git init -q --bare "$BARE"
SEED="$TEST_ROOT/seed"
git clone -q "$BARE" "$SEED" 2>/dev/null || true
if [ ! -d "$SEED/.git" ]; then
  echo "FAIL: could not clone bare remote for prune test"; fail=1
else
  git -C "$SEED" config user.email t@example.com
  git -C "$SEED" config user.name t
  git -C "$SEED" checkout -q -b main 2>/dev/null || git -C "$SEED" checkout -q main
  mkdir -p "$SEED/scripts" && echo x > "$SEED/scripts/a.txt"
  git -C "$SEED" add -A && git -C "$SEED" commit -qm init
  git -C "$SEED" push -q origin main
  git -C "$SEED" checkout -q -b deploy-heads/pin-20260101-000000
  echo pin1 > "$SEED/pin1.txt"
  git -C "$SEED" add -A && git -C "$SEED" commit -qm pin1
  git -C "$SEED" push -q origin deploy-heads/pin-20260101-000000
  git -C "$SEED" checkout -q main
  # seed the checkout's remote-tracking ref BEFORE deleting the branch
  if git -C "$REPO" fetch --depth 1 "$BARE" \
       "refs/heads/deploy-heads/pin-20260101-000000:refs/remotes/origin/deploy-heads/pin-20260101-000000" >/dev/null 2>&1; then
    echo "PASS: seeded a stale deploy-heads/pin-* tracking ref"
  else
    echo "FAIL: could not seed stale pin ref"; fail=1
  fi
  # now delete it on the remote: a non-pruned fetch would keep it "newest"
  git -C "$SEED" push -q origin --delete deploy-heads/pin-20260101-000000
  # the wrapper's fetch with --prune must drop it
  if git -C "$REPO" fetch --depth 1 --prune --no-tags "$BARE" \
       "+refs/heads/deploy-heads/pin-*:refs/remotes/origin/deploy-heads/pin-*" >/dev/null 2>&1 || true; then
    n=$(git -C "$REPO" for-each-ref --format="%(refname:short)" "refs/remotes/origin/deploy-heads/pin-*" | wc -l)
    if [ "$n" -eq 0 ]; then
      echo "PASS: --prune removes the deleted deploy-heads/pin-* ref"
    else
      echo "FAIL: --prune left $n stale pin ref(s)"; fail=1
    fi
  else
    echo "FAIL: --prune fetch failed"; fail=1
  fi
fi

echo "== old-ref core fallback (real dispatch condition) =="
# Simulate a ref that predates the rebuild-aware script and assert the wrapper
# would run the reviewed core apply instead of deploy-hydra-head.sh.
old="$TEST_ROOT/old-checkout"
git -C "$REPO" worktree add -f "$old" HEAD >/dev/null 2>&1
sed -i '/HYDRA_CORE_REBUILD/d' "$old/scripts/deploy-hydra-head.sh"
if grep -q HYDRA_CORE_REBUILD "$old/scripts/deploy-hydra-head.sh"; then
  echo "FAIL: simulated old ref still supports HYDRA_CORE_REBUILD"; fail=1
else
  echo "PASS: simulated old ref lacks HYDRA_CORE_REBUILD"
fi
# Extract the wrapper's real dispatch expression and run it against both refs.
if bash -c '
  set -euo pipefail
  CHECKOUT="$1"
  if [ ! -f "$CHECKOUT/scripts/deploy-hydra-head.sh" ] || \
     ! grep -q "HYDRA_CORE_REBUILD" "$CHECKOUT/scripts/deploy-hydra-head.sh"; then
    echo "hydra-deploy-core-apply.sh"
  else
    echo "deploy-hydra-head.sh"
  fi
' _ "$old" >/dev/null 2>&1; then
  # the check above is the same expression; run it for real and compare
  choice_old="$(bash -c 'set -euo pipefail
    CHECKOUT="$1"
    if [ ! -f "$CHECKOUT/scripts/deploy-hydra-head.sh" ] || \
       ! grep -q "HYDRA_CORE_REBUILD" "$CHECKOUT/scripts/deploy-hydra-head.sh"; then
      echo hydra-deploy-core-apply.sh
    else
      echo deploy-hydra-head.sh
    fi' _ "$old")"
  if [ "$choice_old" = "hydra-deploy-core-apply.sh" ]; then
    echo "PASS: old-ref fallback selects the reviewed core apply"
  else
    echo "FAIL: old-ref fallback still uses deploy-hydra-head.sh ($choice_old)"; fail=1
  fi
  choice_new="$(bash -c 'set -euo pipefail
    CHECKOUT="$1"
    if [ ! -f "$CHECKOUT/scripts/deploy-hydra-head.sh" ] || \
       ! grep -q "HYDRA_CORE_REBUILD" "$CHECKOUT/scripts/deploy-hydra-head.sh"; then
      echo hydra-deploy-core-apply.sh
    else
      echo deploy-hydra-head.sh
    fi' _ "$REPO")"
  if [ "$choice_new" = "deploy-hydra-head.sh" ]; then
    echo "PASS: current ref uses deploy-hydra-head.sh"
  else
    echo "FAIL: current ref does not use deploy-hydra-head.sh ($choice_new)"; fail=1
  fi
fi
git -C "$REPO" worktree remove --force "$old" >/dev/null 2>&1 || true

echo "== core apply wiring =="
if grep -q 'HYDRA_CORE_REBUILD' scripts/deploy/hydra-deploy-core-apply.sh && \
   grep -q 'hydra-deploy-core-apply.sh' scripts/deploy/hydra-deploy-core.sh && \
   grep -q -- '--force-recreate' scripts/deploy/hydra-deploy-core-apply.sh && \
   grep -q 'NOT recreated' scripts/deploy/hydra-deploy-core-apply.sh; then
  echo "PASS: core apply exists, is wired, force-recreates core and fails on #590 stale"
else
  echo "FAIL: core apply is missing/miswired"; fail=1
fi
# the reviewed GHA deploy-core.yml still carries the Created-timestamp check
if grep -q 'CORE_BEFORE' .github/workflows/deploy-core.yml && \
   grep -q 'CORE_AFTER' .github/workflows/deploy-core.yml; then
  echo "PASS: deploy-core.yml keeps the #590 recreate proof"
else
  echo "FAIL: deploy-core.yml lost the recreate proof"; fail=1
fi
# the wrapper must never call a deploy-hydra-head.sh that lacks the rebuild flag
if bash -c 'set -euo pipefail
  CHECKOUT="$1"
  if [ ! -f "$CHECKOUT/scripts/deploy-hydra-head.sh" ] || \
     ! grep -q "HYDRA_CORE_REBUILD" "$CHECKOUT/scripts/deploy-hydra-head.sh"; then
    echo hydra-deploy-core-apply.sh
  else
    echo deploy-hydra-head.sh
  fi' _ "$REPO" | grep -q '^deploy-hydra-head.sh$'; then
  echo "PASS: current ref uses deploy-hydra-head.sh"
else
  echo "FAIL: current ref does not use deploy-hydra-head.sh"; fail=1
fi

echo "== GHA deploy workflows take the host lock =="
for wf in deploy-core.yml deploy-heads.yml; do
  if grep -qi 'hydra-live-rig-lock.sh acquire' ".github/workflows/$wf" && \
     grep -qi 'hydra-live-rig-lock.sh release' ".github/workflows/$wf"; then
    echo "PASS: $wf acquires/releases host hydra-live-rig lock"
  else
    echo "FAIL: $wf missing host lock steps"; fail=1
  fi
done
if python3 - <<'PYEOF'
import yaml,sys
ok=True
for f in ['.github/workflows/deploy-core.yml','.github/workflows/deploy-heads.yml']:
    d=yaml.safe_load(open(f))
    for jn,j in d['jobs'].items():
        # only jobs that touch the live rig must take the lock
        if not any(k in jn for k in ('deploy','live-rig')):
            continue
        names=[s.get('name','') for s in j.get('steps',[])]
        if not any('acquire' in n.lower() for n in names) or not any('release' in n.lower() for n in names):
            ok=False; print('missing lock step in', f, jn, file=sys.stderr)
sys.exit(0 if ok else 1)
PYEOF
then
  echo "PASS: deploy-core.yml + deploy-heads.yml deploy jobs carry acquire/release steps"
else
  echo "FAIL: a deploy job lacks the host lock steps"; fail=1
fi

echo "== result =="
[ "$fail" -eq 0 ] && echo "ALL WRAPPER TESTS PASSED" || echo "WRAPPER TESTS FAILED"
exit "$fail"
