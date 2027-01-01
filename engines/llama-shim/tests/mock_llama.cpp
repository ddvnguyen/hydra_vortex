// Hermetic mock implementation of upstream libllama.so for testing llama-shim's
// continuous-batching scheduler, per-sequence logit indexing, KV slot isolation,
// and hybrid/recurrent checkpointing.

#include "llama.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

static constexpr int32_t kMockVocabSize = 32000;
static constexpr llama_token kMockEogToken = 2;

static std::atomic<int> g_live_samplers{0};

struct llama_vocab {
    int32_t n_tokens = kMockVocabSize;
};

struct llama_model {
    llama_vocab vocab;
    bool is_hybrid = false;
    int decode_delay_ms = 0;
    int piece_pad = 0;
};

struct SeqState {
    std::vector<llama_token> tokens;
    uint64_t ssm_hash = 14695981039346656037ULL;
    size_t ssm_pos = 0;
};

struct llama_memory_i {
    struct llama_context * ctx = nullptr;
};

struct llama_context {
    const llama_model * model = nullptr;
    uint32_t n_ctx = 4096;
    uint32_t n_batch = 512;
    uint32_t n_seq_max = 4;
    llama_memory_i memory;
    std::vector<SeqState> seqs;
    std::vector<int8_t> last_logits_mask;
    std::vector<llama_token> last_logit_tokens;
    std::atomic<bool> in_use{false};
    int64_t decode_calls = 0;
    int64_t max_seqs_in_batch = 0;
};

struct llama_sampler {
    float temp = 0.0f;
    std::vector<llama_sampler *> children;
};

static uint64_t mix_hash(uint64_t h, llama_token tok, size_t pos) {
    h ^= uint64_t(uint32_t(tok)) + 0x9e3779b97f4a7c15ULL + (pos << 6) + (pos >> 2);
    h *= 1099511628211ULL;
    return h;
}

static uint64_t compute_prefix_hash(const std::vector<llama_token> & toks, size_t n) {
    uint64_t h = 14695981039346656037ULL;
    for (size_t i = 0; i < n; ++i) h = mix_hash(h, toks[i], i);
    return h;
}

