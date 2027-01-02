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
#include <chrono>
#include <condition_variable>
#include <csignal>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <system_error>
#include <thread>
#include <unordered_set>
#include <vector>

#include <fcntl.h>
#include <poll.h>
#include <sys/mman.h>
#include <sys/socket.h>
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

static bool shm_init(const char * path) {
    int fd = shm_open(path, O_CREAT | O_RDWR, 0600);
    if (fd < 0) { perror("shm_open"); return false; }
    if (ftruncate(fd, (off_t)SHM_SIZE) < 0) { perror("ftruncate"); close(fd); return false; }
    void * p = mmap(nullptr, SHM_SIZE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    close(fd);
    if (p == MAP_FAILED) { perror("mmap"); return false; }
    g_shm = (ShmRing *)p;
    if (g_shm->slot_count == 0) {
        g_shm->write_seq = 0;
        g_shm->slot_count = SHM_SLOT_COUNT;
        for (uint32_t i = 0; i < SHM_SLOT_COUNT; ++i) g_shm->slots[i].seq = 0;
    }
    return true;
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
// Globals — g_ctx, g_slots, g_use_counter, g_token_ts, and shm_publish are
// owned EXCLUSIVELY by the single dedicated scheduler thread.
// g_model, g_vocab, g_n_slots, and g_n_ctx_seq are immutable after startup.
// ---------------------------------------------------------------------------
static std::mutex g_abort_mutex;           // guards g_aborted
static std::unordered_set<uint64_t> g_aborted;
static std::atomic<bool> g_running{true};
static std::atomic<int>  g_client_threads{0};
static_assert(std::atomic<bool>::is_always_lock_free, "signal handler stores g_running");
static std::mutex g_client_threads_mutex;
static std::condition_variable g_client_threads_cv;
static std::unordered_set<int> g_client_fds;

static std::atomic<llama_model *>       g_model{nullptr};
static llama_context                    * g_ctx = nullptr;
static std::atomic<const llama_vocab *> g_vocab{nullptr};
static size_t              g_n_slots   = 0;
static uint32_t            g_n_ctx_seq = 0;

// ---------------------------------------------------------------------------
// UDS I/O helpers
// ---------------------------------------------------------------------------
static bool read_exact(int fd, void * buf, size_t n) {
    auto * p = (uint8_t *)buf;
    size_t got = 0;
    while (got < n) {
        if (!g_running.load(std::memory_order_acquire)) return false;
        struct pollfd pfd{fd, POLLIN, 0};
        int pr = poll(&pfd, 1, 200);
        if (pr == 0) continue;
        if (pr < 0) {
            if (errno == EINTR) continue;
            return false;
        }
        ssize_t r = read(fd, p + got, n - got);
        if (r < 0 && errno == EINTR) continue;
        if (r <= 0) return false;
        got += (size_t)r;
    }
    return true;
}

static bool write_all(int fd, const void * buf, size_t n) {
    auto * p = (const uint8_t *)buf;
    size_t put = 0;
    while (put < n) {
        ssize_t w = write(fd, p + put, n - put);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) return false;
        put += (size_t)w;
    }
    return true;
}

static void handle_sigint(int) { g_running.store(false, std::memory_order_release); }

// ---------------------------------------------------------------------------
// Bounded per-request egress queue & scheduler inbox
// ---------------------------------------------------------------------------
static constexpr size_t kDefaultMaxEgressFrames = 256;
static size_t g_max_egress_frames = kDefaultMaxEgressFrames;

struct EgressQueue {
    std::mutex mu;
    std::condition_variable cv;
    std::deque<std::vector<uint8_t>> frames;
    size_t max_frames = kDefaultMaxEgressFrames;
    bool finished = false;
    bool clean_eof = false;
    bool writer_closed = false;

    // Non-blocking push called exclusively by the scheduler thread.
    // Returns false if the writer closed or the bounded queue is full.
    bool try_push(std::vector<uint8_t> frame, bool allow_control_headroom = false) {
        std::lock_guard<std::mutex> lk(mu);
        if (writer_closed || finished) return false;
        const size_t limit = allow_control_headroom ? (max_frames + 2) : max_frames;
        if (frames.size() >= limit) return false;
        frames.push_back(std::move(frame));
        cv.notify_one();
        return true;
    }

    void finish(bool ok_eof) {
        std::lock_guard<std::mutex> lk(mu);
        if (!finished) {
            finished = true;
            clean_eof = ok_eof;
            if (!ok_eof) frames.clear();
        }
        cv.notify_all();
    }

    void mark_writer_closed() {
        std::lock_guard<std::mutex> lk(mu);
        writer_closed = true;
        frames.clear();
        cv.notify_all();
    }

    bool pop(std::vector<uint8_t> & out, bool & out_clean_eof) {
        std::unique_lock<std::mutex> lk(mu);
        cv.wait(lk, [&] { return !frames.empty() || finished || writer_closed; });
        if (!frames.empty()) {
            out = std::move(frames.front());
            frames.pop_front();
            return true;
        }
        out_clean_eof = clean_eof && !writer_closed;
        return false;
    }
};

struct RequestJob {
    uint64_t request_id = 0;
    std::vector<llama_token> prompt_tokens;
    uint32_t max_tokens = 0;
    float temperature = 0.0f;
    float top_p = 1.0f;
    EgressQueue egress;
    std::atomic<bool> cancel{false};

    std::mutex fd_mu;
    int client_fd = -1;

    RequestJob(int fd, size_t max_egress) : client_fd(fd) {
        egress.max_frames = max_egress;
    }

    void abort_socket_writer() {
        std::lock_guard<std::mutex> lk(fd_mu);
        if (client_fd >= 0) {
            shutdown(client_fd, SHUT_RDWR);
        }
    }

    void detach_fd() {
        std::lock_guard<std::mutex> lk(fd_mu);
        client_fd = -1;
    }
};

static std::mutex g_inbox_mutex;
static std::condition_variable g_inbox_cv;
static std::deque<std::shared_ptr<RequestJob>> g_inbox_jobs;
static std::deque<int> g_evict_queue;

// ---------------------------------------------------------------------------
// Sequence slots + prefix reuse. Owned exclusively by the scheduler thread.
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
    bool active = false;               // true while held by an in-flight request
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

// Pick an idle slot and bring its sequence to exactly the reused prefix.
// Never evicts or overwrites a slot with `active == true`.
static SlotPlan slot_acquire(const std::vector<llama_token> & prompt) {
    int best = -1, lru = -1;
    size_t best_n = 0;
    for (int i = 0; i < int(g_slots.size()); ++i) {
        if (g_slots[size_t(i)].active) continue;
        const size_t n = slot_usable_prefix(g_slots[size_t(i)], prompt);
        if (n > best_n) { best_n = n; best = i; }
        if (lru < 0 || g_slots[size_t(i)].last_used < g_slots[size_t(lru)].last_used) lru = i;
    }
    if (lru < 0) return {-1, 0, -1};

    // Do not destroy a long unrelated conversation for a small shared prefix.
    const bool reuse = best >= 0 &&
        (best_n * 2 >= g_slots[size_t(best)].tokens.size() || best_n * 2 >= prompt.size());
    const int id = reuse ? best : lru;
    Slot & s = g_slots[size_t(id)];
    s.active = true;
    s.last_used = ++g_use_counter;
    if (!reuse) {
        const bool occupied = !s.tokens.empty();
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
            const bool occupied2 = !s.tokens.empty();
            const int evicted2 = occupied2 ? id : -1;
            slot_clear(id);
            return {id, 0, evicted2};
        }
        s.tokens.resize(best_n);
        while (!s.ckpts.empty() && s.ckpts.back().n > best_n) s.ckpts.pop_back();
    }
    return {id, best_n, -1};
}

