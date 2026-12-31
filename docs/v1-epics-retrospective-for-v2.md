# Hydra V1 Epics Retrospective — Design Lessons & Food for Hydra V2

**Date:** 2026-12-31  
**Scope:** Synthesis of paused Hydra V1 rewrite and research epics (`epic/470-merged-decode`, `epic/591-rewrite-worker-scheduler`, `epic/697-final-verify`, `epic/697-470-stabilization`, `epic/787-per-turn-telemetry`, `epic/flash-next-colibri-p100`, `epic/atlas-v2-colibri-1120-rebuild`, `epic/811-strata-gap-analysis`).

Between August and October 2026, five major `epic/*` tracks attempted targeted rewrites and deep profiling of Hydra V1. Most were paused before `main` merge due to single-rig GPU contention, CI/maintenance overhead on the custom `llama.cpp` fork, and the strategic pivot to **Hydra V2** (see [`docs/hydra-v2-architecture.md`](hydra-v2-architecture.md)).

None of those V1 branches should be merged wholesale into `main`, as they predate V2's zero-HTTP UDS/shm and Head-resident KV architecture. However, their **design patterns, concurrency invariants, and empirical measurements** are direct input for Hydra V2 Phase 1.5 (`HYDR-18`–`HYDR-21`) and Phase 2 (`HKV-1`, P2P KV transfer, Pull-Prefill / 2D-Push-Decode).

---

## At-a-Glance Summary

| Epic / Track | Primary Goal | Where It Stopped | Highest-Value Food for V2 |
| :--- | :--- | :--- | :--- |
| **`epic/470-merged-decode`** (`#696`) | Eliminate blind `STATE_PUT → decode` gap, fix client-disconnect slot leaks, harden RPC framing & CUDA deploys | Draft PR (27 files); held for full live-rig verify & `#697` consolidation | Pre-restore identity gate (`CompatTuple`/`HKV-1`), per-request `TraceId` cancellation (`#613`), two-tier wire/buffer caps (`#595`), exact CUDA micro-pinning |
| **`epic/591-rewrite-worker-scheduler`** (`#695`) | Replace 4,800-line `WorkerSchedulerService` monolith with a SOLID state machine + differential parity gate | 559/559 unit tests & 13/13 byte-exact goldens; never live-GPU A/B'd or flipped from `legacy` | Fluent-DSL state machine + single-responsibility state runners, typed `ICompletionResult`, golden-trace differential test harness |
| **`epic/697-final-verify`** (`#707`) & **`697-470-stabilization`** (`#709`) | Safe integration gate for `#695`+`#470` via an isolated P100 T2 test rig (`hydra-test`) | Blocked on GPU scheduling windows for minifleet presets; surfaced live concurrency/transport bugs (`#711`, `#713`, `#738`) | Self-lease concurrency deadlock guard (`#711`), capability/health debouncing (`#738`), slot quarantine on failed KV restore (`#713`) |
| **`epic/787-per-turn-telemetry`** (`#789`) + **`#800` / `#803`** | MoE observability (`atlas-web` Colibri Brain/Galaxy/Profiling), honest residency tiers, REAP saliency & Edge0 | Stage A/B + Brain live on P100 VM `:8620`, clean Colibri 1.12.0 port (`#803`); multi-domain sweeps & REAP/Edge0 observers unfinished | Separated UI/telemetry service, model-agnostic geometry descriptor + `engine_id` refusal, per-turn phase breakdown, two-score placement prior (`heat ∩ REAP`) |
| **`epic/811-strata-gap-analysis`** (docs-only) | Root-cause MoE prefill bottlenecks on consumer PCIe & evaluate Strata vs `llama.cpp` fork | Measurements complete (Stages 0–0h, 1b-R); double-buffered H2D failed `1.15×` gate (`1.07×`), `-ub` sweep won `1.42–1.61×` | Validates dropping custom `ggml` fork patches; config-only `-ub` tuning for Prefill Heads; paired same-session controls + teacher-forced KL discipline |

---

## 1. `epic/470-merged-decode` (PR `#696`) — Wire Safety, Cancellation & Deploy Pinning

