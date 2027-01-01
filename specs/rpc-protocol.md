# Hydra RPC Protocol Specification

## Overview
Binary TCP protocol for all inter-service communication in Hydra.
Designed for high-throughput transfer of large binary payloads (800 MB KV states).

## Wire Format

### Request Header (16 bytes)
```
Offset  Size  Type     Field
0       2     bytes    magic = 0x4859 ("HY")
2       1     uint8    op — operation code
3       1     uint8    flags — 0x00=normal, 0x01=compressed
4       2     uint16   key_len — length of key string (LE)
6       8     uint64   payload_len — length of payload bytes (LE)
14      2     uint16   trace_len — length of trace_id string (LE)

Total: 16 bytes
```

### Request Body
```
Offset        Size       Field
0             key_len    key — UTF-8 string
key_len       trace_len  trace_id — UTF-8 string (for logging correlation)
key+trace     payload_len payload — raw bytes (streamed, not buffered)
```

### Response Header (12 bytes)
```
Offset  Size  Type     Field
0       1     uint8    status — 0x00=OK, 0x01=NOT_FOUND, 0x02=ERROR, 0x03=PARTIAL
1       3     uint24   meta_len — length of JSON metadata (LE)
4       8     uint64   payload_len — length of payload bytes (LE)

Total: 12 bytes
```

### Response Body
```
Offset        Size         Field
0             meta_len     meta — UTF-8 JSON (operation-specific metadata)
meta_len      payload_len  payload — raw bytes (streamed)
```

## Operation Codes

### Store Operations
```
0x01  PUT        Store raw payload under key
0x02  GET        Retrieve raw payload by key (sendfile from tmpfs)
0x03  DEL        Delete key
0x04  STAT       Get metadata (size, exists) — no payload transfer
0x05  LIST       List keys matching prefix (prefix in key field)
```

### Store Chunked Operations [M2]
```
0x10  PUT_CHUNKED   Store with content-addressable chunking (1 MB chunks, SHA-256)
                    Request:  key="kv/{session_id}", payload=raw KV stream
                    Response: meta={"stored":true,"total_chunks":<N>,"deduped_chunks":<N>}
0x11  GET_CHUNKED   Retrieve missing chunks only (client sends known hash list)
                    Request:  key="kv/{session_id}", payload=JSON ["<hash>",...]
                    Response: meta={"total_size":<N>,"missing_count":<N>}
                              payload=[4B index][4B size][chunk data]... (missing chunks only)
0x12  SYNC_MISSING  Delta-save step 1: of the hashes the client intends to store, return
                    the subset the global chunk index does NOT already have.
                    Request:  key="kv/{session_id}", payload=JSON ["<hash>",...] (full ordered set)
                    Response: meta={"missing_count":<N>,"candidate_count":<N>}
                              payload=JSON {"missing_hashes":["<hash>",...]}
0x13  PUSH_CHUNKS   Delta-save step 2: upload only the missing chunk bodies. Pure blob
                    writes (content-addressed dedup); does NOT touch the manifest.
                    Request:  key="kv/{session_id}", payload=[4B size LE][body]...
                    Response: meta={"stored":<N>,"received":<N>}
0x15  PUT_MANIFEST  Delta-save step 3: write the authoritative ordered manifest. Refuses
                    (status PARTIAL) if any referenced chunk is not resident.
                    Request:  key="kv/{session_id}",
                              payload=JSON {"n_past":N,"total_size":T,"chunks":[{"index":i,"hash":h,"size":s},...]}
                    Response: meta={"written":true,"chunks":<N>,"n_past":<N>}
0x14  PUT_META      Store n_past metadata before chunk manifest exists
                    Request:  key="kv/{session_id}", payload={"n_past":<N>}
                    Response: meta={"stored":true}
0x33  GET_MANIFEST  Retrieve chunk manifest (chunk list + n_past) for a key
                    Request:  key="kv/{session_id}", payload_len=0
                    Response: meta={} payload={"n_past":<N>,"chunks":[{"index":<N>,"hash":"<hex>","size":<N>},...]}
```

### Head Registration Operations (V2)
```
0x50  HEAD_REGISTER   A Hydra.Head announces itself to Hydra.Core.
                      Request:  key=<node id>, payload=HeadRegisterPayload (32 bytes + optional endpoint)
                      Response: meta={"slot_budget":<N>,"abi_version":<v>}
0x51  HEAD_HEARTBEAT  Periodic liveness + slot-pressure report from a registered head.
                      Request:  key=<node id>, payload=HeadHeartbeatPayload (34 bytes)
                      Response: status only (Ok, no meta/payload)
```

Both opcodes are dispatched by the Hydra.Core Store server (HYDR-13; before that they
fell through to "Unknown opcode" and heads never reached the registry). They feed the
V2 head registry (`V2HeadRegistry`) that backs the V2 scheduler: a head announces
itself with `HEAD_REGISTER` at startup, then sends `HEAD_HEARTBEAT` periodically.
`HydraHeadWorker.RegisterWithCoreAsync` retries registration up to 5 times with
exponential backoff (2^attempt seconds, 15 s request timeout per attempt) and degrades
to a warning if all attempts fail — the head keeps running, but V2 scheduling will not
see it until it re-registers.

Payloads are the packed little-endian structs from
`src/core/Hydra.Shared/V2/HydraV2Wire.cs` (mirrored by `engines/common/hydra_ipc.h`;
size/offset conformance is asserted in `Tests.Shared/EngineAbiTests.cs`).
`TraceLen` is 0 for both requests.

#### 0x50 HEAD_REGISTER — request payload (32 bytes fixed + optional endpoint)
| Offset | Type | Field | Meaning |
|-------:|------|-------|---------|
| 0 | u16 | AbiVersion | Wire-ABI tag; must equal `HydraV2Abi.AbiVersion` (currently 2) |
| 2 | u8 | Flags | Reserved capability flags |
| 3 | u32 | GpuCount | GPUs managed by this head |
| 8 | u64 | TotalVramBytes | Aggregate VRAM across the head's GPUs |
| 16 | u64 | MaxConcurrent | Max concurrent slots — echoed back as `slot_budget` |
| 24 | u64 | BootId | Head boot epoch; distinguishes restarts of the same node id |

