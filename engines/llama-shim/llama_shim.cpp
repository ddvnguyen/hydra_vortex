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
//   0x53 EXEC_REQUEST — payload = HydraV2ExecRequest (28B); trace = UTF-8 prompt;
//                       key = request id (decimal string). Streams token events as
//                       [u32 len][HydraV2TokenEvent 28B + UTF-8 text] frames.
//   0x55 ABORT        — payload = HydraV2Abort (9B); cancels in-flight decode
//   0x56 SLOT_EVICT   — payload = HydraV2SlotEvict (17B); ignored (no slot tracking in shim)
//
// A POSIX shared-memory ring buffer (shm_open) mirrors every token event for
// low-latency side-channel reads. The UDS stream is authoritative.
//
// Build (host RTX 3060, sm_86):
//   g++ -O2 -std=c++20 -I<llama-cpp>/include -I<llama-cpp>/ggml/include -I../common \
//       llama_shim.cpp -o llama_shim \
//       -L/mnt/SSD/llama-cpp-qwen4/bin -llama \
//       -Wl,-rpath,/mnt/SSD/llama-cpp-qwen4/bin -lpthread -lrt

#include <atomic>
#include <cerrno>
#include <csignal>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include <fcntl.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/un.h>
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
// UDS I/O helpers
// ---------------------------------------------------------------------------
static bool read_exact(int fd, void * buf, size_t n) {
    auto * p = (uint8_t *)buf;
    size_t got = 0;
    while (got < n) {
        ssize_t r = read(fd, p + got, n - got);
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
        if (w <= 0) return false;
        put += (size_t)w;
    }
    return true;
}

// ---------------------------------------------------------------------------
// Globals — protected by g_engine_mutex. The shim accepts multiple UDS
// connections but serializes all decode work through a single lock because
// llama_context is not thread-safe.
// ---------------------------------------------------------------------------
static std::atomic<bool> g_abort_requested{false};
static std::atomic<uint64_t> g_abort_request_id{0};
static std::atomic<bool> g_running{true};
static std::mutex g_engine_mutex;          // guards g_ctx / g_sampler / KV state

static llama_model  * g_model   = nullptr;
static llama_context * g_ctx    = nullptr;
static const llama_vocab * g_vocab = nullptr;
static llama_sampler * g_sampler = nullptr;

static void handle_sigint(int) { g_running = false; }