static bool take_abort(uint64_t request_id) {
    std::lock_guard<std::mutex> lock(g_abort_mutex);
    return g_aborted.erase(request_id) > 0;
}

// 12B response header + JSON meta, no payload.
static std::vector<uint8_t> build_response_frame(uint8_t status, const std::string & meta) {
    std::vector<uint8_t> buf(12 + meta.size(), 0);
    buf[0] = status;
    buf[1] = uint8_t(meta.size()); buf[2] = uint8_t(meta.size() >> 8); buf[3] = uint8_t(meta.size() >> 16);
    std::memcpy(buf.data() + 12, meta.data(), meta.size());
    return buf;
}

static bool write_response(int fd, uint8_t status, const std::string & meta) {
    auto buf = build_response_frame(status, meta);
    return write_all(fd, buf.data(), buf.size());
}

// ---------------------------------------------------------------------------
// Continuous-batching scheduler loop (single owner of g_ctx, g_slots, shm).
// ---------------------------------------------------------------------------
enum class ReqPhase {
    Prefill,
    Decode,
};

struct ActiveReq {
    std::shared_ptr<RequestJob> job;
    int slot_id = -1;
    size_t n_cached = 0;
    size_t last_block = 0;
    ReqPhase phase = ReqPhase::Prefill;
    llama_sampler * sampler = nullptr;
    uint32_t produced = 0;
    bool has_pending_token = false;
    llama_token pending_token = 0;
    int64_t t_start = 0;
    int64_t t_prefill_done = 0;
};