On success the head is recorded as `V2HeadInfo` (engine `llama-shim`, `FreeSlots =
MaxConcurrent`, `Healthy = true`, `Host` = TCP peer address) and the response meta is
`{"slot_budget": <MaxConcurrent>, "abi_version": <AbiVersion>}`.

Error cases — each writes exactly one `BadRequest` frame:
- `key` empty or whitespace → head id required
- payload shorter than 32 bytes or malformed → invalid payload
- `AbiVersion` != Core's version → unsupported ABI version

**No-registry deployment (V1-style):** when Hydra.Core runs without a `V2HeadRegistry`,
the frame is acknowledged with a status-only `Ok` (warning logged) so the head stays
alive, but nothing is recorded.

#### 0x51 HEAD_HEARTBEAT — request payload (34 bytes, packed)
| Offset | Type | Field | Meaning |
|-------:|------|-------|---------|
| 0 | u16 | AbiVersion | Wire-ABI tag; must equal `HydraV2Abi.AbiVersion` (currently 2) |
| 2 | u32 | ActiveSlots | Slots currently occupied |
| 6 | u32 | FreeSlots | Slots currently free — updates the head's registry `FreeSlots` |
| 10 | u64 | UptimeMs | Head uptime (ms) |
| 18 | u64 | LastEvictTsMs | Epoch ms of the last slot eviction |
| 26 | u64 | QueueDepth | Current request queue depth |

Success response is status-only (`Ok`) when the id is known. When `V2HeadRegistry.Heartbeat`
returns `false` (unknown id — Core restarted or dropped the registration), the Store
server responds with `NotFound` so the Head can cleanly reconnect and re-register.
Error cases mirror `HEAD_REGISTER` (empty key, malformed/short payload,
ABI mismatch — all `BadRequest`); with no registry wired, the response is a
status-only `Ok`.

A Head sends heartbeats only while its engine answers `ENGINE_INFO`. Core stops routing to
a Head after 20 s without a heartbeat, or at once when an `EXEC_REQUEST` finds the Head or
its engine unreachable, and resumes on the next heartbeat.

### 0x56 SLOT_EVICT — request payload (17 bytes)
`OpCode.SlotEvict` (0x56) clears one cache slot's KV state in the target engine
and invalidates stale prefix bindings in `PrefixDirectory`.

| Offset | Type | Field | Meaning |
|-------:|------|-------|---------|
| 0 | u64 | SlotId | Slot to evict |
| 8 | u64 | RequestId | Originating request (0 if none) |
| 16 | u8 | Reason | Eviction reason code |

Response: status-only `Ok` on success; `BadRequest` if `SlotId` is out of range.
The shim acquires the engine mutex, calls `llama_memory_seq_rm(memory, slot, -1, -1)`
and clears the slot's token vector and recurrent checkpoints. Core's
`V2SchedulerService.EvictSlot(headId, slotId)` marks the slot's `PrefixEntry`
rows as tombstones so the affinity router recomputes the suffix.

**Connection safety:** both handlers consume exactly `payloadLen` bytes and always
write exactly one response frame, so a malformed or rejected frame can never desync
the TCP connection — subsequent requests on the same socket continue to work.

**Metrics:** both ops are recorded under `StoreMetrics` labels `head_register` /
`head_heartbeat` (`OpsTotal`, `OpDuration`).

### Execution (V2, `0x53 EXEC_REQUEST`)
Same opcode and response framing on both hops; the request body differs.

| Hop | Key | Payload | Trace |
|-----|-----|---------|-------|
| Hydra.Core -> Hydra.Head (UDS or `host:port`) | request id | JSON: `compat`, `tokens`, `block_hashes`, `recompute_from_token`, `max_tokens`, `temperature`, `top_p`, `kv_bytes_through_main` | trace id |
| Hydra.Head -> llama-shim (UDS) | request id (decimal) | `ExecRequestPayload` (28 bytes), optionally followed by the prompt | the prompt, when it is not in the payload |

`traceLen` is u16, so a prompt over 64 KiB must follow the 28-byte struct in the
payload. With `DecodeMode` bit 0 set the prompt is little-endian int32 token IDs.

Response: one `Ok` header whose meta reports what the engine did, then a token stream:
```
meta   = {"slot_id":<N>,"cached_tokens":<N>}      (llama-shim also sends "prompt_tokens")
stream = [u32 len][28B TokenEventPayload + raw text bytes] ... [u32 0]
```
- `Busy` from a Head means its engine is unreachable and nothing ran, so Core dispatches the
  request to another Head. Every other failure is returned to the client, not retried.
- `cached_tokens` is the number of prompt tokens whose KV the engine reused. It is the
  only evidence of a KV hit; `recompute_from_token` and `route_reason` are the router's
  expectation from metadata.
- Text bytes can end inside a UTF-8 character; Hydra.Core reassembles them.
- Each execution owns one connection. A connection that closes before the zero frame is
  a failed generation. EXEC is not idempotent and is never retried.
- llama-shim holds `--slots` sequences but decodes one request at a time; other
  accepted requests wait on the engine.

### Agent Operations (retired — Agent merged into Hydra.Core as of PR #203)
These opcodes were used for Coordinator↔Agent RPC. Since the Agent was merged into
Hydra.Core as a single C# binary, these opcodes are no longer used on the wire.
KV state save/restore is now orchestrated internally within Hydra.Core via direct
llama-server RPC (0x30–0x32) + Store RPC (0x01–0x15).

```
0x20  (retired)  Was SAVE_STATE
0x21  (retired)  Was RESTORE_STATE
0x22  (retired)  Was SLOT_STATUS
0x23  (retired)  Was SLOT_ERASE — slot erase now handled via llama HTTP DELETE /slots/{id}
0x24  (retired)  Was NODE_HEALTH — health now checked via llama HTTP GET /health
0x25  (retired)  Was COMPLETION. Completions go Hydra.Core→llama-server over HTTP,
                 never through the Agent. Opcode removed from enums.
0x26  (retired)  Was SAVE_STATE_CHUNKED
0x27  (retired)  Was RESTORE_STATE_CHUNKED
```