extern "C" {

void llama_backend_init(void) {}

void llama_backend_free(void) {
    int leaked = g_live_samplers.load();
    if (leaked != 0) {
        fprintf(stderr, "[mock_llama] ERROR: %d samplers leaked!\n", leaked);
    }
}

struct llama_model_params llama_model_default_params(void) {
    return llama_model_params{-1};
}

struct llama_model * llama_model_load_from_file(const char * /*path_model*/, struct llama_model_params /*params*/) {
    auto * m = new llama_model();
    if (const char * h = getenv("HYDRA_MOCK_HYBRID")) m->is_hybrid = (atoi(h) != 0);
    if (const char * d = getenv("HYDRA_MOCK_DECODE_MS")) m->decode_delay_ms = std::max(0, atoi(d));
    if (const char * p = getenv("HYDRA_MOCK_PIECE_PAD")) m->piece_pad = std::max(0, atoi(p));
    return m;
}

void llama_model_free(struct llama_model * model) {
    delete model;
}

const struct llama_vocab * llama_model_get_vocab(const struct llama_model * model) {
    return &model->vocab;
}

bool llama_model_is_hybrid(const struct llama_model * model) {
    return model->is_hybrid;
}

bool llama_model_is_recurrent(const struct llama_model * /*model*/) {
    return false;
}

struct llama_context_params llama_context_default_params(void) {
    return llama_context_params{4096, 512, 4, 4, 4};
}

struct llama_context * llama_init_from_model(struct llama_model * model, struct llama_context_params params) {
    auto * c = new llama_context();
    c->model = model;
    c->n_ctx = params.n_ctx;
    c->n_batch = params.n_batch;
    c->n_seq_max = params.n_seq_max > 0 ? params.n_seq_max : 1;
    c->memory.ctx = c;
    c->seqs.resize(c->n_seq_max);
    return c;
}

void llama_free(struct llama_context * ctx) {
    if (!ctx) return;
    fprintf(stderr, "[mock_llama] stats decode_calls=%lld max_seqs_in_batch=%lld\n",
            (long long)ctx->decode_calls, (long long)ctx->max_seqs_in_batch);
    delete ctx;
}

uint32_t llama_n_ctx(const struct llama_context * ctx) {
    return ctx->n_ctx;
}

uint32_t llama_n_ctx_seq(const struct llama_context * ctx) {
    return ctx->n_ctx / ctx->n_seq_max;
}

int32_t llama_vocab_n_tokens(const struct llama_vocab * vocab) {
    return vocab->n_tokens;
}

bool llama_vocab_is_eog(const struct llama_vocab * /*vocab*/, llama_token token) {
    return token == kMockEogToken;
}

int32_t llama_tokenize(const struct llama_vocab * /*vocab*/, const char * text, int32_t text_len,
                       llama_token * tokens, int32_t n_tokens_max, bool /*add_special*/, bool /*parse_special*/) {
    if (text_len <= 0 || n_tokens_max <= 0) return 0;
    int32_t count = 0;
    int32_t i = 0;
    while (i < text_len && count < n_tokens_max) {
        while (i < text_len && text[i] == ' ') ++i;
        if (i >= text_len) break;
        uint32_t h = 2166136261u;
        while (i < text_len && text[i] != ' ') {
            h ^= (uint8_t)text[i++];
            h *= 16777619u;
        }
        tokens[count++] = llama_token(10 + (h % 30000));
    }
    if (count == 0 && n_tokens_max > 0) {
        tokens[count++] = 10;
    }
    return count;
}

int32_t llama_token_to_piece(const struct llama_vocab * /*vocab*/, llama_token token,
                             char * buf, int32_t length, int32_t /*lstrip*/, bool /*special*/) {
    if (length <= 0) return 0;
    int n = snprintf(buf, size_t(length), "T%d ", int(token));
    if (n < 0) return 0;
    if (const char * p = getenv("HYDRA_MOCK_PIECE_PAD")) {
        int pad = atoi(p);
        while (pad > 0 && n < length - 1) {
            buf[n++] = 'x';
            --pad;
        }
    }
    return n < length ? n : length - 1;
}

llama_memory_t llama_get_memory(const struct llama_context * ctx) {
    return const_cast<llama_memory_t>(&ctx->memory);
}

bool llama_memory_seq_rm(llama_memory_t mem, llama_seq_id seq_id, llama_pos p0, llama_pos /*p1*/) {
    auto * ctx = mem->ctx;
    if (seq_id < 0 || size_t(seq_id) >= ctx->seqs.size()) return false;
    auto & s = ctx->seqs[size_t(seq_id)];
    if (p0 < 0) {
        s.tokens.clear();
        s.ssm_hash = 14695981039346656037ULL;
        s.ssm_pos = 0;
        return true;
    }
    if (size_t(p0) > s.tokens.size()) return false;
    if (ctx->model->is_hybrid && s.ssm_pos != size_t(p0)) {
        fprintf(stderr, "[mock_llama] ERROR: hybrid seq %d rm to %d without checkpoint restore (ssm_pos=%zu)\n",
                seq_id, p0, s.ssm_pos);
        return false;
    }
    s.tokens.resize(size_t(p0));
    if (!ctx->model->is_hybrid) {
        s.ssm_hash = compute_prefix_hash(s.tokens, s.tokens.size());
        s.ssm_pos = s.tokens.size();
    }
    return true;
}

struct MockCkpt {
    size_t pos;
    uint64_t hash;
};

size_t llama_state_seq_get_size_ext(struct llama_context * /*ctx*/, llama_seq_id /*seq_id*/, uint32_t /*flags*/) {
    return sizeof(MockCkpt);
}

size_t llama_state_seq_get_data_ext(struct llama_context * ctx, uint8_t * dst, size_t size,
                                    llama_seq_id seq_id, uint32_t /*flags*/) {
    if (size < sizeof(MockCkpt) || seq_id < 0 || size_t(seq_id) >= ctx->seqs.size()) return 0;
    const auto & s = ctx->seqs[size_t(seq_id)];
    MockCkpt ck{s.ssm_pos, s.ssm_hash};
    std::memcpy(dst, &ck, sizeof(ck));
    return sizeof(MockCkpt);
}

size_t llama_state_seq_set_data_ext(struct llama_context * ctx, const uint8_t * src, size_t size,
                                    llama_seq_id seq_id, uint32_t /*flags*/) {
    if (size < sizeof(MockCkpt) || seq_id < 0 || size_t(seq_id) >= ctx->seqs.size()) return 0;
    MockCkpt ck{};
    std::memcpy(&ck, src, sizeof(ck));
    auto & s = ctx->seqs[size_t(seq_id)];
    if (ck.pos > s.tokens.size()) return 0;
    uint64_t expected = compute_prefix_hash(s.tokens, ck.pos);
    if (ck.hash != expected) {
        fprintf(stderr, "[mock_llama] ERROR: checkpoint hash mismatch on seq %d at pos %zu\n", seq_id, ck.pos);
        return 0;
    }
    s.ssm_pos = ck.pos;
    s.ssm_hash = ck.hash;
    return sizeof(MockCkpt);
}

int32_t llama_decode(struct llama_context * ctx, struct llama_batch batch) {
    bool expected = false;
    if (!ctx->in_use.compare_exchange_strong(expected, true)) {
        fprintf(stderr, "[mock_llama] ERROR: concurrent llama_decode detected!\n");
        return -1;
    }
    struct Guard {
        std::atomic<bool> & flag;
        ~Guard() { flag.store(false); }
    } guard{ctx->in_use};

    if (batch.n_tokens <= 0 || uint32_t(batch.n_tokens) > ctx->n_batch) {
        fprintf(stderr, "[mock_llama] ERROR: invalid batch.n_tokens=%d (n_batch=%u)\n",
                batch.n_tokens, ctx->n_batch);
        return -1;
    }

    if (ctx->model->decode_delay_ms > 0) {
        std::this_thread::sleep_for(std::chrono::milliseconds(ctx->model->decode_delay_ms));
    }

    ctx->decode_calls++;
    ctx->last_logits_mask.assign(size_t(batch.n_tokens), 0);
    ctx->last_logit_tokens.assign(size_t(batch.n_tokens), 0);

    std::vector<bool> seen_seq(ctx->n_seq_max, false);
    int64_t unique_seqs = 0;

    for (int32_t i = 0; i < batch.n_tokens; ++i) {
        if (batch.n_seq_id[i] != 1) return -2;
        llama_seq_id sid = batch.seq_id[i][0];
        if (sid < 0 || size_t(sid) >= ctx->seqs.size()) return -3;
        if (!seen_seq[size_t(sid)]) { seen_seq[size_t(sid)] = true; ++unique_seqs; }

        auto & s = ctx->seqs[size_t(sid)];
        if (batch.pos[i] != llama_pos(s.tokens.size())) {
            fprintf(stderr, "[mock_llama] ERROR: seq %d pos=%d != expected %zu\n",
                    sid, batch.pos[i], s.tokens.size());
            return -4;
        }
        s.ssm_hash = mix_hash(s.ssm_hash, batch.token[i], s.tokens.size());
        s.tokens.push_back(batch.token[i]);
        s.ssm_pos = s.tokens.size();

        ctx->last_logits_mask[size_t(i)] = batch.logits[i];
        if (batch.logits[i] != 0) {
            // Deterministic token derived from this sequence's prefix + state.
            llama_token next_tok = llama_token(100 + (s.ssm_hash % 29000));
            ctx->last_logit_tokens[size_t(i)] = next_tok;
        }
    }

    if (unique_seqs > ctx->max_seqs_in_batch) ctx->max_seqs_in_batch = unique_seqs;
    return 0;
}

struct llama_sampler_chain_params llama_sampler_chain_default_params(void) {
    return llama_sampler_chain_params{false};
}

struct llama_sampler * llama_sampler_chain_init(struct llama_sampler_chain_params /*params*/) {
    g_live_samplers.fetch_add(1);
    return new llama_sampler();
}

void llama_sampler_chain_add(struct llama_sampler * chain, struct llama_sampler * smpl) {
    chain->children.push_back(smpl);
}

struct llama_sampler * llama_sampler_init_greedy(void) {
    g_live_samplers.fetch_add(1);
    return new llama_sampler();
}

struct llama_sampler * llama_sampler_init_top_p(float /*p*/, size_t /*min_keep*/) {
    g_live_samplers.fetch_add(1);
    return new llama_sampler();
}

struct llama_sampler * llama_sampler_init_temp(float t) {
    g_live_samplers.fetch_add(1);
    auto * s = new llama_sampler();
    s->temp = t;
    return s;
}

struct llama_sampler * llama_sampler_init_dist(uint32_t /*seed*/) {
    g_live_samplers.fetch_add(1);
    return new llama_sampler();
}

llama_token llama_sampler_sample(struct llama_sampler * /*smpl*/, struct llama_context * ctx, int32_t idx) {
    if (idx < 0 || size_t(idx) >= ctx->last_logits_mask.size()) {
        fprintf(stderr, "[mock_llama] ERROR: invalid logit idx=%d (batch size=%zu)\n",
                idx, ctx->last_logits_mask.size());
        return kMockEogToken;
    }
    if (ctx->last_logits_mask[size_t(idx)] == 0) {
        fprintf(stderr, "[mock_llama] ERROR: sampled idx=%d where logits==0!\n", idx);
        return kMockEogToken;
    }
    return ctx->last_logit_tokens[size_t(idx)];
}

void llama_sampler_free(struct llama_sampler * smpl) {
    if (!smpl) return;
    for (auto * child : smpl->children) llama_sampler_free(child);
    delete smpl;
    g_live_samplers.fetch_sub(1);
}

int64_t llama_time_us(void) {
    auto now = std::chrono::steady_clock::now().time_since_epoch();
    return std::chrono::duration_cast<std::chrono::microseconds>(now).count();
}

} // extern "C"
