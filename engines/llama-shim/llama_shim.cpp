// llama-shim (HYDR-6 / POC1-2): thin engine shim around UNMODIFIED upstream libllama.so.
//
// Speaks the Hydra V2 wire protocol (engines/common/hydra_ipc.h) over a local
// Unix Domain Socket. Links at build time against the prebuilt upstream library
// (-llama) so the acceptance check "libllama.so is the clean upstream library"
// is satisfied by construction: no fork opcodes, no patching, no dlopen tricks.
//
// Wire framing (mirrors Hydra.Shared Protocol + HydraV2Codec, little-endian):
//   request : 16B {u16 magic=0x4859, u8 op, u8 flags, u16 keyLen, u64 payloadLen, u16 traceLen}
//             + key + payload + trace
//   response: 12B {u8 status, u24 metaLen, u64 payloadLen} + meta + payload
//   stream  : [u32 frameLen][28B TokenEventPayload + text bytes] per token,
//             terminated by [u32 frameLen=0] end-of-stream marker.
//
// Opcodes (V2 space 0x50-0x56 + engine info 0x41):
//   0x41 ENGINE_INFO  — payload empty; response meta = JSON model info
//   0x53 EXEC_REQUEST — payload = HydraV2ExecRequest (28B); prompt in trace, or after the struct;
//                       key = request id (decimal string). Streams token events as
//                       [u32 len][HydraV2TokenEvent 28B + UTF-8 text] frames.
//   0x55 ABORT        — payload = HydraV2Abort (9B); cancels in-flight decode
//   0x56 SLOT_EVICT   — payload = HydraV2SlotEvict (17B); ignored (the shim evicts its own LRU slot)
//
// A POSIX shared-memory ring buffer (shm_open) mirrors every token event for
// low-latency side-channel reads. The UDS stream is authoritative.
//
// Build (host RTX 3060, sm_86):
//   g++ -O2 -std=c++20 -I<llama-cpp>/include -I<llama-cpp>/ggml/include -I../common \
//       llama_shim.cpp -o llama_shim \
//       -L/mnt/SSD/llama-cpp-qwen4/bin -llama \
//       -Wl,-rpath,/mnt/SSD/llama-cpp-qwen4/bin -lpthread -lrt

#include <algorithm>
#include <atomic>
#include <cerrno>
#include <csignal>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_set>
#include <vector>

#include <fcntl.h>
#include <poll.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <sys/un.h>
#include <time.h>
#include <unistd.h>

#include "hydra_ipc.h"
#include "llama.h"

// ---------------------------------------------------------------------------
// Wire helpers (little-endian, packed — matches hydra_ipc.h / HydraV2Codec).
// ---------------------------------------------------------------------------
static void put_u16(uint8_t * p, uint16_t v) { p[0] = uint8_t(v); p[1] = uint8_t(v >> 8); }
static void put_u32(uint8_t * p, uint32_t v) {
    p[0] = uint8_t(v); p[1] = uint8_t(v >> 8); p[2] = uint8_t(v >> 16); p[3] = uint8_t(v >> 24);
}
static void put_u64(uint8_t * p, uint64_t v) {
    for (int i = 0; i < 8; ++i) p[i] = uint8_t(v >> (8 * i));
}
static uint16_t get_u16(const uint8_t * p) { return uint16_t(p[0]) | (uint16_t(p[1]) << 8); }
static uint32_t get_u32(const uint8_t * p) {
    return uint32_t(p[0]) | (uint32_t(p[1]) << 8) | (uint32_t(p[2]) << 16) | (uint32_t(p[3]) << 24);
}
static uint64_t get_u64(const uint8_t * p) {
    uint64_t v = 0;
    for (int i = 7; i >= 0; --i) v = (v << 8) | p[i];
    return v;
}

// ---------------------------------------------------------------------------
// SHM ring buffer: fixed slot array, single producer (shim), multiple readers.
// Slot layout uses seqlock convention for lock-free reads.
// ---------------------------------------------------------------------------
struct ShmSlot {
    uint64_t seq;                       // odd = writing, even = stable (seq*2 / seq*2+1)
    uint8_t  payload[28];               // HydraV2TokenEvent
    uint32_t text_len;
    char     text[256];
};
struct ShmRing {
    uint64_t write_seq;
    uint32_t slot_count;
    uint32_t _pad;
    ShmSlot  slots[];
};

static const uint32_t SHM_SLOT_COUNT = 64;
static const size_t   SHM_SIZE = sizeof(ShmRing) + SHM_SLOT_COUNT * sizeof(ShmSlot);

static ShmRing * g_shm = nullptr;
static std::string g_shm_name;