### llama-server Direct Operations (via --rpc-port, active)
Hydra.Core calls llama-server directly for KV state transfer via the llama RPC port
(RTX :9503, P100 :9502).
key = slot_id as ASCII decimal string (e.g. "0").
llama-server knows nothing about Store or sessions — it only manages its own slots.

```
0x30  STATE_GET   Stream full KV state out as response payload
                  Request:  key="<slot_id>", payload_len=0
                  Response: meta={"n_past":<N>,"state_size":<N>,
                                   "model_alias":"<alias or filename>",
                                   "model_hash":"<64-char hex SHA-256 of GGUF>",
                                   "model_path":"<absolute path to GGUF>"}
                            payload=<raw KV bytes, ~800 MB>
                   M-Perf.9 #289: model identity is included in the response so
                   the Coordinator can record which model built the KV.
                   Model identity is populated from the resident model.
                   model_hash is the SHA-256 of the GGUF file, computed at load
                   time and cached on the model struct (llama_model_hash()).
                   model_alias and model_path are always populated.

0x31  STATE_PUT   Restore KV state from request payload
                  Request:  key="<slot_id>", payload=<raw KV bytes>
                  Response: meta={"restored":true,"bytes":<N>,"n_past":<M>,
                                  "model_alias":"<alias or filename>",
                                  "model_hash":"<reserved for SHA-256, currently empty>",
                                  "model_path":"<absolute path to GGUF>",
                                  "model_match":<bool>}
                            payload_len=0
                  model_match indicates whether the restored KV is compatible with
                  the resident model. Currently always true (validation
                  infrastructure in place; KV header identity check is future work).
                  When false, the caller should abort and re-prefill on the
                  correct model.

0x32  STATE_META  Slot metadata only — no KV serialization (cheap)
                  Request:  key="<slot_id>", payload_len=0
                  Response: meta={"slot_id":<N>,"n_past":<N>,
                                  "state_size":<N>,"is_processing":<bool>,
                                  "model_alias":"<alias or filename>",
                                  "model_hash":"<reserved for SHA-256, currently empty>",
                                  "model_path":"<absolute path to GGUF>"}
                            payload_len=0
                  M-Perf.9 #289: model_alias / model_hash / model_path are
                  added in #289. Pre-feature servers return the response
                  without these fields (back-compat).
                   These fields are populated from the resident model. model_hash
                   is the SHA-256 of the GGUF file, computed at load time
                   (llama_model_hash()). model_alias and model_path are always
                   populated.
```

**n_past definition:** `n_prompt_tokens_cache + n_decoded` (prompt tokens in KV cache
plus tokens generated in this session). The next completion request sent to this slot
MUST have `n_tokens > n_past` or the KV cache will be invalidated.

### llama-engine Control Operations (via --rpc-port, active)
Hydra.Core drives the `llama-engine` binary entirely over binary RPC. These opcodes
control prefill, decode, and state transfer end-to-end without falling through to HTTP.
The engine **only** owns its own slots and KV cache; Store/Session routing is the
Coordinator's responsibility (Coordinator calls Store RPC, then engine RPC). The
opcodes live in the `0x40-0x46` range so the `0x33-0x3F` range stays free for future
Coordinator↔Store extensions (currently `GET_MANIFEST = 0x33`).

key = slot_id as ASCII decimal string (e.g. `"0"`).

