# Hydra V2 (`hydra_vortex`)

**Zero-HTTP, Head-resident-KV distributed multi-GPU LLM inference system.** Hydra V2 coordinates heterogeneous CUDA GPUs (`sm_60` Tesla P100, `sm_86` RTX 3060, `sm_120` RTX 5060 Ti) behind a single OpenAI-compatible API — keeping KV caches resident on GPU Heads, eliminating internal HTTP hops, and running unmodified upstream inference engines (`libllama`, Strata, Basalt) via thin UDS + POSIX shared-memory adapters.

> **Looking for V1 design docs?** All Hydra V1 architecture, routing, Store, and milestone documents remain preserved in [`docs/`](docs/) (see [V1 Design Documents](#v1-design-documents-preserved)). For what V1 tried and what carries forward into V2, see [`docs/v1-epics-retrospective-for-v2.md`](docs/v1-epics-retrospective-for-v2.md).

---

## Why Hydra V2?

Hydra V1 proved heterogeneous multi-CUDA pooling and cross-GPU KV migration, but hit three structural bottlenecks:
1. **Store-mediated KV bottleneck:** Moving 800 MB–2 GB KV blobs through `Hydra.Core` / Store on every turn saturated memory and network bandwidth.
2. **Internal HTTP overhead:** Localhost HTTP/JSON/SSE hops between `Hydra.Head` and local engines added latency, serialization overhead, and fragile stream cancellation.
3. **Custom fork maintenance rot:** Carrying dozens of custom patches on top of `llama.cpp` made upstream rebases costly for marginal gains.

Hydra V2 solves all three with a DeepInfer-inspired redesign:

| Layer | Hydra V1 (Legacy) | Hydra V2 (Current) |
| :--- | :--- | :--- |
| **Head ↔ Engine IPC** | Localhost HTTP/SSE to forked `llama-server` | **Unix Domain Sockets (UDS) binary framing + POSIX `shm`** (`engines/common/hydra_ipc.h`) |
| **KV Cache Ownership** | Moved through / stored centrally at `Hydra.Core` Store | **Head-resident KV**; Core holds metadata-only `PrefixDirectory` + `CompatTuple` |
| **Inference Engines** | Custom `llama.cpp` fork | **Thin out-of-tree adapters** over unmodified upstream `libllama`, **Strata**, and **Basalt** |
| **P/D Split & Scheduling** | Symmetric routing; Store-mediated KV handoff | **Direct Head-to-Head `HKV-1` KV transfer**, Pull-Prefill + 2D-Push-Decode, adaptive drafting |
| **Protocol Boundary** | Mixed HTTP/RPC across tiers | **HTTP strictly at the outer edge** (`Client ↔ Hydra.Core`); binary RPC / UDS+shm internally |

---

## Architecture (V2)

```text
                      OpenAI HTTP/SSE (Client Edge ONLY)
                                      │
                   ┌──────────────────▼──────────────────┐
                   │          Hydra.Core (C#)            │
                   │  OpenAI API · Tokenizer · Hashing   │
                   │  PrefixDirectory (metadata-only)    │
                   │  V2HeadRegistry · AffinityRouter    │
                   │  V2SchedulerService                 │
                   └──────────────────┬──────────────────┘
                                      │ Binary TCP Control Plane
                                      │ (HEAD_REGISTER / HEARTBEAT / EXEC / SLOT_EVICT)
            ┌─────────────────────────┼─────────────────────────┐
            │                         │                         │
   ┌────────▼────────┐       ┌────────▼────────┐       ┌────────▼────────┐
   │  Hydra Head     │       │  Hydra Head     │       │  Hydra Head     │
   │  (Go) — GPU 0   │◄─────►│  (Go) — GPU 1   │◄─────►│  (Go) — P100 VM │
   │  RTX 5060 Ti    │  P2P  │  RTX 3060       │  P2P  │  Tesla P100     │
   │  sm_120         │ HKV-1 │  sm_86          │ HKV-1 │  sm_60          │
   └────────┬────────┘       └────────┬────────┘       └────────┬────────┘
            │ UDS + POSIX shm         │ UDS + POSIX shm         │ UDS + POSIX shm
   ┌────────▼────────┐       ┌────────▼────────┐       ┌────────▼────────┐
   │ Engine Adapter  │       │ Engine Adapter  │       │ Engine Adapter  │
   │ llama-shim /    │       │ llama-shim /    │       │ llama-shim      │
   │ Basalt / Strata │       │ Strata          │       │ (upstream       │
   │ (Head-res. KV)  │       │ (Head-res. KV)  │       │  libllama)      │
   └─────────────────┘       └─────────────────┘       └─────────────────┘
```

### Core V2 Components
* **`src/core/Hydra.Core/V2/` (C#):**
  * `PrefixDirectory` & `BlockHashChain` — in-memory metadata-only prefix index keyed by `(CompatTuple, block_hash) → (head_id, slot_id, last_used_ts)`. Zero KV bytes ever touch `Hydra.Core`.
  * `CompatTuple` — strict compatibility key `(engine_type, engine_version, model_quant_id, kv_quant_format, block_size)` preventing invalid KV reuse across mismatched engines or quants.
  * `V2HeadRegistry`, `V2HeadControl`, `AffinityRouter`, `V2SchedulerService` — Head lifecycle, in-flight slot leases, longest-prefix affinity routing, and streamed `EXEC` dispatch.
  * `IV2Tokenizer` / `VocabLlamaTokenizer` — central chat templating and tokenization at the coordinator edge.
* **`src/head/` (Go):** Per-GPU node agent managing local engine processes, UDS+shm IPC, binary RPC control plane (`HEAD_REGISTER`, `HEAD_HEARTBEAT`, `EXEC`), and engine-readiness gating.
* **`engines/` (C++):**
  * `engines/common/hydra_ipc.h` — shared UDS binary framing + POSIX `shm` protocol header.
  * `engines/llama-shim/` — thin C++ shim over unmodified upstream `libllama` with multi-slot KV reuse, recurrent-state snapshots, sampling parameters, and per-request abort.

---

## Roadmap & Current Status

| Phase | Scope | Status |
| :--- | :--- | :--- |
| **Phase 1 (POC-1)** | Zero-HTTP UDS+shm `llama-shim`, Head-resident KV, metadata-only `PrefixDirectory`, dual-Head live soak (`HYDR-9`) | **Passed & merged on `main`** |
| **Phase 1.5 (Hardening & Multi-Engine)** | Head auto-reconnect, `SLOT_EVICT`/slot scaling, zero-HTTP OTLP (`HYDR-20`), `BasaltPipeAdapter` + multi-engine V2 routing (`HYDR-19`), RTX 5060 Ti Basalt shadow gate (`HYDR-21`) | **In progress** |
| **Phase 2 (Cross-Backend `HKV-1` & P/D)** | `HKV-1` binary KV interchange codec, direct Head-to-Head P2P KV transfer, golden-prompt KL parity gate (`KL < 0.05`), Pull-Prefill / 2D-Push-Decode scheduler, concurrency-aware drafting | **Planned** |

See [`PROJECT_STATUS.md`](PROJECT_STATUS.md) for live hardware measurements, gate results, and active milestones.

---

## Documentation

### Hydra V2 (Current Design)
* [`docs/hydra-v2-architecture.md`](docs/hydra-v2-architecture.md) — Full V2 architecture: zero-HTTP UDS+shm IPC, Head-resident KV & `PrefixDirectory`, multi-engine adapters (`libllama` / Strata / Basalt), `HKV-1` cross-backend KV handoff, and asymmetric P/D scheduling.
* [`docs/v1-epics-retrospective-for-v2.md`](docs/v1-epics-retrospective-for-v2.md) — Retrospective of paused V1 rewrite epics (`epic/470`, `epic/591`, `epic/697`, `epic/787`, `epic/811`) and the concrete engineering invariants carried forward into V2.
* [`docs/poc1-p100-rig-manifest.md`](docs/poc1-p100-rig-manifest.md) — Pinned POC-1 P100 rig build and runtime manifest (`HYDR-13`).

### V1 Design Documents (Preserved)
All original V1 design, protocol, and operations documents remain in [`docs/`](docs/) for historical reference and active V1 fallback paths:
* [`docs/architecture.md`](docs/architecture.md) & [`docs/diagrams.md`](docs/diagrams.md) — V1 coordinator, Store, and routing architecture.
* [`docs/distributed-engine-vision.md`](docs/distributed-engine-vision.md) & [`docs/kv-dag-architecture.md`](docs/kv-dag-architecture.md) — V1 distributed engine & content-addressed KV DAG design.
* [`docs/combined-engine-mode.md`](docs/combined-engine-mode.md) & [`docs/combined-reservation-design.md`](docs/combined-reservation-design.md) — V1 dual-GPU COMBINED mode (expert-split & layer-split).
* [`docs/hydra-head.md`](docs/hydra-head.md) & [`docs/store-redesign.md`](docs/store-redesign.md) — V1 Hydra Head and tmpfs-backed Store design.
* [`docs/RUNBOOK.md`](docs/RUNBOOK.md), [`docs/PORTS_AND_ENV.md`](docs/PORTS_AND_ENV.md), [`docs/monitoring-observability.md`](docs/monitoring-observability.md) — Operational runbooks, port map, and Prometheus/Loki/Grafana/OTel setup.
* [`specs/rpc-protocol.md`](specs/rpc-protocol.md) — Binary RPC wire protocol specification.

---

## License

AGPL-3.0 — see [`LICENSE`](LICENSE) and [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