// ---------------------------------------------------------------------------
// Decode loop for one request. Streams token events back over the client fd.
// Caller MUST hold g_engine_mutex.
// ---------------------------------------------------------------------------
static bool run_request(int client_fd, uint64_t request_id,
                        const std::vector<llama_token> & tokens_in, uint32_t max_tokens) {
    const int32_t n_vocab = llama_vocab_n_tokens(g_vocab);
    if (tokens_in.empty()) {
        fprintf(stderr, "[shim] empty prompt tokens\n");
        return false;
    }
    std::vector<llama_token> tokens = tokens_in;
    size_t n_prompt = tokens.size();
    // A new request supersedes any stale abort state left by a previous request
    // whose abort arrived after that decode loop had already exited.
    g_abort_requested.store(false, std::memory_order_relaxed);
    g_abort_request_id.store(0, std::memory_order_relaxed);
    fprintf(stderr, "[shim] prompt tokens ready: n_prompt=%zu (decode_mode handled by caller)\n", n_prompt);

    // --- prefill: decode the whole prompt in one batch --------------------
    // llama_batch is deprecated but symbols confirmed in upstream .so; n_seq_id
    // and seq_id must be provided for single-sequence batches (seq_id = 0).
    // FIX: pos must be sized n_prompt, NOT braced-init {n_prompt} which creates
    // a 1-element vector (UB for prompts > 1 token).
    std::vector<llama_pos> pos(n_prompt);
    for (size_t i = 0; i < tokens.size(); ++i) pos[i] = llama_pos(i);
    std::vector<int32_t>   n_seq_id_vec(tokens.size(), 1);
    std::vector<llama_seq_id> seq_id_vec(tokens.size(), 0);
    std::vector<llama_seq_id *> seq_id_ptrs(tokens.size());
    for (size_t i = 0; i < tokens.size(); ++i) seq_id_ptrs[i] = &seq_id_vec[i];

    llama_batch batch{};
    batch.n_tokens = (int32_t)tokens.size();
    batch.token    = tokens.data();
    batch.pos      = pos.data();
    batch.n_seq_id = n_seq_id_vec.data();
    batch.seq_id   = seq_id_ptrs.data();
    // FIX: request logits for the LAST prompt token so the first decode//step has valid logits for sampling.
    std::vector<int8_t> logits_vec(tokens.size(), 0);
    logits_vec.back() = 1;
    batch.logits   = logits_vec.data();

    fprintf(stderr, "[shim] calling prefill llama_decode n_tokens=%d\n", batch.n_tokens);
    int ret = llama_decode(g_ctx, batch); fprintf(stderr, "[shim] prefill ret=%d\n", ret);
    if (ret != 0) {
        fprintf(stderr, "[shim] prefill decode failed (%d)\n", ret);
        return false;
    }

    // --- decode loop ------------------------------------------------------
    uint64_t n_past = uint64_t(tokens.size());
    char piece_buf[512];
    uint32_t produced = 0;

    // Reusable candidate array for greedy sampler.
    std::vector<llama_token_data> cand{size_t(n_vocab)};

    while (produced < max_tokens && g_running) {
        bool abort_flag = g_abort_requested.load(std::memory_order_acquire);
        uint64_t abort_rid = g_abort_request_id.load(std::memory_order_acquire);
        if (abort_flag && abort_rid == request_id) {
            g_abort_requested.store(false, std::memory_order_relaxed);
            fprintf(stderr, "[shim] request %llu aborted\n", (unsigned long long)request_id);
            // Write the end-of-stream marker so the client's frame loop terminates
            // cleanly instead of blocking forever on a frame that never arrives.
            uint8_t zero[4] = {0, 0, 0, 0};
            write_all(client_fd, zero, sizeof(zero));
            return true;
        }

        float * logits = llama_get_logits(g_ctx);
        if (!logits) { fprintf(stderr, "[shim] no logits\n"); return false; }

        // Populate candidates: id + logit. Greedy sampler picks argmax on logit.
        for (int32_t i = 0; i < n_vocab; ++i) {
            cand[size_t(i)] = llama_token_data{i, logits[i], 0.0f};
        }

        llama_token_data_array arr{};
        arr.data     = cand.data();
        arr.size     = size_t(n_vocab);
        arr.selected = -1;
        arr.sorted   = false;

        llama_sampler_apply(g_sampler, &arr);
        if (arr.selected < 0) { fprintf(stderr, "[shim] sampler selected nothing\n"); return false; }
        llama_token next = cand[size_t(arr.selected)].id;

        if (llama_vocab_is_eog(g_vocab, next)) break;

        // token -> text piece
        int32_t piece_len = llama_token_to_piece(g_vocab, next, piece_buf, (int32_t)sizeof(piece_buf), 0, false);
        std::string piece;
        if (piece_len > 0) piece.assign(piece_buf, size_t(piece_len));

        // Build TokenEventPayload (28B): RequestId, TokenCount, NPast, Logprob
        uint8_t ev[28];
        put_u64(ev, request_id);
        put_u32(ev + 8, produced + 1);
        put_u64(ev + 16, n_past);
        float logprob = 0.0f;  // POC: greedy, no logprob computation
        std::memcpy(ev + 24, &logprob, 4);

        // Stream frame: [u32 len][28B event][text bytes]
        uint32_t text_len = (uint32_t)piece.size();
        uint32_t frame_len = 28 + text_len;
        uint8_t len_buf[4];
        put_u32(len_buf, frame_len);
        if (!write_all(client_fd, len_buf, 4)) return false;
        if (!write_all(client_fd, ev, 28)) return false;
        if (text_len && !write_all(client_fd, piece.data(), text_len)) return false;

        shm_publish(ev, text_len, piece.c_str());

        // Feed the token back for the next step.
        llama_token tok = next;
        llama_seq_id sid = 0;
        llama_seq_id * sid_ptr = &sid;
        int32_t nsid = 1;
        llama_batch step{};
        step.n_tokens = 1;
        step.token    = &tok;
        step.pos      = nullptr;  // auto-tracked by llama_decode
        step.n_seq_id = &nsid;
        step.seq_id   = &sid_ptr;
        step.logits   = nullptr;
        ret = llama_decode(g_ctx, step);
        if (ret != 0) { fprintf(stderr, "[shim] decode step failed (%d)\n", ret); return false; }

        ++n_past;
        ++produced;
    }

    // End-of-stream marker: zero-length frame signals completion.
    uint8_t zero[4] = {0, 0, 0, 0};
    write_all(client_fd, zero, 4);
    return true;
}