static bool shm_init(const char * path) {
    int fd = shm_open(path, O_CREAT | O_RDWR, 0600);
    if (fd < 0) { perror("shm_open"); return false; }
    if (ftruncate(fd, (off_t)SHM_SIZE) < 0) { perror("ftruncate"); close(fd); return false; }
    void * p = mmap(nullptr, SHM_SIZE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    close(fd);
    if (p == MAP_FAILED) { perror("mmap"); return false; }
    g_shm = (ShmRing *)p;
    g_shm_name = path;
    if (g_shm->slot_count != SHM_SLOT_COUNT) {
        g_shm->write_seq = 0;
        g_shm->slot_count = SHM_SLOT_COUNT;
        for (uint32_t i = 0; i < SHM_SLOT_COUNT; ++i) {
            g_shm->slots[i].seq = 0;
            g_shm->slots[i].text_len = 0;
        }
        std::atomic_thread_fence(std::memory_order_release);
    } else {
        // Clear any odd seqlocks left behind if a previous shim was SIGKILLed mid-write.
        bool cleared = false;
        for (uint32_t i = 0; i < SHM_SLOT_COUNT; ++i) {
            if ((g_shm->slots[i].seq & 1ULL) != 0) {
                g_shm->slots[i].seq = 0;
                g_shm->slots[i].text_len = 0;
                cleared = true;
            }
        }
        if (cleared) std::atomic_thread_fence(std::memory_order_release);
    }
    return true;
}

static void shm_cleanup() {
    if (g_shm) {
        munmap(g_shm, SHM_SIZE);
        g_shm = nullptr;
    }
    if (!g_shm_name.empty()) {
        shm_unlink(g_shm_name.c_str());
        g_shm_name.clear();
    }
}

static void shm_publish(const uint8_t * token_event_28, uint32_t text_len, const char * text) {
    if (!g_shm) return;
    uint64_t seq = ++g_shm->write_seq;
    uint32_t idx = uint32_t(seq % SHM_SLOT_COUNT);
    ShmSlot & slot = g_shm->slots[idx];
    slot.seq = seq * 2 + 1;  // mark writing
    std::memcpy(slot.payload, token_event_28, 28);
    uint32_t copy = text_len < sizeof(slot.text) ? text_len : (uint32_t)(sizeof(slot.text) - 1);
    std::memcpy(slot.text, text, copy);
    slot.text[copy] = '\0';
    slot.text_len = copy;
    std::atomic_thread_fence(std::memory_order_release);
    slot.seq = seq * 2;      // mark stable
}

// ---------------------------------------------------------------------------
// Globals — protected by g_engine_mutex. The shim accepts multiple UDS
// connections but serializes all decode work through a single lock because
// llama_context is not thread-safe.
// ---------------------------------------------------------------------------
static std::mutex g_abort_mutex;           // guards g_aborted; taken while decoding
static std::unordered_set<uint64_t> g_aborted;
static std::atomic<bool> g_running{true};
static std::atomic<bool> g_model_loaded{false};
static std::atomic<uint32_t> g_in_flight{0};
static std::atomic<int64_t> g_last_progress_ns{0};
static uint64_t g_instance_id = 0;
static std::mutex g_engine_mutex;          // guards g_ctx / g_sampler / KV state

static llama_model  * g_model   = nullptr;
static llama_context * g_ctx    = nullptr;
static const llama_vocab * g_vocab = nullptr;
static llama_sampler * g_sampler = nullptr;

static constexpr int kSocketTimeoutSec = 10;
static constexpr size_t kMaxWorkers = 32;

static int64_t monotonic_now_ns() {
    struct timespec ts{};
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000LL + (int64_t)ts.tv_nsec;
}

static void touch_progress() {
    g_last_progress_ns.store(monotonic_now_ns(), std::memory_order_release);
}

static void configure_client_socket(int fd) {
    struct timeval tv{};
    tv.tv_sec = kSocketTimeoutSec;
    tv.tv_usec = 0;
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));
}

static bool client_disconnected(int fd) {
    struct pollfd pfd{fd, POLLIN | POLLHUP | POLLERR, 0};
    int r = poll(&pfd, 1, 0);
    if (r < 0) return errno != EINTR;
    if (r == 0) return false;
    if (pfd.revents & (POLLHUP | POLLERR | POLLNVAL)) return true;
    if (pfd.revents & POLLIN) {
        char b = 0;
        ssize_t n = recv(fd, &b, 1, MSG_PEEK | MSG_DONTWAIT);
        if (n == 0) return true;
        if (n < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR) return true;
    }
    return false;
}

// ---------------------------------------------------------------------------
// UDS I/O helpers
// ---------------------------------------------------------------------------
static bool read_exact(int fd, void * buf, size_t n) {
    auto * p = (uint8_t *)buf;
    size_t got = 0;
    while (got < n) {
        ssize_t r = read(fd, p + got, n - got);
        if (r < 0) {
            if (errno == EINTR && g_running.load(std::memory_order_acquire)) continue;
            return false;
        }
        if (r == 0) return false;
        got += (size_t)r;
    }
    return true;
}

