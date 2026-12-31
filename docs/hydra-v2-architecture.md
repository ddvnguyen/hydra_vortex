# Hydra V2 Architecture & Execution Plan

**Status:** Active (Phase 1 POC-1 passed on `main`; Phase 1.5 hardening & Basalt adapter in progress; Phase 2 planned)  
**Supersedes:** Hydra V1 Store-mediated KV & forked `llama-server` design (preserved in [`docs/architecture.md`](architecture.md) and sibling V1 docs in `docs/`)  
**Related:** [`docs/v1-epics-retrospective-for-v2.md`](v1-epics-retrospective-for-v2.md) · [`docs/poc1-p100-rig-manifest.md`](poc1-p100-rig-manifest.md) · [`PROJECT_STATUS.md`](../PROJECT_STATUS.md)

---

## 1. Motivation & Design Principles

Hydra V1 validated heterogeneous multi-CUDA pooling (`sm_60` Tesla P100, `sm_86` RTX 3060, `sm_120` RTX 5060 Ti) and cross-GPU KV migration, but hit three scaling walls:

1. **Centralized KV movement bottleneck:** Copying 800 MB–2 GB KV blobs through `Hydra.Core` / Store on every turn saturated RAM and network bandwidth.
2. **Internal HTTP/JSON/SSE overhead:** Localhost HTTP between `Hydra.Head` and inference engines added latency, serialization cost, and fragile disconnect propagation.
3. **Custom fork maintenance rot:** Maintaining dozens of custom `ggml` / `llama-server` patches made tracking upstream `llama.cpp` unsustainable, while new local engines (**Strata**, **Basalt**) offered major speedups out of the box.

Hydra V2 restructures the system around four DeepInfer-inspired principles:
* **Zero-HTTP internal data & control plane:** Restrict HTTP strictly to the client edge (`Client ↔ Hydra.Core`).
* **Head-resident KV caches:** `Hydra.Core` stores metadata only and never touches KV tensor bytes.
* **Thin out-of-tree engine adapters:** Run unmodified upstream `libllama`, Strata, and Basalt behind a uniform local IPC boundary.
* **Asymmetric P/D scheduling:** Treat Prefill (compute/PCIe-bound) and Decode (memory-bandwidth-bound) as distinct scheduling problems.

---

## 2. Zero-HTTP Communication Layers

Internal traffic is split into three binary layers:

1. **Head ↔ Local Engine (Control & Token Stream) — Unix Domain Sockets (UDS) + Binary Framing:**
   * Persistent UDS connection using length-prefixed binary frames (`engines/common/hydra_ipc.h`).
   * Sends tokenized prompts, sampling parameters, and slot/prefix commands directly; streams raw token IDs / UTF-8 frames back with sub-millisecond overhead and immediate per-request abort.
2. **Head ↔ Local Engine (Bulk KV & State) — POSIX Shared Memory (`shm_open` / `memfd_create`):**
   * Mirrors DeepInfer's shared-memory swap-in pattern: pass file descriptors over UDS (`SCM_RIGHTS`) so engines read/write KV blocks directly against a shared RAM ring buffer without socket copies.
3. **Core ↔ Head & Head ↔ Head (Network) — Binary TCP:**
   * **Core ↔ Head:** Persistent multiplexed binary TCP stream carrying only compact control messages (`HEAD_REGISTER`, `HEAD_HEARTBEAT`, `EXEC`, `SLOT_EVICT`, prefix-hash updates).
   * **Head ↔ Head (Phase 2 P→D KV transfer):** Direct peer-to-peer binary TCP socket reading straight from the source Head's shared-memory KV buffer — **0 MB** traverses `Hydra.Core`.

---

## 3. Head-Resident KV Cache & Metadata-Only `Hydra.Core`

Implemented under `src/core/Hydra.Core/V2/`:

* **In-memory `PrefixDirectory`:** Maps `(CompatTuple, block_hash) → [head_id, slot_id, last_used_ts]` using chained fixed-size token blocks (`BlockHashChain`, e.g., 128 tokens). `AffinityRouter` matches the longest cached prefix in microseconds over metadata alone before routing by Head affinity (Phase 1) or triggering a direct peer `PULL_KV` (Phase 2).
* **Strict `CompatTuple` isolation:** Every directory key encodes `(engine_type, engine_version, model_quant_id, kv_quant_format, block_size)`. Because `llama.cpp` (GGUF KV), Strata, and Basalt (`.basalt` + int8 KV) use different internal layouts, raw KV reuse is never attempted across mismatched tuples; incompatible peers fall back to affinity routing, `HKV-1` transcoding (Phase 2), or suffix recompute.
* **Soft-hint eviction:** Heads publish prefix hashes asynchronously at fixed block boundaries and may evict slots locally under VRAM pressure (`SLOT_EVICT`) without blocking on Core. On a miss, the Head recomputes only the missing suffix.
* **Bounded suffix replay for hybrid SSM/SWA models:** For hybrid recurrent/MoE architectures (e.g., Qwen3.5/Qwen3.6/Qwen4 MoE), persistent attention KV blocks are separated from ephemeral recurrent/sliding-window state. If ephemeral state is lost on eviction or migration, the engine backs off one block (128 tokens + margin) and replays only that bounded suffix instead of re-prefilling the entire prompt.

