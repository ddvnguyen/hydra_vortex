#pragma once

#include <cstdint>
#include <cstddef>

// Hydra V2 binary wire structs (POC1-1 / HYDR-5).
// Cross-language packed layouts shared with C# Hydra.Shared.V2.
// All structs are packed (no padding except explicit pad bytes) and
// little-endian on the wire (x86-64 native).
//
// Magic for the outer framing is unchanged from V1: 0x4859.

static constexpr std::uint16_t HYDRA_V2_MAGIC = 0x4859;
static constexpr std::uint16_t HYDRA_V2_ABI_VERSION = 1;

// V2 opcodes (0x50-0x5F). 0x50-0x56 defined; 0x57-0x5F reserved.
enum HydraV2OpCode : std::uint8_t {
    HYDRA_V2_OP_HEAD_REGISTER  = 0x50,
    HYDRA_V2_OP_HEAD_HEARTBEAT = 0x51,
    HYDRA_V2_OP_PREFIX_DELTA   = 0x52,
    HYDRA_V2_OP_EXEC_REQUEST   = 0x53,
    HYDRA_V2_OP_TOKEN_EVENT    = 0x54,
    HYDRA_V2_OP_ABORT          = 0x55,
    HYDRA_V2_OP_SLOT_EVICT     = 0x56,
};

#pragma pack(push, 1)
struct HydraV2HeadRegister {
    std::uint16_t abi_version;     // 0
    std::uint8_t  flags;           // 2
    std::uint32_t gpu_count;       // 3
    std::uint8_t  _pad0;           // 7
    std::uint64_t total_vram_bytes;// 8
    std::uint64_t max_concurrent;  // 16
    std::uint64_t boot_id;         // 24
}; // 32
static_assert(sizeof(HydraV2HeadRegister) == 32, "HeadRegister size mismatch");

struct HydraV2HeadHeartbeat {
    std::uint16_t abi_version;     // 0
    std::uint32_t active_slots;    // 2
    std::uint32_t free_slots;      // 6
    std::uint64_t uptime_ms;       // 10
    std::uint64_t last_evict_ts_ms;// 18
    std::uint64_t queue_depth;     // 26
}; // 34
static_assert(sizeof(HydraV2HeadHeartbeat) == 34, "HeadHeartbeat size mismatch");

struct HydraV2PrefixDelta {
    std::uint16_t abi_version;     // 0
    std::uint8_t  op;              // 2
    std::uint8_t  kind;            // 3
    std::uint8_t  _pad0[4];        // 4
    std::uint64_t block_hash;      // 8
    std::uint64_t token_start;     // 16
    std::uint32_t token_count;     // 24
}; // 28
static_assert(sizeof(HydraV2PrefixDelta) == 28, "PrefixDelta size mismatch");

struct HydraV2ExecRequest {
    std::uint32_t abi_version;     // 0
    std::uint8_t  decode_mode;     // 4
    std::uint8_t  quant;           // 5
    std::uint8_t  _pad0[2];        // 6
    std::uint64_t prompt_hash;     // 8
    std::uint32_t max_tokens;      // 16
    float         temperature;     // 20
    float         top_p;           // 24
}; // 28
static_assert(sizeof(HydraV2ExecRequest) == 28, "ExecRequest size mismatch");

struct HydraV2TokenEvent {
    std::uint64_t request_id;      // 0
    std::uint32_t token_count;     // 8
    std::uint8_t  _pad0[4];        // 12
    std::uint64_t n_past;          // 16
    float         logprob;         // 24
}; // 28
static_assert(sizeof(HydraV2TokenEvent) == 28, "TokenEvent size mismatch");

struct HydraV2Abort {
    std::uint64_t request_id;      // 0
    std::uint8_t  reason;          // 8
}; // 9
static_assert(sizeof(HydraV2Abort) == 9, "Abort size mismatch");

struct HydraV2SlotEvict {
    std::uint64_t slot_id;         // 0
    std::uint64_t request_id;      // 8
    std::uint8_t  reason;          // 16
}; // 17
static_assert(sizeof(HydraV2SlotEvict) == 17, "SlotEvict size mismatch");
#pragma pack(pop)