static bool write_all(int fd, const void * buf, size_t n) {
    auto * p = (const uint8_t *)buf;
    size_t put = 0;
    while (put < n) {
        ssize_t w = write(fd, p + put, n - put);
        if (w < 0) {
            if (errno == EINTR && g_running.load(std::memory_order_acquire)) continue;
            return false;
        }
        if (w == 0) return false;
        put += (size_t)w;
    }
    return true;
}

static void handle_sigint(int) { g_running.store(false, std::memory_order_release); }

// ---------------------------------------------------------------------------
// Sequence slots + prefix reuse. All state below is guarded by g_engine_mutex.
//
// Each slot is one llama sequence that keeps its KV after a request finishes.
// Hybrid/recurrent models (Qwen3.5: attention + SSM layers) cannot roll the
// recurrent state back to an arbitrary position, so the shim snapshots that
// part at prompt boundaries (public llama_state_seq_*_ext API, PARTIAL_ONLY)
// and resumes from the newest snapshot inside the common prefix.
// ---------------------------------------------------------------------------
struct Checkpoint { size_t n; std::vector<uint8_t> data; };
struct Slot {
    std::vector<llama_token> tokens;   // exactly what the sequence holds
    std::vector<Checkpoint>  ckpts;    // ascending by n
    uint64_t last_used = 0;
};
struct SlotPlan { int slot; size_t n_cached; int evicted_slot; };

static constexpr size_t kBlockTokens     = 128;   // Hydra.Core BlockHashChain.TokensPerBlock
static constexpr size_t kCheckpointEvery = 1024;
static constexpr size_t kMaxCheckpoints  = 6;     // per slot
static constexpr size_t kBatch           = 512;

static std::vector<Slot> g_slots;
static uint64_t g_use_counter = 0;
static bool     g_needs_ckpt  = false;
static FILE *   g_token_ts    = nullptr;          // HYDRA_SHIM_TOKEN_TS measurement hook

static void slot_clear(int id) {
    llama_memory_seq_rm(llama_get_memory(g_ctx), id, -1, -1);
    g_slots[size_t(id)].tokens.clear();
    g_slots[size_t(id)].ckpts.clear();
}

static void slot_checkpoint(int id) {
    if (!g_needs_ckpt) return;
    Slot & s = g_slots[size_t(id)];
    const size_t n = s.tokens.size();
    if (!s.ckpts.empty() && s.ckpts.back().n >= n) return;
    Checkpoint c{n, {}};
    c.data.resize(llama_state_seq_get_size_ext(g_ctx, id, LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY));
    if (c.data.empty() || llama_state_seq_get_data_ext(g_ctx, c.data.data(), c.data.size(), id,
                                                       LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY) != c.data.size()) {
        fprintf(stderr, "[shim] checkpoint at %zu failed\n", n);
        return;
    }
    // Keep the oldest snapshot (shared system prompt) and drop the next one.
    if (s.ckpts.size() >= kMaxCheckpoints) s.ckpts.erase(s.ckpts.begin() + 1);
    s.ckpts.push_back(std::move(c));
}

static size_t slot_usable_prefix(const Slot & s, const std::vector<llama_token> & prompt) {
    // At least one prompt token must be decoded to obtain logits.
    const size_t limit = std::min(s.tokens.size(), prompt.size() - 1);
    size_t lcp = 0;
    while (lcp < limit && s.tokens[lcp] == prompt[lcp]) ++lcp;
    if (lcp == s.tokens.size() || !g_needs_ckpt) return lcp;
    for (auto it = s.ckpts.rbegin(); it != s.ckpts.rend(); ++it)
        if (it->n <= lcp) return it->n;
    return 0;
}

// Pick a slot and bring its sequence to exactly the reused prefix.
static SlotPlan slot_acquire(const std::vector<llama_token> & prompt) {
    int best = -1, lru = 0;
    size_t best_n = 0;
    for (int i = 0; i < int(g_slots.size()); ++i) {
        const size_t n = slot_usable_prefix(g_slots[size_t(i)], prompt);
        if (n > best_n) { best_n = n; best = i; }
        if (g_slots[size_t(i)].last_used < g_slots[size_t(lru)].last_used) lru = i;
    }
    // Do not destroy a long unrelated conversation for a small shared prefix.
    const bool reuse = best >= 0 &&
        (best_n * 2 >= g_slots[size_t(best)].tokens.size() || best_n * 2 >= prompt.size());
    const int id = reuse ? best : lru;
    Slot & s = g_slots[size_t(id)];
    s.last_used = ++g_use_counter;
    if (!reuse) {
        const bool occupied = !g_slots[size_t(id)].tokens.empty();
        const int evicted = occupied ? id : -1;
        slot_clear(id);
        return {id, 0, evicted};
    }

    if (best_n < s.tokens.size()) {
        bool ok = true;
        if (g_needs_ckpt) {
            ok = false;
            for (auto & c : s.ckpts)
                if (c.n == best_n)
                    ok = llama_state_seq_set_data_ext(g_ctx, c.data.data(), c.data.size(), id,
                                                      LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY) == c.data.size();
        }
        ok = ok && llama_memory_seq_rm(llama_get_memory(g_ctx), id, llama_pos(best_n), -1);
        if (!ok) {
            fprintf(stderr, "[shim] slot %d rollback to %zu failed, cold prefill\n", id, best_n);
            const bool occupied2 = !g_slots[size_t(id)].tokens.empty();
            const int evicted2 = occupied2 ? id : -1;
            slot_clear(id);
            return {id, 0, evicted2};
        }
        s.tokens.resize(best_n);
        while (!s.ckpts.empty() && s.ckpts.back().n > best_n) s.ckpts.pop_back();
    }
    return {id, best_n, -1};
}