### Why we tried it
In V1, pushing KV state (`STATE_PUT`) and starting generation (`decode`) were separate blind steps with no model-identity check, risking silent corruption on mismatched models/quants. Separately, timed-out clients left engine slots generating for minutes (triggering 503 cascades), and large KV payloads (~2 GiB) tripped .NET `OverflowException`/`OutOfMemoryException` outside the RPC framing error handler.

### Where we are
Implemented across Core, Head, and the `llama.cpp` fork (27 files in `#696`), with hermetic E2E and targeted tests (`ClientDisconnectCancelTests`, `RpcClientTests`), but held as a draft PR while waiting to consolidate under `epic/697`.

### Food for Hydra V2
* **Mandatory pre-restore identity gate:** V1's merged `STATE_PUT + decode` model-match check (tokenizer, model name/alias, quant, capabilities) is the direct ancestor of V2's `CompatTuple` and Phase 2 `HKV-1` binary header (`model_arch_hash`, `tokenizer_hash`, `rope_type`, `dtype`, `is_hybrid_flag`). Never allow a Head to import KV bytes without validating the tuple first.
* **Key all cancellation & cleanup by per-request `TraceId`, never `SessionId` (`#613`):** Under concurrent requests on the same session, keying `_pipelineCts` or stream-completion cleanup by `SessionId` lets Request A's completion dispose Request B's `CancellationTokenSource`, killing Request B's disconnect-abort path and wedging the engine slot. Keep every V2 `EXEC` stream and abort handle strictly per-request (`TraceId` / `request_id`).
* **Two-tier framing bounds (`#595`):** Separate the **wire sanity cap** (e.g., 4 GiB) from the **single-buffer materialization cap** (`Array.MaxLength`, ~2 GiB − 8). Any single-shot buffer read or token frame exceeding `Array.MaxLength` must throw `InvalidDataException` so the connection is dropped cleanly on one unified error path; larger KV payloads must always stream or use `shm`.
* **Deploy-time digest overrides & exact CUDA micro-pinning:** Pass engine image digests at deploy time via env/CLI flags instead of mutating checked-in node configs, and pin exact CUDA runtime micro-versions (`cuda-pin.conf`) — floating `cuda-13-2` metapackages pulled 13.3-era `cublas` backports that broke FlashAttention kernels with `unspecified launch failure`.

---

## 2. `epic/591-rewrite-worker-scheduler` (PR `#695`) — SOLID State Machine & Differential Testing

### Why we tried it
`WorkerSchedulerService` had grown into a ~4,800-line monolith mixing 4 routing paths inside one `Channel<WorkItem>` dispatcher with hand-rolled state transitions, implicit leases, and untyped `Task<object>` completions.

### Where we are
Built `WorkerSchedulerV2` behind an A/B toggle (`HYDRA_SCHEDULER_IMPL=legacy|v2`) with a fluent-DSL state machine (`Hydra.StateMachine`), one `WorkerStateRunner` per state, and a differential parity harness (`DifferentialGateTests`) proving 13/13 scenarios byte-matched legacy goldens (559/559 tests green). Paused before live-GPU A/B and default flip because V2 eliminated the Store-centric `SaveKv`/`Restore` lifecycle altogether.

### Food for Hydra V2
* **Fluent-DSL state machine + single-responsibility runners:** As V2 expands from single-Head `EXEC` (Phase 1) into multi-engine routing (`HYDR-19`), `PULL_KV` peer transfers, bounded 128-token suffix replay, and Pull-Prefill / 2D-Push-Decode (Phase 2), adopt the `Hydra.StateMachine` + per-state runner pattern inside `V2SchedulerService` early so it never grows into another 4,800-line monolith.
* **Typed completion contracts:** Replace untyped `Task<object>` with a typed `ICompletionResult` interface across V2 scheduler/controller boundaries.
* **Differential golden-trace harness:** Port the `DifferentialGateTests` pattern to V2 — assert deterministic trace parity (control frames, lease state, prefix-directory mutations) on every scheduler change, and extend it in Phase 2 with the golden-prompt logprob / KL divergence gate (`KL < 0.05`) for cross-backend `HKV-1` handoff (`llama.cpp ↔ Strata ↔ Basalt`).
* **Graceful degradation invariants:** Preserve `#591`'s proven fallback rules — verify warm slots before routing (dead Head → evict + cold re-route) and degrade cleanly to solo/recompute if a peer transfer or secondary reservation fails.

