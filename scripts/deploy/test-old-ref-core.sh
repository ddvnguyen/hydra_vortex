#!/usr/bin/env bash
# usage (repo root): bash old-ref-test.sh   — ref=main (no PR files) must BUILD core from that ref
set -uo pipefail
R="$(mktemp -d -p /mnt/workspace/tmp)"; trap 'rm -rf "$R"' EXIT; mkdir -p "$R/bin" "$R/work"
git clone -q --bare . "$R/remote.git"
git -C "$R/remote.git" fetch -q "$PWD" '+refs/remotes/origin/main:refs/heads/main'
printf '#!/bin/sh\necho "podman $*" >> "%s/calls"\n[ "$1" = build ] && exit 1\nexit 0\n' "$R" > "$R/bin/podman"
for c in go sleep; do printf '#!/bin/sh\nexit 0\n' > "$R/bin/$c"; done
printf '#!/bin/sh\nexit 1\n' > "$R/bin/curl"; printf '#!/bin/sh\nexit 1\n' > "$R/bin/systemd-run"
chmod +x "$R"/bin/*
PATH="$R/bin:$PATH" HOME="$R" HYDRA_REPO_URL="$R/remote.git" HYDRA_WORK_ROOT="$R/work" HYDRA_HEAD_AUTH_TOKEN=stub \
  bash scripts/deploy/hydra-deploy-core.sh ref=main dry_run=0 > "$R/out" 2>&1
if grep -q '^podman build .*--target core' "$R/calls" 2>/dev/null; then echo PASS; else echo FAIL; tail -4 "$R/out"; exit 1; fi