struct BatchEntry {
    size_t req_idx;
    size_t token_offset;
    size_t n_tokens;
    int32_t logit_idx;
    bool need_ckpt;
    bool finished_prefill;
    bool is_final_decode;
};

static llama_sampler * create_request_sampler(float temperature, float top_p) {
    if (temperature > 0.0f) {
        llama_sampler * smpl = llama_sampler_chain_init(llama_sampler_chain_default_params());
        if (top_p > 0.0f && top_p < 1.0f) {
            llama_sampler_chain_add(smpl, llama_sampler_init_top_p(top_p, 1));
        }
        llama_sampler_chain_add(smpl, llama_sampler_init_temp(temperature));
        llama_sampler_chain_add(smpl, llama_sampler_init_dist(LLAMA_DEFAULT_SEED));
        return smpl;
    }
    return llama_sampler_init_greedy();
}

static void scheduler_loop() {
    std::deque<std::shared_ptr<RequestJob>> pending_jobs;
    std::vector<ActiveReq> active_reqs;

    std::vector<llama_token>    b_tok;
    std::vector<llama_pos>      b_pos;
    std::vector<int32_t>        b_n_seq;
    std::vector<llama_seq_id>   b_seq_val;
    std::vector<llama_seq_id *> b_seq_ptr;
    std::vector<int8_t>         b_logits;
    std::vector<BatchEntry>     entries;
    std::vector<bool>           remove_flags;
    char piece_buf[512];

    b_tok.reserve(kBatch);
    b_pos.reserve(kBatch);
    b_n_seq.reserve(kBatch);
    b_seq_val.reserve(kBatch);
    b_seq_ptr.reserve(kBatch);
    b_logits.reserve(kBatch);

    auto finish_active = [&](ActiveReq & req, bool clean_eof) {
        const int64_t t_end = llama_time_us();
        const int64_t t_prefill = (req.t_prefill_done > 0) ? req.t_prefill_done : t_end;
        if (g_token_ts) fflush(g_token_ts);
        fprintf(stderr,
                "[shim] done id=%llu slot=%d n_prompt=%zu n_cached=%zu prefill_ms=%.1f n_gen=%u decode_ms=%.1f ok=%d\n",
                (unsigned long long)req.job->request_id, req.slot_id,
                req.job->prompt_tokens.size(), req.n_cached,
                (t_prefill - req.t_start) / 1000.0, req.produced,
                (t_end - t_prefill) / 1000.0, clean_eof ? 1 : 0);

        bool final_ok = clean_eof;
        if (final_ok) {
            std::vector<uint8_t> eos(4, 0);
            if (!req.job->egress.try_push(std::move(eos), /*allow_control_headroom=*/true)) {
                final_ok = false;
            }
        }
        req.job->egress.finish(final_ok);
        if (!final_ok) {
            req.job->abort_socket_writer();
        }
        if (req.sampler) {
            llama_sampler_free(req.sampler);
            req.sampler = nullptr;
        }
        if (req.slot_id >= 0) {
            g_slots[size_t(req.slot_id)].active = false;
            req.slot_id = -1;
        }
    };

    for (;;) {
        // 1. Drain inbox & slot-evict queue.
        std::deque<int> evicts;
        {
            std::unique_lock<std::mutex> lk(g_inbox_mutex);
            if (active_reqs.empty() && pending_jobs.empty() && g_inbox_jobs.empty() && g_evict_queue.empty() &&
                g_running.load(std::memory_order_acquire)) {
                g_inbox_cv.wait(lk, [&] {
                    return !g_running.load(std::memory_order_acquire) ||
                           !g_inbox_jobs.empty() || !g_evict_queue.empty();
                });
            }
            while (!g_inbox_jobs.empty()) {
                pending_jobs.push_back(std::move(g_inbox_jobs.front()));
                g_inbox_jobs.pop_front();
            }
            evicts.swap(g_evict_queue);
        }

        if (!g_running.load(std::memory_order_acquire)) {
            // A job may have been queued after the swap above. Drain under the
            // lock: later enqueues see !g_running and are rejected.
            {
                std::lock_guard<std::mutex> lk(g_inbox_mutex);
                for (auto & job : g_inbox_jobs) pending_jobs.push_back(std::move(job));
                g_inbox_jobs.clear();
            }
            for (auto & req : active_reqs) {
                finish_active(req, false);
            }
            active_reqs.clear();
            while (!pending_jobs.empty()) {
                auto job = std::move(pending_jobs.front());
                pending_jobs.pop_front();
                job->egress.finish(false);
                job->abort_socket_writer();
            }
            if (g_token_ts) fflush(g_token_ts);
            break;
        }

        // Apply deferred SLOT_EVICT requests to idle slots only.
        while (!evicts.empty()) {
            int sid = evicts.front();
            evicts.pop_front();
            if (sid >= 0 && size_t(sid) < g_slots.size()) {
                if (!g_slots[size_t(sid)].active) {
                    slot_clear(sid);
                } else {
                    fprintf(stderr, "[shim] SLOT_EVICT skipped active slot %d\n", sid);
                }
            }
        }

        // 2. Check cancellations / aborts on active requests before admitting new ones.
        if (!active_reqs.empty()) {
            remove_flags.assign(active_reqs.size(), false);
            for (size_t i = 0; i < active_reqs.size(); ++i) {
                ActiveReq & req = active_reqs[i];
                if (req.job->cancel.load(std::memory_order_acquire)) {
                    fprintf(stderr, "[shim] request %llu writer closed; releasing slot %d\n",
                            (unsigned long long)req.job->request_id, req.slot_id);
                    finish_active(req, false);
                    remove_flags[i] = true;
                } else if (take_abort(req.job->request_id)) {
                    fprintf(stderr, "[shim] request %llu aborted\n",
                            (unsigned long long)req.job->request_id);
                    finish_active(req, true);
                    remove_flags[i] = true;
                }
            }
            size_t write_idx = 0;
            for (size_t i = 0; i < active_reqs.size(); ++i) {
                if (!remove_flags[i]) {
                    if (write_idx != i) active_reqs[write_idx] = std::move(active_reqs[i]);
                    ++write_idx;
                }
            }
            active_reqs.resize(write_idx);
        }

        // 3. Admit queued jobs into idle slots.
        while (active_reqs.size() < g_slots.size() && !pending_jobs.empty()) {
            auto job = std::move(pending_jobs.front());
            pending_jobs.pop_front();

            if (job->cancel.load(std::memory_order_acquire) || take_abort(job->request_id)) {
                job->egress.finish(false);
                job->abort_socket_writer();
                continue;
            }

            const SlotPlan plan = slot_acquire(job->prompt_tokens);
            if (plan.slot < 0) {
                pending_jobs.push_front(std::move(job));
                break;
            }

            char meta[128];
            snprintf(meta, sizeof(meta),
                     R"({"slot_id":%d,"prompt_tokens":%zu,"cached_tokens":%zu,"evicted_slot":%d})",
                     plan.slot, job->prompt_tokens.size(), plan.n_cached, plan.evicted_slot);
            if (!job->egress.try_push(build_response_frame(0, meta), /*allow_control_headroom=*/true)) {
                g_slots[size_t(plan.slot)].active = false;
                job->egress.finish(false);
                job->abort_socket_writer();
                continue;
            }

            ActiveReq req;
            req.job = std::move(job);
            req.slot_id = plan.slot;
            req.n_cached = plan.n_cached;
            req.last_block = (req.job->prompt_tokens.size() - 1) / kBlockTokens * kBlockTokens;
            req.phase = ReqPhase::Prefill;
            req.sampler = create_request_sampler(req.job->temperature, req.job->top_p);
            req.produced = 0;
            req.has_pending_token = false;
            req.t_start = llama_time_us();
            active_reqs.push_back(std::move(req));
        }

        if (active_reqs.empty()) continue;

        // 4. Pack one multi-sequence llama_batch within kBatch (512).
        b_tok.clear();
        b_pos.clear();
        b_n_seq.clear();
        b_seq_val.clear();
        b_seq_ptr.clear();
        b_logits.clear();
        entries.clear();

        // Pass 1: prioritize 1-token decode steps so all decoding slots interleave.
        for (size_t i = 0; i < active_reqs.size(); ++i) {
            ActiveReq & req = active_reqs[i];
            if (req.phase != ReqPhase::Decode || !req.has_pending_token) continue;
            if (b_tok.size() >= kBatch) break;

            Slot & slot = g_slots[size_t(req.slot_id)];
            const bool is_final = (req.produced >= req.job->max_tokens) || (slot.tokens.size() + 1 >= g_n_ctx_seq);
            const int32_t idx = int32_t(b_tok.size());

            b_tok.push_back(req.pending_token);
            b_pos.push_back(llama_pos(slot.tokens.size()));
            b_n_seq.push_back(1);
            b_seq_val.push_back(llama_seq_id(req.slot_id));
            b_logits.push_back(is_final ? 0 : 1);

            entries.push_back(BatchEntry{
                i, size_t(idx), 1, is_final ? -1 : idx,
                /*need_ckpt=*/false, /*finished_prefill=*/false, /*is_final_decode=*/is_final
            });
        }

        // Pass 2: pack chunked prefill slices across active prefill slots.
        size_t remaining_prefills = 0;
        for (const auto & req : active_reqs) {
            if (req.phase == ReqPhase::Prefill) ++remaining_prefills;
        }
        size_t remaining_budget = kBatch - b_tok.size();
        for (size_t i = 0; i < active_reqs.size() && remaining_budget > 0 && remaining_prefills > 0; ++i) {
            ActiveReq & req = active_reqs[i];
            if (req.phase != ReqPhase::Prefill) continue;

            Slot & slot = g_slots[size_t(req.slot_id)];
            const size_t at = slot.tokens.size();
            const size_t n_prompt = req.job->prompt_tokens.size();
            size_t end = n_prompt;
            if (at < req.last_block) end = std::min(end, req.last_block);
            end = std::min(end, (at / kCheckpointEvery + 1) * kCheckpointEvery);
            const size_t want = end - at;
            const size_t fair_share = std::max<size_t>(1, remaining_budget / remaining_prefills);
            const size_t take = std::min(want, std::min(remaining_budget, fair_share));

            const size_t offset = b_tok.size();
            const size_t new_pos = at + take;
            const bool finished_prefill = (new_pos == n_prompt);
            const bool need_ckpt = finished_prefill || (new_pos == req.last_block) || (new_pos % kCheckpointEvery == 0);

            for (size_t k = 0; k < take; ++k) {
                b_tok.push_back(req.job->prompt_tokens[at + k]);
                b_pos.push_back(llama_pos(at + k));
                b_n_seq.push_back(1);
                b_seq_val.push_back(llama_seq_id(req.slot_id));
                b_logits.push_back((finished_prefill && k + 1 == take) ? 1 : 0);
            }

            const int32_t logit_idx = finished_prefill ? int32_t(offset + take - 1) : -1;
            entries.push_back(BatchEntry{
                i, offset, take, logit_idx, need_ckpt, finished_prefill, /*is_final_decode=*/false
            });
            remaining_budget -= take;
            --remaining_prefills;
        }

        if (b_tok.empty()) continue;

        b_seq_ptr.resize(b_seq_val.size());
        for (size_t k = 0; k < b_seq_val.size(); ++k) {
            b_seq_ptr[k] = &b_seq_val[k];
        }

        llama_batch batch{};
        batch.n_tokens = int32_t(b_tok.size());
        batch.token    = b_tok.data();
        batch.pos      = b_pos.data();
        batch.n_seq_id = b_n_seq.data();
        batch.seq_id   = b_seq_ptr.data();
        batch.logits   = b_logits.data();

        // 5. Execute single batched llama_decode across all participating slots.
        const int ret = llama_decode(g_ctx, batch);
        remove_flags.assign(active_reqs.size(), false);
        if (ret != 0) {
            fprintf(stderr, "[shim] llama_decode failed (%d) n_tokens=%d n_entries=%zu\n",
                    ret, batch.n_tokens, entries.size());
            for (const auto & e : entries) {
                ActiveReq & req = active_reqs[e.req_idx];
                slot_clear(req.slot_id);
                finish_active(req, false);
                remove_flags[e.req_idx] = true;
            }
        } else {
            // 6. Advance slot token tracking, checkpoints, and phase transitions.
            for (const auto & e : entries) {
                ActiveReq & req = active_reqs[e.req_idx];
                Slot & slot = g_slots[size_t(req.slot_id)];
                slot.tokens.insert(slot.tokens.end(),
                                   b_tok.begin() + ptrdiff_t(e.token_offset),
                                   b_tok.begin() + ptrdiff_t(e.token_offset + e.n_tokens));
                if (e.need_ckpt) {
                    slot_checkpoint(req.slot_id);
                }
                if (e.finished_prefill) {
                    req.t_prefill_done = llama_time_us();
                    req.phase = ReqPhase::Decode;
                }
                if (req.phase == ReqPhase::Decode && req.has_pending_token) {
                    req.has_pending_token = false;
                }
            }

            // 7. Sample each ready sequence using its exact batch logit_idx.
            for (const auto & e : entries) {
                ActiveReq & req = active_reqs[e.req_idx];
                if (e.is_final_decode) {
                    finish_active(req, true);
                    remove_flags[e.req_idx] = true;
                    continue;
                }
                if (e.logit_idx < 0) continue;

                Slot & slot = g_slots[size_t(req.slot_id)];
                if (req.produced >= req.job->max_tokens || slot.tokens.size() >= g_n_ctx_seq ||
                    !g_running.load(std::memory_order_acquire)) {
                    finish_active(req, g_running.load(std::memory_order_acquire));
                    remove_flags[e.req_idx] = true;
                    continue;
                }

                const llama_token next = llama_sampler_sample(req.sampler, g_ctx, e.logit_idx);
                if (llama_vocab_is_eog(g_vocab.load(), next)) {
                    finish_active(req, true);
                    remove_flags[e.req_idx] = true;
                    continue;
                }

                const int32_t piece_len = std::max(0, llama_token_to_piece(
                    g_vocab.load(), next, piece_buf, (int32_t)sizeof(piece_buf), 0, false));

                // One write per frame: [u32 len][28B TokenEvent][text bytes]
                std::vector<uint8_t> frame(4 + 28 + size_t(piece_len), 0);
                uint8_t * ev = frame.data() + 4;
                put_u32(frame.data(), 28 + uint32_t(piece_len));
                put_u64(ev, req.job->request_id);
                put_u32(ev + 8, req.produced + 1);
                put_u64(ev + 16, slot.tokens.size());
                if (piece_len > 0) {
                    std::memcpy(ev + 28, piece_buf, size_t(piece_len)); // logprob stays 0
                }
                // Save the 28-byte token event before the frame is moved into the queue.
                std::vector<uint8_t> ev_copy(ev, ev + 28);

                if (!req.job->egress.try_push(std::move(frame))) {
                    fprintf(stderr, "[shim] request %llu egress overflow/closed; aborting slot %d\n",
                            (unsigned long long)req.job->request_id, req.slot_id);
                    finish_active(req, false);
                    remove_flags[e.req_idx] = true;
                    continue;
                }

                // Only publish/log after the frame was accepted into the egress queue,
                // so rejected frames are neither logged nor mirrored to SHM.
                if (g_token_ts) {
                    struct timespec ts;
                    clock_gettime(CLOCK_MONOTONIC, &ts);
                    fprintf(g_token_ts, "%llu %u %lld\n", (unsigned long long)req.job->request_id,
                            req.produced + 1, (long long)ts.tv_sec * 1000000000LL + ts.tv_nsec);
                }
                shm_publish(ev_copy.data(), uint32_t(piece_len), piece_buf);

                ++req.produced;
                req.pending_token = next;
                req.has_pending_token = true;
            }
        }

        // Compact active_reqs, removing completed/aborted/failed entries.
        size_t write_idx = 0;
        for (size_t i = 0; i < active_reqs.size(); ++i) {
            if (!remove_flags[i]) {
                if (write_idx != i) active_reqs[write_idx] = std::move(active_reqs[i]);
                ++write_idx;
            }
        }
        active_reqs.resize(write_idx);
    }
}