// Decode `n` tokens onto a slot; logits are produced for the last one only.
static bool slot_decode(int id, const llama_token * toks, size_t n, bool want_logits) {
    Slot & s = g_slots[size_t(id)];
    std::vector<llama_token>    tok(toks, toks + n);
    std::vector<llama_pos>      pos(n);
    std::vector<int32_t>        n_seq(n, 1);
    llama_seq_id                sid = id;
    std::vector<llama_seq_id *> seq(n, &sid);
    std::vector<int8_t>         logits(n, 0);
    for (size_t i = 0; i < n; ++i) pos[i] = llama_pos(s.tokens.size() + i);
    logits.back() = want_logits ? 1 : 0;

    llama_batch batch{};
    batch.n_tokens = int32_t(n);
    batch.token    = tok.data();
    batch.pos      = pos.data();
    batch.n_seq_id = n_seq.data();
    batch.seq_id   = seq.data();
    batch.logits   = logits.data();
    const int ret = llama_decode(g_ctx, batch);
    if (ret != 0) { fprintf(stderr, "[shim] llama_decode failed (%d) slot=%d n=%zu\n", ret, id, n); return false; }
    s.tokens.insert(s.tokens.end(), tok.begin(), tok.end());
    return true;
}

static bool take_abort(uint64_t request_id) {
    std::lock_guard<std::mutex> lock(g_abort_mutex);
    return g_aborted.erase(request_id) > 0;
}