```
0x40  CONFIGURE         Apply a `common_params` delta at runtime. Tier model:
                        T1 (cheap, no rebuild — sampling + n_predict + seed +
                        stop + state_chunk_size), T2 (context rebuild — n_ctx,
                        cache_type_k/v, RoPE), T3 (model rebuild — n_gpu_layers,
                        split_mode, tensor_split, model). T1 keys apply
                        immediately; T2/T3 keys are deferred to the next
                        slot-free moment (see "Deferred semantics for T2/T3"
                        below). Phase 2b (ddvnguyen/llama.cpp#40,
                        ddvnguyen/hydra_vortex#397).

                        Request:  key="<slot_id>", payload=JSON with any subset
                                  of the keys below. Unknown keys are silently
                                  ignored (forward-compat). Empty payload or
                                  a legacy {"state_chunk_size":N}-only payload
                                  is treated as T1.

                                  T1 keys (apply immediately — no rebuild):
                                  - "sampling": { "temp", "top_p", "top_k",
                                                  "min_p", "penalty_repeat",
                                                  "xtc_*", "mirostat*",
                                                  "dry_*", "grammar",
                                                  "logit_bias" } (each as their
                                                  common_params_sampling
                                                  equivalents; field names
                                                  match the C++ struct for
                                                  direct json::get<>() lookups)
                                  - "n_predict":   int
                                  - "n_keep":      int
                                  - "seed":        uint32
                                  - "antiprompt":  [string]  (OpenAI "stop")
                                  - "state_chunk_size": int (bytes, [64KiB, 64MiB])

                                  T2 keys (deferred until context rebuild):
                                  - "n_ctx":            int
                                  - "cache_type_k":     ggml_type (string name)
                                  - "cache_type_v":     ggml_type (string name)
                                  - "rope_freq_base":   float
                                  - "yarn_*":           RoPE/YARN knobs
                                  - "rope_scaling_type": enum

                                  T3 keys (deferred until model rebuild):
                                  - "n_gpu_layers":     int
                                  - "n_cpu_moe":        int
                                  - "override_tensor":  string
                                                       (--override-tensor style
                                                       pattern; can be set per
                                                       request for COMBINED
                                                       mode without restart)
                                  - "split_mode":       "none" | "layer" | "row"
                                  - "tensor_split":     [float, ...]
                                  - "model":            { "path": str,
                                                          "alias": str (optional) }
                                  - "model_path":        str (flat form of "model.path",
                                                          used by the #487 hydra_config
                                                          carrier on 0x42/HTTP decode)
                                  - "rpc_servers":       [str, ...] (#487; e.g.
                                                          ["rtx3060:9504"]). New endpoints
                                                          not already registered are added
                                                          to the global ggml RPC backend
                                                          registry (same primitive
                                                          `--rpc`/`--rpc-engine` startup
                                                          parsing uses) before the model
                                                          reload, so tensor_split/split_mode
                                                          placement can target them.
                                                          Already-registered endpoints are
                                                          skipped (repeated registration is
                                                          not safe in the underlying API).

                        Response: meta=JSON
                                  {
                                    "success": <bool>,
                                    "tier": "T1" | "T2" | "T3",
                                    "params_applied": { "<key>": <value>, ... }
                                                       // the actual values after
                                                       // any clamping (e.g.
                                                       // state_chunk_size clamped
                                                       // to [64KiB, 64MiB]).
                                                       // The Coordinator diffs
                                                       // requested vs applied to
                                                       // detect silent clamps —
                                                       // same pattern as the
                                                       // legacy
                                                       // state_chunk_size_applied
                                                       // (hydra#334).
                                    "deferred_keys": [ "<key>", ... ]
                                                       // empty for T1; lists the
                                                       // T2/T3 keys that will be
                                                       // applied on the next
                                                       // slot-free moment.
                                    "error": "<msg>"   // only on success=false
                                  }
                                  payload_len=0

                        Backward compat: a payload containing ONLY
                        {"state_chunk_size":N} (the legacy single-key form
                        sent at startup by
                        `WorkerSchedulerService.cs:2842`) is accepted
                        unchanged. Response has `tier="T1"` and
                        `params_applied={"state_chunk_size":<post-clamp>}`.

                        Deferred semantics for T2/T3 (see "Deferred semantics
                        for T2/T3" below): the response returns immediately
                        with `success=true` and the `deferred_keys` list
                        populated. The next slot-free moment triggers the
                        rebuild. The request that issued the CONFIGURE is
                        served with the OLD config; subsequent requests
                        use the NEW config. The Coordinator logs a warning
                        that the change is pending. There is no callback or
                        polling — the next request sees the change as part
                        of the new tier's default state.

                        T3 deferred trigger (open design question Q1): the
                        default is "all slots fully released". Operators can
                        bound the wait with
                        `HYDRA_COORD_PROFILE_SWITCH_DRAIN_TIMEOUT` (default
                        300s). Beyond the timeout, the engine reports
                        `success=false` and the C# scheduler retries or falls
                        back (configurable per-call).

0x41  INFO              Report engine capabilities + two-engine status
                        Request:  key="<slot_id>", payload_len=0
                        Response: meta={"engine":"llama-server-hydra","version":"E1",
                                        "capabilities":["prefill","decode","state_transfer",
                                                         "expert_mode","quant_swap","preset","model_hash"],
                                        "preset_aliases":["<alias>",...],
                                        "solo_active":true,
                                        "rpc_backend_active":<bool>,
                                        "mode":"solo|combined",
                                        "peer_addr":"<host:port, empty if not configured>",
                                        "peer_reachable":<bool>,
                                        "layer_split":"<combined tensor-name regex, empty if not configured>",
                                        "combined_head_attached":<bool>,
                                        "pipeline_capable":false}
                                  payload_len=0
                        Note (issue #348): independent capability booleans replace the old
                        single `role` string and the old `peer_connected`/`combined_capable`
                        field pair, which used to alias the same underlying value. `solo_active`
                        is always true — every engine always loads its model now. `rpc_backend_active`
                        is true once `--ggml-rpc-port` started the embedded RPC server thread.
                        `peer_reachable` is the startup TCP-probe result for `peer_addr`, distinct
                        from `combined_head_attached`, which reflects whether the engine actually
                        dual-loaded expert tensors onto that peer (issue #287/#260) — it is NOT a
                        live per-call peer health check. `pipeline_capable` stays false until
                        #287's PIPELINE half lands.

0x42  PREFILL           Run prefill only (n_predict=0), return n_past and state blob inline
                        Request:  key="<slot_id>", payload=JSON request body
                                  (OpenAI chat-completions schema — messages / prompt / images)
                                  M-Perf.9 #289: optional `"model":"<alias>"` field. Absent or
                                  empty → no swap, prefill on resident model. Present +
                                  alias known to the engine → swap to that model first.
                                  Present + alias unknown → fall back to resident model
                                  and set `model_fallback:true` in the response.

                                  #487: optional `"hydra_config":{...}` object, same key
                                  shape and T1/T2/T3 semantics as 0x40 CONFIGURE's payload
                                  (see that section). Applied SYNCHRONOUSLY — PREFILL
                                  already owns the slot/task-queue-thread context, so T2/T3
                                  keys are applied immediately via the same
                                  classify/apply-or-stage helper CONFIGURE uses, instead of
                                  being deferred to the next slot-free moment. When
                                  `hydra_config.model_path` is present it drives the model
                                  swap directly (T3's `model_path` key, already a
                                  fully-resolved absolute path) and takes priority over the
                                  legacy bare `"model"` alias field, which remains for
                                  simple swaps that don't change topology. On apply failure
                                  the response carries a non-OK status; the caller should
                                  treat this as a hard failure, not a transient BUSY retry
                                  (tracked in hydra_vortex#487 — the fork's response does
                                  not yet carry a distinct "config applied" signal separate
                                  from RPC-transport success/failure).
                        Response: meta={"n_past":<N>,"tokens_processed":<N>,"prefill_ms":<N>,
                                         "model_alias":"<alias or filename>",
                                         "model_hash":"<64-char hex SHA-256 of GGUF>",
                                         "model_path":"<absolute path to GGUF>",
                                         "model_fallback":<bool>}
                                  payload=raw KV state bytes (sized as `payload_len`; ~800 MB at 60-80K ctx)
                        Note: caller is responsible for keeping `n_tokens > n_past` on the
                              next completion — otherwise the KV cache is invalidated (see
                              CLAUDE.md "Critical Facts").

                        #487: the HTTP `/v1/chat/completions` endpoint (used for decode,
                        not this binary opcode) accepts the same optional `hydra_config`
                        key in its JSON body. It's extracted before
                        `oaicompat_chat_params_parse()` consumes the body, attached to the
                        `server_task` for that completion, and applied synchronously on the
                        task-queue thread at the start of that task's processing — not on
                        the httplib worker thread. (An earlier attempt applied it directly
                        on the httplib worker thread and raced the main task-queue thread;
                        that was reverted.) The DECODE opcode (0x43) below carries its own
                        `generation` block in the control header instead of `hydra_config`.

0x43  DECODE            Merged KV transfer + validation + decode (issue #470, v3 framing).
                        Replaces the old blind STATE_PUT (0x31) + HTTP decode pair: the
                        engine now validates model identity BEFORE the KV lands, so there
                        is no window where a wrong-model KV is resident (issue #469).

                        SUPERSEDES the pre-#470 shape, which streamed raw
                        [4B token_id][4B logprob][1B flags] frames. That format was
                        abandoned in #273 because raw token frames cannot carry
                        reasoning_content / finish_reason / id_slot / timings. Results now
                        come back over HTTP GET /v1/decode/{id} as OpenAI-compatible SSE.

                        Request: key="<slot_id>" (ASCII decimal), payload =

                            [4B  hdr_len LE]     <= 32768
                            [8B  hdr_hash LE]    xxh3-64 of the hdr JSON bytes
                            [hdr_len bytes]      control header JSON (control data only)
                            [prompt_len bytes]   prompt JSON segment (may be zero-length)
                            [kv_len bytes]       raw KV blob (may be zero-length)

                        User content is deliberately OUT of the header: with `messages`
                        inline, the 32 KiB cap was reached around 8K tokens, while P/D
                        exists to serve 60-80K-token sessions.

                        Control header:
                          {
                            "v": 3,
                            "model": "<gguf-file alias for preset_alias_to_path>",
                            "kv_metadata":    {n_past, tokenizer, model_name,
                                               model_quant, model_capabilities},
                            "model_metadata": {tokenizer, model_name,
                                               model_quant, model_capabilities},
                            "generation":     {n_predict, sampling{}, stop[], stream,
                                               chat_syntax, oaicompat_model},
                            "segments": [ {id, offset, len, hash}, ... ]
                          }

                        `generation` lives in the header, not the prompt segment — the
                        engine needs it even when the prompt segment is empty.
                        `chat_syntax` is required: with no prompt there is nothing to
                        derive reasoning_content / tool-call parsing from.

                        Segment table is contiguity-validated. Reject with
                        SEGMENT_TABLE_INVALID unless segments[0].offset == 0, each
                        segments[i].offset == segments[i-1].offset + segments[i-1].len,
                        and sum(len) == payload_len - 12 - hdr_len. Offsets are
                        redundant-but-validating, so gaps, overlaps and aliasing are
                        unrepresentable.

                        Caps: prompt_len <= HYDRA_MAX_PROMPT_BYTES (64 MiB),
                              kv_len <= HYDRA_MAX_STATE_BYTES (4 GiB).

                        Hashes are xxh3-64, not SHA-256: on an 800 MB blob SHA-256 costs
                        ~530 ms per pass against a ~2.1 s restore budget; xxh3 ~32 ms.
                        The KV segment hash is verified BEFORE llama_state_seq_set_data,
                        so a corrupted blob becomes a clean error instead of a plausible
                        wrong answer. Always on — no toggle, no capability gate.

                        Response (synchronous, ~1 ms — Gate A only):
                          meta={"valid":<bool>, "match":{...}, "decode_request_id":<int>,
                                "notes":[...]}
                        model_load_ms / restore_slot_ms / n_past_after_restore are NOT
                        here; they moved to the poll endpoint (below) when the handler
                        became asynchronous.

                        Two-gate validation:
                          Gate A (sync, header-only) — kv_metadata vs model_metadata.
                            No GGUF read, no model load, no KV written. tokenizer or
                            model_name mismatch, or capabilities_xor & (MTP|VISION),
                            rejects. model_quant mismatch is ALLOWED — mix-quant P/D is
                            by design. Other capability bits warn.
                          Gate B (async, post-load) — model_metadata vs the ACTUAL
                            resident GGUF identity after any model swap. Catches unknown
                            alias fallback, stale preset ini, alias resolving to the wrong
                            file. Fails without writing KV.

                        Asynchronous phases after the response is sent:
                          model swap (preset_alias_to_path -> load_model) -> Gate B ->
                          verify KV hash -> llama_state_seq_set_data -> post COMPLETION.

                        Error codes: HDR_HASH_MISMATCH, SEGMENT_HASH_MISMATCH,
                        SEGMENT_TABLE_INVALID, PROMPT_TOO_LARGE, KV_TOO_LARGE,
                        CAP_MISMATCH, MODEL_SWAP_FAILED, RESIDENT_IDENTITY_MISMATCH,
                        KV_RESTORE_FAILED.

                        Result retrieval: GET /v1/decode/{decode_request_id}
                          404 -> not found / expired          TERMINAL, caller aborts
                          202 -> {state:"loading"|"restoring", model_load_ms?,
                                  restore_slot_ms?, model_alias}  keep polling
                          400 -> {error, error_code, match{}}  TERMINAL, caller aborts
                          200 -> text/event-stream, per-token OAI deltas
                        A 400 MUST abort the request. It must never fall through to the
                        HTTP proxy — that would decode over an unvalidated or empty slot,
                        which is issue #469.
                        DELETE /v1/decode/{id} cancels the live task and releases the slot
                        reservation.

                        RUN MODES — only P/D cross-node carries restored logits:

                          Mode                 kv seg  prompt  restored logits
                          P/D cross-node       full    full    YES
                          COMBINED same-node   empty   full    no
                          warm slot            empty   full    no
                          cold same-node       empty   full    no

                        n_slot is slot->prompt.tokens.size() — whatever is resident, from
                        a blob restore OR a prior turn OR a prefill. It is NOT "the blob's
                        n_past". Decision rule:

                          n_common <  n_new                  -> process [n_common, n_new)
                          n_common == n_new && logits_valid  -> sample directly, 0 processed
                          n_common == n_new && !logits_valid -> re-decode the final token
                                                                (the "1-token trick";
                                                                DEFAULT for warm/COMBINED)
                          n_common <  n_slot                 -> seq_rm(n_common, -1) and
                                                                discard restored logits FIRST

                        Never clear the cache and never reject on n_common == n_new. So
                        the n_tokens > n_past invariant is NOT retired — ownership moves
                        from the Coordinator to the engine, which is the only side that
                        can compute n_common. Restored logits describe position n_slot;
                        any seq_rm invalidates them, and sampling from a stale
                        distribution is silent corruption.

                        The client always sends the full prompt: Hydra.Core has no
                        tokenizer, so only the engine can compute a token-accurate delta
                        via get_common_prefix. An empty prompt segment is a legal
                        first-class value meaning "continue from restored state".

0x44  SET_EXPERT_MODE   Switch expert mode (solo / combined) — implemented, issue #287/#260
                        Request:  key="<slot_id>", payload="solo" | "combined"
                        Response: meta={"success":<bool>,"mode":"solo|combined"}
                                  payload_len=0
                        `mode` is the ACTUAL mode now in effect, which can be "solo" even
                        when "combined" was requested — the engine only honors "combined"
                        when it dual-loaded expert tensors onto its --rpc-engine peer at
                        startup (`combined_head_attached` in INFO). The Coordinator's
                        `ReportsSolo()` reads this key to detect the fallback.

0x45  SWAP_QUANT        Swap expert quantization — see E3 epic #161-E3
                        Request:  key="<slot_id>", payload=[2B quant_key_len LE][quant_key UTF-8][tensor_pattern UTF-8]
                                  (quant_key selects the new quant file; tensor_pattern limits scope, e.g. "blk\\.5\\.ffn_.*_exps")
                        Response: meta={"swapped":<N>,"bytes":<N>,"swap_ms":<N>,"kv_preserved":<bool>}
                                  payload_len=0

0x46  PIPELINE_ATTACH   Two-engine PIPELINE attach (prima.cpp-style) — see epic #161
                        Request:  key="<slot_id>", payload=JSON {"peer":"<host:port>","ot_split":"<regex>"}
                                  The head tells the worker which tensors to own; the worker loads
                                  them from its OWN local model file (no weight transfer), and only
                                  boundary activations cross the link afterwards.
                        Response: meta={"mode":"pipeline|solo","peer_connected":<bool>}
                                  (engine reports "solo"+peer_connected:false on failure →
                                  caller falls back to single-engine)
                                  payload_len=0
```