---

## 3. `epic/697-final-verify` (PR `#707`) & `epic/697-470-stabilization` (`#709`) — Live-Rig Verification & Edge-Case Hardening

### Why we tried it
Needed an owner-gated integration and live-hardware verification lane (`hydra-test` T2 stack: 2 cores, 2 heads, 2 engines, isolated `hydra_test` DB on P100) to prove `#695` and `#470` under real load without touching production `:9000`.

### Where we are
The isolated T2 stack passed `3×` live runs on P100 (`#709`, later evolved into `#734` `docker-compose.hydra-devtest.yml` on `main`), but full minifleet verification (`#707`) stalled on GPU availability. Along the way, live testing exposed three critical failure modes captured in open sub-PRs (`#711`, `#713`, `#739`).

### Food for Hydra V2
* **Prevent self-lease concurrency deadlocks (`#711`):** Live P100 runs exposed a deadlock when `≥2` concurrent requests targeted the same worker under `cold_atomic` self-leasing. In V2's per-Head lease tracker (`HYDR-9`/`HYDR-20`), add an explicit integration test for `≥2` concurrent requests competing for slots on one Head to guarantee no circular wait.
* **Debounce capability/health drops (`#738` / PR `#739`):** A single transient empty `INFO` poll wiped a node's advertised capabilities and caused unnecessary re-routing. Require consecutive failures (or explicit dead-engine heartbeat loss, as in `HYDR-9`) before clearing a Head's capability manifest, and pair with `HYDR-20` auto-reconnect.
* **Quarantine slots on failed KV restore (`#713`):** When a KV restore hits `EAGAIN` or partial failure, retry boundedly and **quarantine/evict** the slot on failure instead of returning a half-restored slot to the pool. Directly applies to Phase 2 `HKV-1` import in `llama-shim`, Strata, and Basalt adapters.
* **Isolated shadow/devtest lane:** Reuse the non-prod isolated stack discipline for `HYDR-21` (RTX 5060 Ti Basalt shadow validation gate).

---

## 4. `epic/787-per-turn-telemetry` (`#789`) + `epic/flash-next-colibri-p100` (`#800`) & `#803` — MoE Observability & Expert Placement