// ---------------------------------------------------------------------------
// Decode loop for one request. Streams token events back over the client fd.
// Caller MUST hold g_engine_mutex. The slot always matches `Slot::tokens` on
// return: a failed decode clears it.
// ---------------------------------------------------------------------------
static bool run_request(int client_fd, uint64_t request_id, const SlotPlan & plan,
                        const std::vector<llama_token> & prompt, uint32_t max_tokens,
                        float temperature, float top_p) {
    const uint8_t eos_frame[4] = {0, 0, 0, 0};
    const size_t n_prompt = prompt.size();
    const size_t last_block = (n_prompt - 1) / kBlockTokens * kBlockTokens;
    Slot & slot = g_slots[size_t(plan.slot)];

    // --- prefill the uncached suffix, stopping at snapshot positions ------
    const int64_t t0 = llama_time_us();
    while (slot.tokens.size() < n_prompt) {
        if (!g_running.load(std::memory_order_acquire) || client_disconnected(client_fd)) {
            fprintf(stderr, "[shim] request %llu client disconnected during prefill\n", (unsigned long long)request_id);
            return false;
        }
        if (take_abort(request_id)) {
            fprintf(stderr, "[shim] request %llu aborted during prefill\n", (unsigned long long)request_id);
            write_all(client_fd, eos_frame, 4);
            return true;
        }
        const size_t at = slot.tokens.size();
        size_t end = std::min(n_prompt, at + kBatch);
        if (at < last_block) end = std::min(end, last_block);
        end = std::min(end, (at / kCheckpointEvery + 1) * kCheckpointEvery);
        if (!slot_decode(plan.slot, prompt.data() + at, end - at, end == n_prompt)) {
            slot_clear(plan.slot);
            return false;
        }
        touch_progress();
        if (end == n_prompt || end == last_block || end % kCheckpointEvery == 0) slot_checkpoint(plan.slot);
    }
    const int64_t t1 = llama_time_us();

    llama_sampler * smpl = g_sampler;
    if (temperature > 0.0f) {
        smpl = llama_sampler_chain_init(llama_sampler_chain_default_params());
        if (top_p > 0.0f && top_p < 1.0f) llama_sampler_chain_add(smpl, llama_sampler_init_top_p(top_p, 1));
        llama_sampler_chain_add(smpl, llama_sampler_init_temp(temperature));
        llama_sampler_chain_add(smpl, llama_sampler_init_dist(LLAMA_DEFAULT_SEED));
    }

    // --- decode loop ------------------------------------------------------
    char piece_buf[512];
    uint32_t produced = 0;
    bool ok = true;
    std::vector<uint8_t> frame;
    while (produced < max_tokens && slot.tokens.size() < llama_n_ctx_seq(g_ctx) && g_running.load(std::memory_order_acquire)) {
        if (client_disconnected(client_fd)) {
            fprintf(stderr, "[shim] request %llu client disconnected during decode\n", (unsigned long long)request_id);
            ok = false;
            break;
        }
        if (take_abort(request_id)) {
            fprintf(stderr, "[shim] request %llu aborted\n", (unsigned long long)request_id);
            break;
        }
        const llama_token next = llama_sampler_sample(smpl, g_ctx, -1);
        if (llama_vocab_is_eog(g_vocab, next)) break;

        const int32_t piece_len = std::max(0, llama_token_to_piece(
            g_vocab, next, piece_buf, (int32_t)sizeof(piece_buf), 0, false));

        // One write per frame: [u32 len][28B TokenEvent][text bytes]
        frame.assign(4 + 28 + size_t(piece_len), 0);
        uint8_t * ev = frame.data() + 4;
        put_u32(frame.data(), 28 + uint32_t(piece_len));
        put_u64(ev, request_id);
        put_u32(ev + 8, produced + 1);
        put_u64(ev + 16, slot.tokens.size());
        std::memcpy(ev + 28, piece_buf, size_t(piece_len));   // logprob stays 0 (not computed)
        if (g_token_ts) {
            struct timespec ts; clock_gettime(CLOCK_MONOTONIC, &ts);
            fprintf(g_token_ts, "%llu %u %lld\n", (unsigned long long)request_id, produced + 1,
                    (long long)ts.tv_sec * 1000000000LL + ts.tv_nsec);
        }
        if (!write_all(client_fd, frame.data(), frame.size())) { ok = false; break; }
        shm_publish(ev, uint32_t(piece_len), std::string(piece_buf, size_t(piece_len)).c_str());

        if (!slot_decode(plan.slot, &next, 1, true)) { slot_clear(plan.slot); ok = false; break; }
        touch_progress();
        ++produced;
    }
    const int64_t t2 = llama_time_us();
    if (smpl != g_sampler) llama_sampler_free(smpl);
    if (g_token_ts) fflush(g_token_ts);

    fprintf(stderr, "[shim] done id=%llu slot=%d n_prompt=%zu n_cached=%zu prefill_ms=%.1f n_gen=%u decode_ms=%.1f ok=%d\n",
            (unsigned long long)request_id, plan.slot, n_prompt, plan.n_cached,
            (t1 - t0) / 1000.0, produced, (t2 - t1) / 1000.0, ok);

    // End-of-stream marker: zero-length frame signals completion.
    return ok && write_all(client_fd, eos_frame, 4);
}

// 12B response header + JSON meta, no payload.
static bool write_response(int fd, uint8_t status, const std::string & meta) {
    std::vector<uint8_t> buf(12 + meta.size(), 0);
    buf[0] = status;
    buf[1] = uint8_t(meta.size()); buf[2] = uint8_t(meta.size() >> 8); buf[3] = uint8_t(meta.size() >> 16);
    std::memcpy(buf.data() + 12, meta.data(), meta.size());
    return write_all(fd, buf.data(), buf.size());
}

struct InFlightGuard {
    InFlightGuard() {
        touch_progress();
        g_in_flight.fetch_add(1, std::memory_order_acq_rel);
    }
    ~InFlightGuard() {
        g_in_flight.fetch_sub(1, std::memory_order_acq_rel);
    }
};