**Deferred semantics for T2/T3 (0x40 CONFIGURE):**

T1 keys are cheap — the engine applies them in-place on receipt. The cost is
a `common_sampler` re-init (for the `sampling.*` keys) + a `cparams` field
write (for `n_predict`, `seed`, `n_keep`) + a graph-cache invalidation. The
response is `success=true, tier="T1", deferred_keys=[]`.

T2 and T3 keys are deferred because the engine can't apply them while a
slot is in-flight:

- **T2 (context rebuild)**: the engine unloads the live `llama_context` (KV
  cache) and re-creates it with the new `n_ctx` / `cache_type_k` / RoPE
  knobs. In-flight slots would lose their KV state, so the rebuild waits
  for **all slots to be fully released**. The `n_ctx` *increase* is
  always safe (a slot can be re-bound to a larger context); the `n_ctx`
  *decrease* may need to drain sessions whose n_past exceeds the new
  size (the engine returns `success=false` with a `{"error":"n_ctx
  decrease would invalidate <N> sessions"}` body in that case).
- **T3 (model rebuild)**: the engine unloads the live `llama_model` and
  re-loads with the new `n_gpu_layers` / `split_mode` / `tensor_split` /
  `model.path`. The COMBINED expert bindings (if active) must be torn
  down and re-bound after the new model is loaded. Rebuild time is
  20-30s for the 35B Q3_K-mini. Same wait-for-all-slots-released
  trigger.