// ---------------------------------------------------------------------------
// Connection handler — UDS framing, tokenization, job submission, egress drain
// ---------------------------------------------------------------------------
static void handle_client(int client_fd) {
    struct ClientGuard {
        int fd;
        ~ClientGuard() {
            std::lock_guard<std::mutex> lk(g_client_threads_mutex);
            g_client_fds.erase(fd);
            close(fd);
            g_client_threads.fetch_sub(1, std::memory_order_acq_rel);
            // Notify under the lock: main cannot destroy the cv before this returns.
            g_client_threads_cv.notify_all();
        }
    } guard{client_fd};

    for (;;) {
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

        if (op == 0x41) { // ENGINE_INFO
            char meta_buf[256];
            snprintf(meta_buf, sizeof(meta_buf), R"({"engine":"llama-shim","abi":1,"model_loaded":%s,"slots":%zu})",
                     (g_model.load() ? "true" : "false"), g_n_slots);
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

        if (op == 0x53) { // EXEC_REQUEST
            fprintf(stderr, "[shim] EXEC_REQUEST op=0x53 key_len=%u payload_len=%llu trace_len=%u\n",
                    key_len, (unsigned long long)payload_len, trace_len);
            if (payload_len < 28) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                if (!write_all(client_fd, rh, sizeof(rh))) break;
                continue;
            }
            // key is a raw byte vector with no NUL terminator; use a bounded copy.
            std::string key_str((const char *)key.data(), key_len);
            uint64_t request_id = strtoull(key_str.c_str(), nullptr, 10);
            uint8_t  decode_mode = payload[4];   // ExecRequestPayload.DecodeMode (offset 4)
            uint32_t max_tokens  = get_u32(payload.data() + 16);
            // traceLen is u16: prompts over 64 KiB travel after the 28B struct.
            if (payload_len > 28) trace.assign(payload.begin() + 28, payload.end());
            const size_t trace_size = trace.size();

            // Resolve the trace field into prompt token IDs. DecodeMode bit 0
            // (kTokenIds) means the trace is little-endian int32 token IDs the
            // Main already produced — prefill them directly, no re-tokenization.
            const int32_t n_vocab_exec = llama_vocab_n_tokens(g_vocab.load());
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
                int32_t n_prompt = llama_tokenize(g_vocab.load(), prompt.c_str(), (int32_t)prompt.size(),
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
                if (!write_all(client_fd, rh, sizeof(rh))) break;
                continue;
            }

            if (prompt_tokens.size() >= g_n_ctx_seq) {
                fprintf(stderr, "[shim] prompt %zu exceeds slot context %u\n", prompt_tokens.size(), g_n_ctx_seq);
                if (!write_response(client_fd, 5, R"({"error":"prompt exceeds slot context"})")) break;
                continue;
            }
            float temperature = 0.0f, top_p = 1.0f;
            std::memcpy(&temperature, payload.data() + 20, 4);
            std::memcpy(&top_p, payload.data() + 24, 4);

            auto job = std::make_shared<RequestJob>(client_fd, g_max_egress_frames);
            job->request_id = request_id;
            job->prompt_tokens = std::move(prompt_tokens);
            job->max_tokens = max_tokens;
            job->temperature = temperature;
            job->top_p = top_p;

            {
                std::lock_guard<std::mutex> lk(g_inbox_mutex);
                if (!g_running.load(std::memory_order_acquire)) break;
                g_inbox_jobs.push_back(job);
                g_inbox_cv.notify_one();
            }

            // Drain bounded egress queue to client_fd.
            std::vector<uint8_t> frame;
            bool clean_eof = false;
            bool write_ok = true;
            while (job->egress.pop(frame, clean_eof)) {
                if (!write_all(client_fd, frame.data(), frame.size())) {
                    write_ok = false;
                    job->cancel.store(true, std::memory_order_release);
                    job->egress.mark_writer_closed();
                    {
                        std::lock_guard<std::mutex> lk(g_inbox_mutex);
                        g_inbox_cv.notify_one();
                    }
                    break;
                }
            }
            job->detach_fd();
            // A failed stream has no in-band error frame; close so the client
            // sees a truncated stream instead of a clean end.
            if (!write_ok || !clean_eof) break;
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
            {
                std::lock_guard<std::mutex> lk(g_inbox_mutex);
                g_inbox_cv.notify_one();
            }
            uint8_t rh[12] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
            if (!write_all(client_fd, rh, sizeof(rh))) break;
            continue;
        }

        if (op == 0x56) { // SLOT_EVICT
            if (payload_len < 17) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                if (!write_all(client_fd, rh, sizeof(rh))) break;
                continue;
            }
            uint64_t slot_id = get_u64(payload.data());
            if (slot_id >= g_n_slots) {
                uint8_t rh[12] = {5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}; // BadRequest
                if (!write_all(client_fd, rh, sizeof(rh))) break;
                continue;
            }
            {
                std::lock_guard<std::mutex> lock(g_inbox_mutex);
                g_evict_queue.push_back((int)slot_id);
                g_inbox_cv.notify_one();
            }
            uint8_t rh[12] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
            if (!write_all(client_fd, rh, sizeof(rh))) break;
            continue;
        }

        // Unknown opcode: NotImplemented
        uint8_t rh[12] = {6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
        if (!write_all(client_fd, rh, sizeof(rh))) break;
    }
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

    if (const char * max_egress_env = getenv("HYDRA_SHIM_MAX_EGRESS_FRAMES")) {
        int parsed = atoi(max_egress_env);
        if (parsed > 0) g_max_egress_frames = size_t(parsed);
    }

    signal(SIGINT, handle_sigint);
    signal(SIGTERM, handle_sigint);
    signal(SIGPIPE, SIG_IGN);

    if (shm_name && !shm_init(shm_name)) {
        fprintf(stderr, "[shim] shm init failed; continuing without ring\n");
    }

    llama_backend_init();

    llama_model_params mp = llama_model_default_params();
    mp.n_gpu_layers = n_gpu_layers;

    g_model.store(llama_model_load_from_file(model_path, mp));
    if (!g_model.load()) {
        fprintf(stderr, "[shim] failed to load model: %s\n", model_path);
        return 1;
    }
    g_vocab.store(llama_model_get_vocab(g_model.load()));

    llama_context_params cp = llama_context_default_params();
    cp.n_ctx           = (uint32_t)n_ctx;
    cp.n_batch         = kBatch;
    cp.n_seq_max       = (uint32_t)n_slots;   // --ctx is split evenly across slots
    cp.n_threads       = n_threads;
    cp.n_threads_batch = n_threads;

    g_ctx = llama_init_from_model(g_model.load(), cp);
    if (!g_ctx) {
        fprintf(stderr, "[shim] failed to create context\n");
        llama_model_free(g_model.load());
        g_model.store(nullptr);
        return 1;
    }

    g_n_slots   = size_t(n_slots);
    g_n_ctx_seq = llama_n_ctx_seq(g_ctx);
    g_slots.resize(g_n_slots);
    g_needs_ckpt = llama_model_is_hybrid(g_model.load()) || llama_model_is_recurrent(g_model.load());
    if (const char * ts_path = getenv("HYDRA_SHIM_TOKEN_TS")) g_token_ts = fopen(ts_path, "w");
    fprintf(stderr, "[shim] slots=%d ctx_per_slot=%u checkpoints=%s max_egress=%zu\n",
            n_slots, g_n_ctx_seq, g_needs_ckpt ? "on" : "off", g_max_egress_frames);

    fprintf(stderr, "[shim] model loaded: %s (ctx=%u, n_gpu_layers=%d, n_vocab=%d)\n",
            model_path, llama_n_ctx(g_ctx), n_gpu_layers, llama_vocab_n_tokens(g_vocab.load()));

    int listen_fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (listen_fd < 0) {
        perror("socket");
        llama_free(g_ctx);
        llama_model_free(g_model.load());
        g_model.store(nullptr);
        llama_backend_free();
        return 1;
    }

    struct sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, uds_path, sizeof(addr.sun_path) - 1);
    unlink(uds_path);
    if (bind(listen_fd, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
        perror("bind"); close(listen_fd);
        llama_free(g_ctx);
        llama_model_free(g_model.load());
        g_model.store(nullptr);
        llama_backend_free();
        return 1;
    }
    if (listen(listen_fd, 64) < 0) {
        perror("listen"); close(listen_fd); unlink(uds_path);
        llama_free(g_ctx);
        llama_model_free(g_model.load());
        g_model.store(nullptr);
        llama_backend_free();
        return 1;
    }
    fprintf(stderr, "[shim] listening on %s\n", uds_path);

    std::thread scheduler_thread(scheduler_loop);

    // Poll with a timeout: signal() restarts a blocked accept(), and SIGTERM may
    // land on a client thread, so a bare accept() would keep the VRAM until the
    // next connection arrives.
    while (g_running.load(std::memory_order_acquire)) {
        struct pollfd pfd{listen_fd, POLLIN, 0};
        if (poll(&pfd, 1, 200) <= 0) continue;
        int client_fd = accept(listen_fd, nullptr, nullptr);
        if (client_fd < 0) {
            if (g_running.load(std::memory_order_acquire)) perror("accept");
            continue;
        }
        std::lock_guard<std::mutex> lk(g_client_threads_mutex);
        g_client_fds.insert(client_fd);
        g_client_threads.fetch_add(1, std::memory_order_acq_rel);
        try {
            std::thread(handle_client, client_fd).detach();
        } catch (const std::system_error & ex) {
            fprintf(stderr, "[shim] cannot start client thread: %s\n", ex.what());
            g_client_fds.erase(client_fd);
            close(client_fd);
            g_client_threads.fetch_sub(1, std::memory_order_acq_rel);
        }
    }

    g_running.store(false, std::memory_order_release);
    close(listen_fd);
    unlink(uds_path);

    // Wake and join the scheduler thread before freeing g_ctx / g_model.
    // Notify under g_inbox_mutex so the scheduler cannot miss the wakeup.
    {
        std::lock_guard<std::mutex> lk(g_inbox_mutex);
        g_inbox_cv.notify_all();
    }
    scheduler_thread.join();

    // Shut down live client fds so handle_client threads unblock, then wait for
    // all of them before freeing g_ctx/g_model.
    {
        std::unique_lock<std::mutex> lk(g_client_threads_mutex);
        for (int fd : g_client_fds) shutdown(fd, SHUT_RDWR);
        g_client_threads_cv.wait(lk, [] {
            return g_client_threads.load(std::memory_order_acquire) == 0;
        });
    }

    if (g_token_ts) { fclose(g_token_ts); g_token_ts = nullptr; }
    if (g_ctx) { llama_free(g_ctx); g_ctx = nullptr; }
    if (g_model.load()) { llama_model_free(g_model.load()); g_model.store(nullptr); }
    llama_backend_free();
    return 0;
}