// ---------------------------------------------------------------------------
// Connection handler
// ---------------------------------------------------------------------------
static void handle_client(int client_fd) {
    configure_client_socket(client_fd);
    for (;;) {
        if (!g_running.load(std::memory_order_acquire)) break;
        uint8_t hdr[16];
        if (!read_exact(client_fd, hdr, sizeof(hdr))) break;

        uint16_t magic = get_u16(hdr);
        uint8_t  op    = hdr[2];
        uint16_t key_len     = get_u16(hdr + 4);
        uint64_t payload_len = get_u64(hdr + 6);
        uint16_t trace_len   = get_u16(hdr + 14);

        if (magic != 0x4859) { fprintf(stderr, "[shim] bad magic 0x%04x\n", magic); break; }
        if (payload_len > (16u << 20) || trace_len > (16u << 20)) break;

        std::vector<uint8_t> key(key_len), payload(payload_len), trace(trace_len);
        if (key_len && !read_exact(client_fd, key.data(), key_len)) break;
        if (payload_len && !read_exact(client_fd, payload.data(), payload_len)) break;
        if (trace_len && !read_exact(client_fd, trace.data(), trace_len)) break;

        if (op == 0x41) { // ENGINE_INFO (lock-free)
            const bool loaded = g_model_loaded.load(std::memory_order_acquire);
            const uint32_t in_flight = g_in_flight.load(std::memory_order_acquire);
            const int64_t last_progress = g_last_progress_ns.load(std::memory_order_acquire);
            const int64_t now_ns = monotonic_now_ns();
            char meta_buf[512];
            snprintf(meta_buf, sizeof(meta_buf),
                     R"({"engine":"llama-shim","abi":1,"model_loaded":%s,"slots":%zu,"in_flight":%u,"last_progress_ns":%lld,"now_ns":%lld,"instance_id":%llu})",
                     (loaded ? "true" : "false"), g_slots.size(), in_flight,
                     (long long)last_progress, (long long)now_ns,
                     (unsigned long long)g_instance_id);
            std::string meta = meta_buf;
            uint8_t rh[12];
            rh[0] = 0; // Ok
            uint32_t meta_len = (uint32_t)meta.size();
            rh[1] = uint8_t(meta_len); rh[2] = uint8_t(meta_len >> 8); rh[3] = uint8_t(meta_len >> 16);
            put_u64(rh + 4, 0);
            if (!write_all(client_fd, rh, sizeof(rh))) break;
            if (!write_all(client_fd, meta.data(), meta.size())) break;
            continue;
        }

        if (op == 0x53) { fprintf(stderr, "[shim] EXEC_REQUEST op=0x53 key_len=%u payload_len=%llu trace_len=%u\n", key_len, (unsigned long long)payload_len, trace_len); // EXEC_REQUEST
            if (payload_len < 28) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                write_all(client_fd, rh, sizeof(rh));
                continue;
            }
            // FIX: key is a raw byte vector with no NUL terminator; use a
            // bounded copy before strtoull to avoid overrunning the buffer.
            std::string key_str((const char *)key.data(), key_len);
            uint64_t request_id = strtoull(key_str.c_str(), nullptr, 10);
            uint8_t  decode_mode = payload[4];   // ExecRequestPayload.DecodeMode (offset 4)
            uint32_t max_tokens  = get_u32(payload.data() + 16);
            // traceLen is u16: prompts over 64 KiB travel after the 28B struct.
            if (payload_len > 28) trace.assign(payload.begin() + 28, payload.end());
            const size_t trace_size = trace.size();

            // Resolve the trace field into prompt token IDs. DecodeMode bit 0
            // (kTokenIds) means the trace is little-endian int32 token IDs the
            // Main already produced — prefill them directly, no re-tokenization
            // (and therefore no tokenizer drift). Bit 0 clear means the trace is
            // UTF-8 prompt text to tokenize here.
            const int32_t n_vocab_exec = llama_vocab_n_tokens(g_vocab);
            std::vector<llama_token> prompt_tokens;
            bool exec_bad_request = false;
            if ((decode_mode & 0x01) != 0) {
                if (trace_size == 0 || (trace_size % 4) != 0) {
                    fprintf(stderr, "[shim] kTokenIds trace_size=%zu not a multiple of 4\n", trace_size);
                    exec_bad_request = true;
                } else {
                    size_t n_ids = trace_size / 4;
                    prompt_tokens.reserve(n_ids);
                    for (size_t i = 0; i < n_ids; ++i) {
                        int32_t tok = (int32_t)get_u32(trace.data() + i * 4); // little-endian
                        if (tok < 0 || tok >= n_vocab_exec) {
                            fprintf(stderr, "[shim] token id %d out of range [0,%d)\n", tok, n_vocab_exec);
                            exec_bad_request = true;
                            break;
                        }
                        prompt_tokens.push_back((llama_token)tok);
                    }
                }
            } else {
                std::string prompt((const char *)trace.data(), trace_size);
                std::vector<llama_token> tmp(size_t(n_vocab_exec) + 16);
                int32_t n_prompt = llama_tokenize(g_vocab, prompt.c_str(), (int32_t)prompt.size(),
                                                  tmp.data(), (int32_t)tmp.size(), true, false);
                if (n_prompt <= 0) {
                    fprintf(stderr, "[shim] tokenize failed (%d)\n", n_prompt);
                    exec_bad_request = true;
                } else {
                    prompt_tokens.assign(tmp.begin(), tmp.begin() + n_prompt);
                }
            }
            if (exec_bad_request) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                write_all(client_fd, rh, sizeof(rh));
                continue;
            }

            if (prompt_tokens.size() >= llama_n_ctx_seq(g_ctx)) {
                fprintf(stderr, "[shim] prompt %zu exceeds slot context %u\n", prompt_tokens.size(), llama_n_ctx_seq(g_ctx));
                if (!write_response(client_fd, 5, R"({"error":"prompt exceeds slot context"})")) break;
                continue;
            }
            float temperature = 0.0f, top_p = 1.0f;
            std::memcpy(&temperature, payload.data() + 20, 4);
            std::memcpy(&top_p, payload.data() + 24, 4);

            // One GPU = one compute task: requests are serialized, KV is not.
            std::lock_guard<std::mutex> lock(g_engine_mutex);
            if (!g_running.load(std::memory_order_acquire) ||
                take_abort(request_id) ||
                client_disconnected(client_fd)) {
                fprintf(stderr, "[shim] request %llu cancelled before slot_acquire\n",
                        (unsigned long long)request_id);
                break;
            }
            InFlightGuard in_flight_guard;
            const SlotPlan plan = slot_acquire(prompt_tokens);
            char meta[128];
            snprintf(meta, sizeof(meta), R"({"slot_id":%d,"prompt_tokens":%zu,"cached_tokens":%zu,"evicted_slot":%d})",
                     plan.slot, prompt_tokens.size(), plan.n_cached, plan.evicted_slot);
            if (!write_response(client_fd, 0, meta)) break;
            // A failed stream has no in-band error frame; close so the client
            // sees a truncated stream instead of a clean end.
            if (!run_request(client_fd, request_id, plan, prompt_tokens, max_tokens, temperature, top_p)) break;
            continue;
        }

        if (op == 0x55) { // ABORT
            uint64_t request_id = 0;
            if (payload_len >= 9) request_id = get_u64(payload.data());
            fprintf(stderr, "[shim] ABORT received: request_id=%llu payload_len=%llu abort_flag_set\n",
                    (unsigned long long)request_id, (unsigned long long)payload_len);
            {
                std::lock_guard<std::mutex> lock(g_abort_mutex);
                if (g_aborted.size() > 1024) g_aborted.clear();   // late aborts are never consumed
                g_aborted.insert(request_id);
            }
            uint8_t rh[12] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
            write_all(client_fd, rh, sizeof(rh));
            continue;
        }

        if (op == 0x56) { // SLOT_EVICT
            if (payload_len < 17) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                write_all(client_fd, rh, sizeof(rh));
                continue;
            }
            uint64_t slot_id = get_u64(payload.data());
            if (slot_id >= g_slots.size()) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                write_all(client_fd, rh, sizeof(rh));
                continue;
            }
            {
                std::lock_guard<std::mutex> lock(g_engine_mutex);
                slot_clear((int)slot_id);
            }
            uint8_t rh[12] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
            write_all(client_fd, rh, sizeof(rh));
            continue;
        }

        // Unknown opcode: NotImplemented
        uint8_t rh[12] = {6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
        write_all(client_fd, rh, sizeof(rh));
    }
    close(client_fd);
}