When the engine receives a T2/T3 CONFIGURE, it:

1. Classifies the keys (T1/T2/T3).
2. Applies the T1 keys immediately. Records the T2/T3 keys in a
   `pending_config` struct on the `llama_context`.
3. Returns the response: `success=true, tier=<highest tier in request>,
   params_applied={<T1 echoes>}, deferred_keys=<T2/T3 keys>`.

When the last slot is released, the engine checks the `pending_config`,
applies the deferred rebuild, and clears the struct. The next request
sees the new state.

**The T3 deferred trigger is open design question Q1.** The current
recommendation is "all slots fully released" (safest). Operators can
bound the wait with `HYDRA_COORD_PROFILE_SWITCH_DRAIN_TIMEOUT` (default
300s). Beyond the timeout, the engine reports `success=false` and the
C# scheduler retries or falls back. The alternatives (Q1.b — any slot
in idle state, Q1.c — operator-triggered drain) are documented in
`ddvnguyen/llama.cpp#40`.

**The T3 race-during-decode semantics are open design question Q2.**
The current recommendation is "old config wins" — the request that
issued the CONFIGURE is served with the prior profile; the next
request sees the new profile. The C# scheduler carries
`item.EngineConfigTier` (the tier the request actually used) on the
response trace so the operator can see which profile served which
request during a transition.

**Open design questions** (tracked in `ddvnguyen/llama.cpp#40`,
`ddvnguyen/hydra_vortex#397`):

- **Q1**: T3 deferred trigger (a — all-slots-released, b — any-slot-idle,
  c — operator-triggered drain). Default to (a) for the first cut.
- **Q2**: T3 race during decode (a — old config wins, b — block at
  scheduler, c — HTTP 503). Default to (a) for the first cut.
- **Q3**: Backward-compat strategy for the legacy
  `{"state_chunk_size":N}` startup call. The recommendation is to keep
  it working as a degenerate T1 request (no `tier` field in the
  payload, response has `tier="T1"` and
  `params_applied={"state_chunk_size":<post-clamp>}`).