// ---------------------------------------------------------------------------
// Connection handler
// ---------------------------------------------------------------------------
static void handle_client(int client_fd) {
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
            std::string meta = R"({"engine":"llama-shim","abi":1,"model_loaded":)";
            meta += (g_model ? "true" : "false");
            meta += "}";
            uint8_t rh[12];
            rh[0] = 0; // Ok
            uint32_t meta_len = (uint32_t)meta.size();
            rh[1] = uint8_t(meta_len); rh[2] = uint8_t(meta_len >> 8); rh[3] = uint8_t(meta_len >> 16);
            put_u64(rh + 4, 0);
            write_all(client_fd, rh, sizeof(rh));
            write_all(client_fd, meta.data(), meta.size());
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

            // Resolve the trace field into prompt token IDs. DecodeMode bit 0
            // (kTokenIds) means the trace is little-endian int32 token IDs the
            // Main already produced — prefill them directly, no re-tokenization
            // (and therefore no tokenizer drift). Bit 0 clear means the trace is
            // UTF-8 prompt text to tokenize here.
            const int32_t n_vocab_exec = llama_vocab_n_tokens(g_vocab);
            std::vector<llama_token> prompt_tokens;
            bool exec_bad_request = false;
            if ((decode_mode & 0x01) != 0) {
                if (trace_len == 0 || (trace_len % 4) != 0) {
                    fprintf(stderr, "[shim] kTokenIds trace_len=%u not a multiple of 4\n", trace_len);
                    exec_bad_request = true;
                } else {
                    size_t n_ids = trace_len / 4;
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
                std::string prompt((const char *)trace.data(), trace_len);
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

            // Streaming response header: status Ok, metaLen 0, payloadLen 0.
            uint8_t rh[12] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
            if (!write_all(client_fd, rh, sizeof(rh))) break;

            // Serialize engine access and reset KV between requests.
            fprintf(stderr, "[shim] acquiring engine mutex\n"); std::lock_guard<std::mutex> lock(g_engine_mutex); fprintf(stderr, "[shim] engine mutex acquired\n");

            // FIX: clear KV memory before each request so consecutive requests
            // don't accumulate stale state.
            llama_memory_t mem = llama_get_memory(g_ctx);
            if (mem) llama_memory_clear(mem, true);

            run_request(client_fd, request_id, prompt_tokens, max_tokens);
            continue;
        }

        if (op == 0x55) { // ABORT
            uint64_t request_id = 0;
            if (payload_len >= 9) request_id = get_u64(payload.data());
            fprintf(stderr, "[shim] ABORT received: request_id=%llu payload_len=%llu abort_flag_set\n",
                    (unsigned long long)request_id, (unsigned long long)payload_len);
            g_abort_request_id.store(request_id, std::memory_order_relaxed);
            g_abort_requested.store(true, std::memory_order_release);
            uint8_t rh[12] = {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0};
            write_all(client_fd, rh, sizeof(rh));
            continue;
        }

        if (op == 0x56) { // SLOT_EVICT — acknowledged but no slot tracking in shim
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
            "Usage: %s <model.gguf> <uds_path> [--n-gpu-layers N] [--ctx N] [--shm /name] [--threads N]\n"
            "  Links UNMODIFIED upstream libllama.so; serves Hydra V2 protocol over UDS.\n",
            argv[0]);
        return 1;
    }
    const char * model_path = argv[1];
    const char * uds_path   = argv[2];
    int n_gpu_layers = -1;
    int n_ctx = 4096;
    int n_threads = 4;
    const char * shm_name = nullptr;

    for (int i = 3; i < argc; ++i) {
        if (!strcmp(argv[i], "--n-gpu-layers") && i + 1 < argc) n_gpu_layers = atoi(argv[++i]);
        else if (!strcmp(argv[i], "--ctx") && i + 1 < argc) n_ctx = atoi(argv[++i]);
        else if (!strcmp(argv[i], "--shm") && i + 1 < argc) shm_name = argv[++i];
        else if (!strcmp(argv[i], "--threads") && i + 1 < argc) n_threads = atoi(argv[++i]);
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

    g_model = llama_model_load_from_file(model_path, mp);
    if (!g_model) {
        fprintf(stderr, "[shim] failed to load model: %s\n", model_path);
        return 1;
    }
    g_vocab = llama_model_get_vocab(g_model);

    llama_context_params cp = llama_context_default_params();
    cp.n_ctx           = (uint32_t)n_ctx;
    cp.n_batch         = 512;
    cp.n_threads       = n_threads;
    cp.n_threads_batch = n_threads;

    g_ctx = llama_init_from_model(g_model, cp);
    if (!g_ctx) {
        fprintf(stderr, "[shim] failed to create context\n");
        llama_model_free(g_model);
        return 1;
    }

    g_sampler = llama_sampler_init_greedy();

    fprintf(stderr, "[shim] model loaded: %s (ctx=%u, n_gpu_layers=%d, n_vocab=%d)\n",
            model_path, llama_n_ctx(g_ctx), n_gpu_layers, llama_vocab_n_tokens(g_vocab));

    int listen_fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (listen_fd < 0) { perror("socket"); return 1; }

    struct sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, uds_path, sizeof(addr.sun_path) - 1);
    unlink(uds_path);
    if (bind(listen_fd, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
        perror("bind"); close(listen_fd); return 1;
    }
    if (listen(listen_fd, 8) < 0) {
        perror("listen"); close(listen_fd); unlink(uds_path); return 1;
    }
    fprintf(stderr, "[shim] listening on %s\n", uds_path);

    while (g_running) {
        int client_fd = accept(listen_fd, nullptr, nullptr);
        if (client_fd < 0) {
            if (g_running) perror("accept");
            continue;
        }
        std::thread(handle_client, client_fd).detach();
    }

    close(listen_fd);
    unlink(uds_path);
    if (g_sampler) llama_sampler_free(g_sampler);
    if (g_ctx) llama_free(g_ctx);
    if (g_model) llama_model_free(g_model);
    llama_backend_free();
    return 0;
}