### Why we tried it
Wanted real-time visibility into MoE routing and memory residency (Colibri's Brain/Galaxy/Profiling views) plus an offline pipeline (`tools/atlas/`) to score experts for smarter VRAM/RAM tiering (combining routing heat with Cerebras REAP saliency — tiering cold experts to RAM rather than deleting them). Also verified `qwen4exp` compiles and initializes on Tesla P100 (`sm_60` via CUDA 12.9 / CCCL 2.8 fallbacks).

### Where we are
* **Working:** Separated `atlas-web/` Bun/React service (Brain + Galaxy + Profiling + clean Colibri 1.12.0 port in `#803` with allowlisted proxy and 10/10 tests), live Stage A/B engine telemetry (`HYDRA_EXPERT_STATS=1`, `/experts`, `/turns`, `/profile`) on P100 VM `:8620`, and bit-exact offline `tools/atlas/` pipeline.
* **Unfinished:** Multi-domain probe corpus sweeps (draft atlas is 2-domain only), live REAP output-norm (`‖f_j(x)‖₂`) and Edge0 prerouter observers, and full Wave C/D GPU verification.

### Food for Hydra V2
* **Keep UI & rich telemetry out of engines and Core's hot path:** The owner ruling to host `atlas-web/` as a separated service polling read-only endpoints matches V2's thin-adapter / zero-HTTP-OTLP philosophy (`HYDR-20`). Engines emit lightweight, default-off counters; never bundle web assets or heavy aggregation into shims.
* **Model-agnostic geometry + `engine_id` refusal discipline:** `HydraExpertAtlasDescriptor` (`moe_rows[]`, `nextn_rows[]`, `dense_prefix`, `n_expert_used`) eliminated hardcoded model offsets, and `engine_id` checking prevented applying one model's artifacts to another. Mirror this in V2 Head capability manifests (`HYDR-19`) so multi-model/multi-engine routing is strictly metadata-driven.
* **Per-turn phase breakdown & honest residency tiers:** The `/profile` schema (`wall_s`, `expert_wait_s`, `expert_matmul_s`, `attention_s`, `lm_head_s`, `forwards`, `tokens/forward`) and honest `VRAM / RAM / Disk` tier reporting (never fabricating zeros when an observer isn't wired) are ready-made metric schemas for V2's OTLP telemetry and Phase 2's 2D Decode load balancer.
* **MoE placement & measurement traps (if V2 revisits offload tuning):**
  * Pure routing frequency is a poor placement/pruning signal — use the intersection `cold = low heat ∩ low REAP saliency`.
  * Measure **decode-only** (prefill routing is topic-generic), disable speculative/MTP drafts during profiling (rejected drafts pollute counts), and enforce a multi-prompt replication gate (`≥2/3` runs) to avoid single-prompt autocorrelation.

---

## 5. `epic/811-strata-gap-analysis` (Docs-Only) — Consumer PCIe Reality Check

### Why we tried it
Investigated why MoE prefill was slow on consumer PCIe (RTX 3060) and whether custom `ggml` scheduler surgery (double-buffered H2D staging overlap, Stage 1b-R) could beat or match Strata.

### Where we are
Completed all measurement stages (0–0h, 1b-R) with strict `nsys` profiling and paired sweeps:
* **Double-buffered H2D staging (Stage 1b-R) failed its `1.15×` gate**, delivering only **`1.077×`** (`p4k`) / **`1.065×`** (`p12k`) — and exposed how fragile custom `ggml` fork hooks are (flag-gate regressions made flag-on inert on `34068ff9`).
* **`nsys` profiling** showed the GPU was **72.1% idle** during prefill, with H2D transfers at 63.3% duty (~96 GB over 3 ubatches) and 3,937 host `cudaStreamSynchronize` barriers consuming **25.2% of wall time**.
* **Config-only `-ub 4096 / 8192` delivered `1.42–1.61×` cold prefill** with **neutral decode** (`0.99×`, within noise) at zero code cost, by reducing ubatch count and amortizing H2D staging + host syncs (at the cost of higher VRAM compute buffer: `+1.0` to `+3.2 GiB`).

### Food for Hydra V2
* **Strongest empirical justification for V2's engine strategy:** Maintaining custom `ggml` fork patches for marginal ~7% gains is a losing trade. Standardizing on **unmodified upstream `libllama`, Strata, and Basalt** behind thin UDS/shm adapters gives far better performance-per-hour-of-maintenance.
* **Config-level prefill tuning for V2 Prefill Heads:** In Phase 2's asymmetric P/D split, Prefill Heads (with `--parallel 1` or dedicated prefill slots) can safely use larger `-ub` (`4096`/`8192`) for a free `1.4–1.6×` prefill boost without starving Decode Heads of VRAM.
* **Benchmarking rigor for V2 gates (`HYDR-21` & Phase 2):**
  * Always use **same-session paired rotating controls** (cross-session drift on the same binary is 10–15%).
  * Never rely on `temp=0` exact token identity as a pass/fail gate on MoE models (same-binary controls only share 6–35% LCP); use **teacher-forced KL divergence** with a fresh same-session floor.

---

## 6. V2 Carry-Forward Checklist

1. **Scheduler (`V2SchedulerService`):** Adopt `Hydra.StateMachine` + per-state runners + typed `ICompletionResult` before Phase 2 adds P2P `PULL_KV` and Pull-Prefill / 2D-Push-Decode.
2. **Cancellation & Leases:** Keep all abort/stream handles keyed by per-request `TraceId` (`#613`), and test `≥2` concurrent requests per Head to prevent self-lease deadlocks (`#711`).
3. **Wire & KV Safety:** Enforce two-tier wire vs `Array.MaxLength` bounds (`#595`), validate `CompatTuple`/`HKV-1` headers before restore (`#470`), and quarantine/evict slots on failed KV import (`#713`).
4. **Head Health & Deploys:** Debounce transient capability drops (`#738`), pin exact CUDA micros (`cuda-pin.conf`), and pass engine digests at deploy time.
5. **Telemetry & Benchmarking:** Keep rich UIs (`atlas-web`) out-of-process, report honest residency/phase breakdowns via OTLP (`HYDR-20`), and gate Phase 2 cross-backend parity with same-session paired controls + teacher-forced KL divergence.