- **Q4**: `EngineConfigApplier` (parent-side, PR 4 in the Phase 2b
  stack) timing — startup-only, profile-switch-only, or both. The
  recommendation is **startup + profile switch**: startup is the safety
  net (ensures the engine is in the expected state), profile switch is
  the explicit trigger (e.g. `bash scripts/set-profile.sh {moe|dense}`).

**Two-engine run modes (composable flags, always-on dual role — issue #348):** there is
no more `--role` flag. Every engine process always loads its model and serves SOLO
inference — there is no longer a mode where model load is skipped. Two independent,
combinable opt-in capabilities layer on top:

- **RPC backend (peer-servable)**: `--ggml-rpc-port <port>`. Exposes this engine's
  local GPU(s) as an embedded ggml-RPC backend on `<port>` (same wire protocol
  `tools/rpc/rpc-server.cpp` serves standalone), on a background thread, alongside
  this engine's own model load + HTTP + control-RPC + local inference, all in the
  same process concurrently. Critically, this serves through the *same* backend
  instance(s) the engine's own local inference already uses
  (`ggml_backend_rpc_start_server_with_backends`, not the old
  `ggml_backend_rpc_start_server`'s independent `ggml_backend_dev_init` per device) —
  one backend instance per physical device for the whole process, not two contending
  CUDA contexts. Local decode dispatch and inbound RPC graph-compute requests are
  serialized via a per-device mutex (`ggml_backend_rpc_server_compute_lock`/`unlock` in
  `ggml-rpc.cpp`, engaged from `llama-context.cpp`'s `graph_compute()` via
  `llama_hydra_lock_compute`/`unlock_compute` — see `docs/spike-engine-mode-switch.md`
  for the design rationale and measured serialization cost). Formerly `--role worker`,
  which never loaded a model at all — that exclusivity is gone.
- **COMBINED head**: `--rpc-engine <peer host:port> --combined-ot-pattern
  "<tensor-name regex>"`. At startup, after loading its model, dual-loads every
  expert tensor whose name matches the pattern onto the peer's exposed RPC backend
  (one-time network copy — see `llama_hydra_load_combined_experts` in
  `include/llama-hydra.h`) while keeping its own local copy, so SOLO always still
  works. `SET_EXPERT_MODE` (`0x44`) then flips between them per request. Before
  committing to the dual-load, the head queries the peer's free VRAM via
  `ggml_backend_rpc_get_device_memory` and skips COMBINED (stays solo-only, same
  graceful-degradation style as an unreachable peer) if the peer doesn't have enough
  headroom for the tensors plus its own resident model/KV-cache footprint — the peer's
  VRAM is no longer guaranteed empty now that it can simultaneously serve its own SOLO
  duty. Formerly `--role head`.

A node can have neither, either, or both capabilities active at once, alongside its
own always-on SOLO duty — e.g. the P100 can simultaneously decode its own SOLO
requests *and* serve as the RTX head's COMBINED-mode RPC backend, without a restart to
flip between the two (issue #348; previously required restarting with a different
`--role`).

- **PIPELINE** (`0x46`, prima.cpp-style layer split): role/transport scaffolding only —
  stubbed `NOT_IMPLEMENTED` (issue #287, remaining half). Note: PIPELINE's design
  intent is true zero-copy tensor sharing (the head tells the worker which tensors to
  own; the worker loads them from its OWN local model file, no weight transfer) — a
  different, more VRAM-efficient mechanism than COMBINED's one-time-copy
  dual-residency, and NOT addressed by #348. A future zero-copy COMBINED variant
  (exposing a peer's natively-loaded tensors by name over a new ggml-RPC verb, instead
  of dual-loading a duplicate copy) is out of scope here and should be tracked as a
  follow-up under the PIPELINE/#287-remaining-half work.

See epic #161 and `docs/milestone-perf.md` for the launch topology, and
`docs/spike-engine-mode-switch.md` for the #348 design/measurement writeup.

**Error handling for control ops:**
- `BUSY` (0x04) — slot is currently processing another request; caller retries with
  exponential backoff (Coordinator scheduler decides).
- `ERROR` (0x02) — server-side failure; meta JSON carries `{"error":"<msg>"}`. Caller
  is responsible for deciding whether to fall back to HTTP (see `EnginePrefillAsync`
  fallback path in `WorkerSchedulerService.cs` — issue #279).
- The 0x40-0x46 opcodes are NOT supported by the legacy `llama-server` binary (which
  only implements 0x30-0x32). The Coordinator detects the binary mismatch and falls
  back to the HTTP prefill path (see `fix/m-perf-p1-279`).

### llama-engine HTTP Endpoints (via --port, active)
llama-engine exposes HTTP endpoints for easier testing and interaction with Hydra.Core.
These endpoints use standard HTTP/1.1 with Server-Sent Events (SSE) for streaming.
Default port: 8080 (configurable via `--port`).

```
GET  /health                    Liveness check
                                Response: {"status":"ok"}

GET  /version                   Engine version information
                                Response: {"version":"E1","engine":"llama-engine"}

GET  /slots                     List all slot states
                                Response: [] (currently returns empty array)

GET  /slots/:id/state/meta      Get slot metadata (n_past, state_size)
                                Response: {"slot_id":<N>,"n_past":<N>,"state_size":<N>}

POST /v1/chat/completions       OpenAI-compatible chat completion API
                                Request body: OpenAI chat completion format
                                Response: OpenAI chat completion format
                                Streaming: Server-Sent Events (SSE) when stream=true
```

**Why HTTP/1.1 + SSE instead of HTTP/3?**
- HTTP/3 (QUIC) requires massive C++ dependencies (nghttp3, quiche, boringssl)
- Contradicts our minimal-dependency principle
- HTTP/1.1 + SSE provides good streaming that's easy to test with curl
- Can add HTTP/2/3 later if needed without breaking changes

**Testing with curl:**
```bash
# Health check
curl http://localhost:8080/health

# Version info
curl http://localhost:8080/version

# Slot metadata
curl http://localhost:8080/slots/0/state/meta

# Chat completion (non-streaming)
curl -X POST http://localhost:8080/v1/chat/completions \
  -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user","content":"Hello"}]}'

# Chat completion (streaming with SSE)
curl -X POST http://localhost:8080/v1/chat/completions \
  -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user","content":"Hello"}],"stream":true}'
```

## Status Codes
```
0x00  OK               Operation succeeded
0x01  NOT_FOUND        Key or session not found
0x02  ERROR            Operation failed (error detail in meta JSON)
0x03  PARTIAL          Partial result (used in chunked operations)
0x04  BUSY             Slot or node is busy, retry later
0x05  BAD_REQUEST      Malformed payload (parse / schema error) — added M-Perf.9 #289
0x06  NOT_IMPLEMENTED  Opcode stubbed (e.g. `0x46` PIPELINE_ATTACH until #287) — added M-Perf.9 #289
```

The Coordinator distinguishes `ERROR` (real failure) from `NOT_IMPLEMENTED` (a known
stub on this server build) so it can fall back to solo mode cleanly for stubbed opcodes
without raising the "engine RPC failed" alert that `ERROR` would.

## Cross-Model KV Safety (M-Perf.9 #289)

The model identity (`model_alias` / `model_hash` / `model_path`) on `STATE_META` (0x32)
and `STATE_GET` (0x30) lets the Coordinator detect a model mismatch at restore time.
The KV cache is **quantization-dependent**: a Q3_K prefill produces different KV values
for the same input than a Q5_K prefill, so transferring KV across quantizations silently
corrupts decode output.

The Coordinator runs `CrossModelGuard.Decide(storedHash, slotHash, allowCrossModelKvReuse)`
in `WorkerSchedulerService.RestoreKvAsync` after the StatePut. Outcomes:

| Stored hash | Slot hash | Flag | Outcome | Coordinator action |
|---|---|---|---|---|
| empty | empty | — | `Skip` | Proceed (pre-#289 back-compat or META failure) |
| empty | known | — | `Skip` | Proceed (no stored identity to check) |
| known | empty | — | `Skip` | Proceed (META failed, can't verify) |
| known | known | matches | `Proceed` | Proceed (same model, same hash) |
| known | known | **differs** | `Abort` | Erase slot, re-prefill on the correct model |
| known | known | differs, `ALLOW=true` | `WarnAndProceed` | Log warning, proceed (likely corrupt decode) |

Operational implications:

- **Same model across P/D phases** is the only safe configuration. Workers that run
  the same GGUF file produce the same `model_hash`, so cross-worker restores
  (e.g. RTX prefill → P100 decode) work as long as both load the same model file.
- **Cross-quantization P/D is mathematically broken** (Q3_K prefill KV ≠ Q5_K weights).
  The guard would correctly `Abort` such a restore. Operators wanting this must set
  `HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE=true` and accept the corrupt-decode risk.
- The `model_hash` is computed once at model load time (SHA-256 of the GGUF file) and
  cached on the `llama_model` struct (`llama_model_hash()` in `include/llama.h`).
  The hash is stable for the model's lifetime; rebuilding the same GGUF produces a
  different hash.
- See `src/core/Hydra.Core/Services/CrossModelGuard.cs` for the pure function and
  `src/core/Tests.Core/CrossModelGuardTests.cs` for the test matrix. The
  `hydra_cross_model_kv_proceeded_total` / `_skipped_total` / `_warned_total` /
  `_aborted_total` Prometheus counters expose the decision distribution.

## Cross-Model KV Safety Validation (Issue #470)

The STATE_PUT RPC now returns model identity and a validation flag (`model_match`) in the response metadata. The Coordinator checks `model_match` before proceeding to the HTTP decode call. This closes the gap where KV state was blindly written without confirming compatibility with the resident model.

**Current behavior**: `model_match` is always `true` (validation infrastructure in place; actual KV identity check requires model identity in the KV blob header, which is future work).

**Future enhancement**: Add model identity to the KV blob header (after the token ID header), then compare with resident model in STATE_PUT. When mismatch detected, return `model_match: false` and Coordinator will abort and re-prefill.

**Metrics**: The Coordinator increments `hydra_cross_model_kv_aborted_total` when `model_match` is false.

## Streaming Behavior
- Payloads > 1 MB MUST be streamed in chunks (default 256 KB read/write buffer)
- Server MUST NOT buffer entire payload in memory before processing
- For GET: server uses sendfile() when payload is a file on tmpfs
- For PUT: server writes directly to tmpfs file while reading from socket

## Connection Lifecycle
- Persistent connections: client opens once, sends multiple requests
- Server reads requests in a loop until client disconnects
- No request pipelining: wait for response before sending next request

## Error Handling
- If magic bytes don't match: close connection immediately
- If payload_len exceeds configured max: respond with ERROR, close
- Network errors: client retries with exponential backoff (3 attempts)

## HYDR-19 (Phase 1.5-2) additions

- HEAD_REGISTER (0x50) keeps the 32-byte fixed `HeadRegisterPayload` layout; optional capability manifest (engine, engine_version, model_alias, weights_id, kv_quant, max_slots, capabilities) is carried in the request trace field as JSON, defaulting to `llama-shim` when absent.
- BasaltPipeAdapter drives `basalt --serve` over native stdio: INFO/READY handshake, stderr drain, PROMPT/PROMPTI + PMATCH + BGEN/BT/BDONE/PFREE + BSTOP, solo GEN/GENT fallback, CONV telemetry.
- V2SchedulerService/AffinityRouter now resolve per-model `CompatTuple` from registered Head manifests instead of a single static template.
- Basalt `--grammar` (`grammar=`/`gprompt=`) and `--vision` (`ENC`/`GENI`) are passed through as launch flags (`BasaltLaunchOptions.Grammar`/`Vision`) and advertised via the `grammar`/`vision` capability bits. Live exercise of grammar/vision is deferred to the RTX 5060 Ti cutover follow-up (GPU 0 untouched).