---

## 4. Cross-Engine Adapter Architecture (`libllama`, Strata, Basalt)

* **Centralized protocol & tokenization at `Hydra.Core`:** OpenAI/Anthropic translation, chat templating, canonical block hashing, and streaming SSE output live in `Hydra.Core` (`IV2Tokenizer` / `VocabLlamaTokenizer`). Heads act as thin token executors. Where a `.basalt` pack bundles its own chat template/tokenizer, startup runs a lightweight golden-prompt check to guarantee parity.
* **Capability manifest on `HEAD_REGISTER`:** Each Head advertises:
  * `engine`: `llama.cpp` | `strata` | `basalt`
  * `transport`: `uds+shm` | `native-pipe`
  * `kv_capabilities`: `local_prefix_only` (day-one affinity routing with zero upstream patches) vs. `peer_kv_pull`
  * `roles`: `prefill` | `decode` | `hybrid`
  * `hardware_profile`: GPU arch (`sm_60` / `sm_86` / `sm_120`), VRAM, supported quant formats, and active drafter (`mtp`, `dflash2`, `--spec`)
* **Engine wiring without heavy forks:**
  * **`llama.cpp` (`engines/llama-shim/`):** Thin C++ sidecar linked against unmodified upstream `libllama` (`llama.h`), exposing multi-slot KV reuse, recurrent-state snapshots, sampling parameters, and per-request abort over UDS+shm.
  * **Strata & Basalt:** Bypass Python HTTP wrappers (`serve/server.py`) and drive the native C++ binaries (`strata`, `basalt --serve`) over their native worker pipe/IPC via Head adapters (`BasaltPipeAdapter`, `HYDR-19`).

---

## 5. Phase 2: Cross-Backend `HKV-1` & Asymmetric P/D Scheduling

### 5.1 `HKV-1` Cross-Backend KV Interchange
1. **Standardized non-rotated KV modes first:** Configure participating Heads on non-rotated `fp16` / `q8_0` / `int8` / `fp8` KV formats before tackling rotated formats (e.g., Strata Hadamard `q4u32`).
2. **Canonical binary header (`engines/common/hkv1`):** Fixed header carrying `model_arch_hash`, `tokenizer_hash`, `n_layers`, `n_kv_heads`, `head_dim`, `rope_type`, `dtype`, `token_range`, and `is_hybrid_flag`, plus SIMD `q8_0`/`int8`/`fp8 ↔ fp16` conversion kernels.
3. **Direct Head-to-Head `PULL_KV`:** Core sends `PULL_KV(peer_addr, transfer_token, block_hashes, format=HKV1)` to Decode Head B; Head B streams directly from Prefill Head A's `shm` buffer over raw TCP, imports the blocks, and runs bounded 128-token replay if hybrid.
4. **Distributional parity gate:** Same-session paired golden-prompt harness verifying **teacher-forced KL divergence < 0.05** across `llama.cpp ↔ Strata` and `GGUF ↔ .basalt` handoffs.

### 5.2 Asymmetric P/D Scheduling
* **Pull for Prefill:** Prefill Heads pull work just before completing their current step, overlapping prompt prep with GPU compute. Prefill queues are bucketed by context length (`<16K`, `16–64K`, `64–256K+`) with time-budget costing so long prompts do not stall short ones. Prefill Heads can safely run larger `-ub` (`4096`/`8192`) for a config-only `1.4–1.6×` prefill gain (see [`docs/v1-epics-retrospective-for-v2.md`](v1-epics-retrospective-for-v2.md#5-epic811-strata-gap-analysis-docs-only--consumer-pcie-reality-check)).
* **2D Push for Decode:** Core pushes decode work balancing **both** active request count (MoE weight-read amortization) **and** total active KV length (attention memory bandwidth).
* **Concurrency-aware speculative drafting:** Dynamically shrink draft lengths (`mtp` / `dflash2` / `--spec`) as Decode Head batch concurrency rises.

---

## 6. Phased Delivery Plan

| Phase | Deliverables | Exit Criteria |
| :--- | :--- | :--- |
| **Phase 1 (POC-1)** *(Done)* | `hydra_ipc.h`, `llama-shim` (4 KV slots + recurrent snapshots + abort), `PrefixDirectory`, `AffinityRouter`, `V2HeadRegistry`, dual-Head live soak (`HYDR-9`) | Zero internal HTTP; dual-Head live traffic + prefix reuse + dead-engine eviction verified on `main` |
| **Phase 1.5 (Hardening)** *(In Progress)* | Head auto-reconnect, `SLOT_EVICT` & slot scaling, zero-HTTP OTLP (`HYDR-20`); `BasaltPipeAdapter` + multi-engine V2 routing (`HYDR-19`); RTX 5060 Ti Basalt shadow gate (`HYDR-21`) | Clean Head reconnect without slot leaks; Basalt and `libllama` Heads co-scheduled under one `Hydra.Core` |
| **Phase 2 (Cross-Backend & P/D)** *(Planned)* | `HKV-1` codec, direct P2P `PULL_KV`, KL parity bench, Pull-Prefill + 2D-Push-Decode scheduler, concurrency-aware drafting | 16K–32K cross-backend handoff with `KL < 0.05`, faster than target re-prefill, `0 MB` KV through Core |
