# POC-1 P100 rig build manifest (HYDR-13 item 2)

This is the provenance record for the P100 leg of the Hydra V2 POC-1 integration
gate (HYDR-9 exit criterion 3: "clean, unmodified upstream libllama build"). It
replaces the Dec-17 manual smoke shim at `/home/vm1/hydra-sm60/`
(`llama_shim.cpp`, `p100_smoke.cpp`, `llama_inc.tar.gz` — no git hash, predates
`engines/llama-shim/`) as the rig's source of truth.

Rebuild with `bash scripts/build-poc1-p100-rig.sh` from the repo root on the RTX
host. Heavy artifacts go under `/mnt/WorkDisk`, never `/mnt/workspace`.

## Source pins

| Component | Pinned commit | Description |
|---|---|---|
| hydra_vortex (manifest branch) | `2b9e8616ddb5e6b971ce4d90a6916c283857e111` | `origin/main` at build time (PR #836 merge) |
| `src/llama-cpp` (ggml-org/llama.cpp) | `5fff128451d7603857597ee1fc18ac1dfb90f148` | `b10549-6-g5fff12845`, "test: make the FA V-is-view-of-K case a test case parameter (#27394)" |
| `src/ik-llama-cpp` (ikawrakow/ik_llama.cpp) | `8337e4cd3861406fc04e0854b1409cd1b027fbc9` | `t0002-1026-g8337e4cd`, "Fix Qwen35+ MTP (#2322)" |

Both submodules are initialized at exactly these gitlinks with **no local
patches** (`git -C <path> status --porcelain` is empty). The sm_60 binary is
built only from the clean `src/llama-cpp` tree; `src/ik-llama-cpp` is pinned and
recorded for provenance, not compiled into this rig.

## Toolchain

- CUDA 12.9, `nvcc` 12.9.86 (`/opt/software/cuda/12.9/bin/nvcc`)
- Host C++ `/usr/bin/g++-14` (14.3.0) — CUDA 12.9 rejects GCC 15
- CMake 4.2.3, Ninja 1.13.0, ccache, `-j6`
- Release, shared libs, LTO (`CMAKE_INTERPROCEDURAL_OPTIMIZATION=ON`)

## Exact configure and build

```bash
cmake -S src/llama-cpp -B /mnt/WorkDisk/hydr13-item2/build_sm60 -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_CUDA_ARCHITECTURES=60 \
  -DCMAKE_CUDA_COMPILER=/opt/software/cuda/12.9/bin/nvcc \
  -DCMAKE_CUDA_HOST_COMPILER=/usr/bin/g++-14 \
  -DCUDAToolkit_ROOT=/opt/software/cuda/12.9 \
  -DGGML_CUDA=ON -DGGML_CUDA_FORCE_CUBLAS=ON -DGGML_CUDA_FORCE_MMQ=OFF \
  -DGGML_CUDA_FA_ALL_QUANTS=OFF \
  -DGGML_NATIVE=ON -DGGML_RPC=ON -DGGML_NVML=ON \
  -DCMAKE_BUILD_RPATH='$ORIGIN' -DCMAKE_INSTALL_RPATH='$ORIGIN' \
  -DBUILD_SHARED_LIBS=ON -DLLAMA_BUILD_TESTS=OFF -DLLAMA_BUILD_EXAMPLES=OFF \
  -DCMAKE_INTERPROCEDURAL_OPTIMIZATION=ON
cmake --build /mnt/WorkDisk/hydr13-item2/build_sm60 --target llama-server -j6
/mnt/WorkDisk/hydr13-item2/build_sm60/bin/llama-server --version
```

`CMAKE_CUDA_COMPILER` / `CUDAToolkit_ROOT` are set explicitly to avoid the
known CMake cache cross-contamination with the 13.2 RTX toolchains.

## Outputs and staging

Build output: `/mnt/WorkDisk/hydr13-item2/build_sm60/bin/` — 16 KiB `llama-server`
launcher plus shared libs (`libggml-cuda.so.0.20.2` 44 MB,
`libllama-server-impl.so` 7.0 MB, `libllama.so.0.1.2` 4.2 MB, …; 64 MB total).
`llama-server --version` → `version: 0.1.2-dev (build 10555, commit 5fff12845)`.
SHA-256: `llama-server` `f173c1e4d64ba2a1fa46ecda80ec44f59a9e52117cdec07e54ec7e61a6afe3fe`,
`libggml-cuda.so.0.20.2` `cb109b1971fc5fc301e127bdd9ea3741e5c10882cd1ec1a4afb3b58a319044e7`,
`libllama-server-impl.so` `329a7133dbef7f999b1852566daa9181bb2a310df64544261aa841f38c6b9a81`.

Staged on the VM at
`/opt/software/llama-cpp-hydra-sm60/hydr13-poc1-5fff1284/` (new versioned path —
the existing `hydra-sm60/` tree is untouched), with a `MANIFEST.txt` beside the
binaries. A reproducible tarball is kept at
`p100-rig/llama-sm60-5fff12845.tar.gz` on the build host. On the VM,
`ldd libggml-cuda.so.0.20.2` resolves `libcudart.so.12`, `libcublas(.Lt).so.12`
and `libnccl.so.2` with no missing libraries.

### Smoke evidence (P100, 2026-12-19, staged binary + `/mnt/kv_slots/Qwen3.5-9B-Q4_K_M.gguf`)

`llama-server -m … --host 127.0.0.1 --port 18086 --ctx-size 512 -ngl 99 --temp 0`:
health OK after ~20 s, model loaded in ~17 s, real completion returned
`tokens_predicted: 8`, GPU at 5561 MiB / 86% util, decode 33.53 tok/s
(prompt eval 66.39 tok/s). The smoke process was stopped after the request;
port 18086 is free again. This is an engine-level provisioning smoke — the V2
gate's "0 internal HTTP listeners" criterion is measured separately on the V2
control plane, not here.

## .NET provisioning on the P100 VM (192.168.122.21, `vm1`)

- `Microsoft.NETCore.App 10.0.16` installed at `~/.dotnet` via the official
  `dotnet-install.sh --runtime dotnet --channel 10.0` (verified with
  `~/.dotnet/dotnet --list-runtimes`). System ICU 78 and OpenSSL 3 are present.
- Self-contained fallback `Hydra.Head` published from commit
  `617c6a7bd99ea6dd5b43cf38d7e0b2ac708fe554` (PR #838 head — contains the
  item-1 0x50/0x51 dispatch fix) with
  `dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`.
  Staged at `/opt/software/hydra-v2-poc1/hydr13-617c6a7b/hydra-head/Hydra.Head`
  with a `MANIFEST.txt` beside it; the binary was executed on the VM to confirm
  it starts without a system dotnet install.
- Invocation: `Hydra.Head <coreHost> <corePort> <engineUdsPath> <headRpcUdsPath> [--vram-gib 16]`.

## Constraints observed

- GPU0 RTX 5060 Ti production basalt (`:8085`, host) untouched.
- RTX 3060 V1 rig (pid 3971, `:8089`) left running — reclaim is folded into the
  gate soak, not this provisioning step.
- P100 GGML-RPC server on `:50052` and the existing
  `/opt/software/llama-cpp-hydra-sm60/hydra-sm60/` tree left untouched; new
  artifacts use versioned paths.

## Caveats for the gate operator

- UDS endpoints are local to a machine/VM. A `Hydra.Head` running inside the
  P100 VM cannot use a host-side UDS path directly; the soak must either run
  both heads on the host (P100 engine via ggml-RPC) or provide a cross-VM
  transport bridge. This manifest provisions runtime availability, not that
  transport.
- The staged self-contained head is from the PR #838 head commit; regenerate it
  after item 1 merges if the gate pins a different commit.
