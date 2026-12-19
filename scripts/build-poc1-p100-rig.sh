#!/usr/bin/env bash
# Reproducible, provenance-pinned sm_60 llama-server build for the Hydra V2
# POC-1 integration gate (HYDR-13 item 2). Run from the repo root on the RTX
# host. Heavy artifacts go to /mnt/WorkDisk (never /mnt/workspace).
#
# Source of truth for the pins/flags: docs/poc1-p100-rig-manifest.md
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="${BUILD_DIR:-/mnt/WorkDisk/hydr13-item2/build_sm60}"
CUDA_ROOT="${CUDA_ROOT:-/opt/software/cuda/12.9}"
HOST_CXX="${HOST_CXX:-/usr/bin/g++-14}"
JOBS="${JOBS:-6}"

PIN_LLAMA_CPP=5fff128451d7603857597ee1fc18ac1dfb90f148
PIN_IK_LLAMA_CPP=8337e4cd3861406fc04e0854b1409cd1b027fbc9

echo "==> Init submodules at pinned commits"
git -C "$REPO_ROOT" submodule update --init src/llama-cpp src/ik-llama-cpp
for pin in "src/llama-cpp:$PIN_LLAMA_CPP" "src/ik-llama-cpp:$PIN_IK_LLAMA_CPP"; do
  path="${pin%%:*}"; want="${pin##*:}"
  got="$(git -C "$REPO_ROOT/$path" rev-parse HEAD)"
  [ "$got" = "$want" ] || { echo "ERROR: $path at $got, expected $want"; exit 1; }
  echo "    $path @ $got"
done

# CUDA 12.9 rejects GCC 15; GCC 14 is the highest supported host compiler.
"$CUDA_ROOT/bin/nvcc" -ccbin "$HOST_CXX" -arch=sm_60 /dev/null -o /dev/null 2>/dev/null || true

echo "==> Configure clean upstream sm_60 build ($BUILD_DIR)"
cmake -S "$REPO_ROOT/src/llama-cpp" -B "$BUILD_DIR" -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_CUDA_ARCHITECTURES=60 \
  -DCMAKE_CUDA_COMPILER="$CUDA_ROOT/bin/nvcc" \
  -DCMAKE_CUDA_HOST_COMPILER="$HOST_CXX" \
  -DCUDAToolkit_ROOT="$CUDA_ROOT" \
  -DGGML_CUDA=ON -DGGML_CUDA_FORCE_CUBLAS=ON -DGGML_CUDA_FORCE_MMQ=OFF \
  -DGGML_CUDA_FA_ALL_QUANTS=OFF \
  -DGGML_NATIVE=ON -DGGML_RPC=ON -DGGML_NVML=ON \
  -DCMAKE_BUILD_RPATH='$ORIGIN' -DCMAKE_INSTALL_RPATH='$ORIGIN' \
  -DBUILD_SHARED_LIBS=ON -DLLAMA_BUILD_TESTS=OFF -DLLAMA_BUILD_EXAMPLES=OFF \
  -DCMAKE_INTERPROCEDURAL_OPTIMIZATION=ON

echo "==> Build llama-server"
cmake --build "$BUILD_DIR" --target llama-server -j"$JOBS"

echo "==> Verify"
"$BUILD_DIR/bin/llama-server" --version
echo "PASS: clean sm_60 llama-server at $BUILD_DIR/bin/llama-server"