// ---------------------------------------------------------------------------
// main
// ---------------------------------------------------------------------------
int main(int argc, char ** argv) {
    if (argc < 3) {
        fprintf(stderr,
            "Usage: %s <model.gguf> <uds_path> [--n-gpu-layers N] [--ctx N] [--slots N] [--shm /name] [--threads N]\n"
            "  Links UNMODIFIED upstream libllama.so; serves Hydra V2 protocol over UDS.\n",
            argv[0]);
        return 1;
    }
    const char * model_path = argv[1];
    const char * uds_path   = argv[2];
    int n_gpu_layers = -1;
    int n_ctx = 4096;
    int n_threads = 4;
    int n_slots = 4;
    const char * shm_name = nullptr;

    for (int i = 3; i < argc; ++i) {
        if (!strcmp(argv[i], "--n-gpu-layers") && i + 1 < argc) n_gpu_layers = atoi(argv[++i]);
        else if (!strcmp(argv[i], "--ctx") && i + 1 < argc) n_ctx = atoi(argv[++i]);
        else if (!strcmp(argv[i], "--shm") && i + 1 < argc) shm_name = argv[++i];
        else if (!strcmp(argv[i], "--slots") && i + 1 < argc) n_slots = std::max(1, atoi(argv[++i]));
        else if (!strcmp(argv[i], "--threads") && i + 1 < argc) n_threads = atoi(argv[++i]);
    }

    signal(SIGINT, handle_sigint);
    signal(SIGTERM, handle_sigint);
    signal(SIGPIPE, SIG_IGN);

    g_instance_id = ((uint64_t)getpid() << 32) ^ (uint64_t)monotonic_now_ns();
    if (g_instance_id == 0) g_instance_id = 1;

    if (shm_name && !shm_init(shm_name)) {
        fprintf(stderr, "[shim] shm init failed; continuing without ring\n");
    }

    llama_backend_init();

    llama_model_params mp = llama_model_default_params();
    mp.n_gpu_layers = n_gpu_layers;

    g_model = llama_model_load_from_file(model_path, mp);
    if (!g_model) {
        fprintf(stderr, "[shim] failed to load model: %s\n", model_path);
        shm_cleanup();
        return 1;
    }
    g_vocab = llama_model_get_vocab(g_model);

    llama_context_params cp = llama_context_default_params();
    cp.n_ctx           = (uint32_t)n_ctx;
    cp.n_batch         = kBatch;
    cp.n_seq_max       = (uint32_t)n_slots;   // --ctx is split evenly across slots
    cp.n_threads       = n_threads;
    cp.n_threads_batch = n_threads;

    g_ctx = llama_init_from_model(g_model, cp);
    if (!g_ctx) {
        fprintf(stderr, "[shim] failed to create context\n");
        llama_model_free(g_model);
        shm_cleanup();
        return 1;
    }

    g_sampler = llama_sampler_init_greedy();
    g_slots.resize(size_t(n_slots));
    g_needs_ckpt = llama_model_is_hybrid(g_model) || llama_model_is_recurrent(g_model);
    if (const char * ts_path = getenv("HYDRA_SHIM_TOKEN_TS")) g_token_ts = fopen(ts_path, "w");
    fprintf(stderr, "[shim] slots=%d ctx_per_slot=%u checkpoints=%s instance_id=%llu\n",
            n_slots, llama_n_ctx_seq(g_ctx), g_needs_ckpt ? "on" : "off",
            (unsigned long long)g_instance_id);

    fprintf(stderr, "[shim] model loaded: %s (ctx=%u, n_gpu_layers=%d, n_vocab=%d)\n",
            model_path, llama_n_ctx(g_ctx), n_gpu_layers, llama_vocab_n_tokens(g_vocab));

    int listen_fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (listen_fd < 0) { perror("socket"); shm_cleanup(); return 1; }

    struct sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, uds_path, sizeof(addr.sun_path) - 1);
    unlink(uds_path);
    if (bind(listen_fd, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
        perror("bind"); close(listen_fd); shm_cleanup(); return 1;
    }
    if (listen(listen_fd, 8) < 0) {
        perror("listen"); close(listen_fd); unlink(uds_path); shm_cleanup(); return 1;
    }
    g_model_loaded.store(true, std::memory_order_release);
    fprintf(stderr, "[shim] listening on %s\n", uds_path);

    struct WorkerEntry {
        int fd;
        std::atomic<bool> done{false};
        std::thread thread;
    };
    std::vector<std::unique_ptr<WorkerEntry>> workers;

    auto reap_finished_workers = [&workers]() {
        auto it = workers.begin();
        while (it != workers.end()) {
            if ((*it)->done.load(std::memory_order_acquire)) {
                if ((*it)->thread.joinable()) (*it)->thread.join();
                it = workers.erase(it);
            } else {
                ++it;
            }
        }
    };

    // Poll with a timeout: signal() restarts a blocked accept(), and SIGTERM may
    // land on a client thread, so a bare accept() would keep the VRAM until the
    // next connection arrives.
    while (g_running.load(std::memory_order_acquire)) {
        reap_finished_workers();
        struct pollfd pfd{listen_fd, POLLIN, 0};
        if (poll(&pfd, 1, 200) <= 0) continue;
        int client_fd = accept(listen_fd, nullptr, nullptr);
        if (client_fd < 0) {
            if (g_running.load(std::memory_order_acquire) && errno != EINTR) perror("accept");
            continue;
        }
        reap_finished_workers();
        if (workers.size() >= kMaxWorkers) {
            fprintf(stderr, "[shim] max workers (%zu) reached; rejecting connection\n", kMaxWorkers);
            close(client_fd);
            continue;
        }
        auto entry = std::make_unique<WorkerEntry>();
        entry->fd = client_fd;
        WorkerEntry * raw = entry.get();
        entry->thread = std::thread([raw, client_fd]() {
            handle_client(client_fd);
            raw->done.store(true, std::memory_order_release);
        });
        workers.push_back(std::move(entry));
    }

    g_model_loaded.store(false, std::memory_order_release);
    close(listen_fd);
    unlink(uds_path);

    // Wake any worker blocked in read_exact/write_all and join all workers
    // before freeing model/context/SHM so shutdown never triggers UAF.
    for (auto & w : workers) {
        if (!w->done.load(std::memory_order_acquire)) {
            shutdown(w->fd, SHUT_RDWR);
        }
    }
    for (auto & w : workers) {
        if (w->thread.joinable()) w->thread.join();
    }
    workers.clear();

    if (g_token_ts) { fclose(g_token_ts); g_token_ts = nullptr; }
    if (g_sampler) { llama_sampler_free(g_sampler); g_sampler = nullptr; }
    if (g_ctx) { llama_free(g_ctx); g_ctx = nullptr; }
    if (g_model) { llama_model_free(g_model); g_model = nullptr; }
    llama_backend_free();
    shm_cleanup();
    return 0;
}
