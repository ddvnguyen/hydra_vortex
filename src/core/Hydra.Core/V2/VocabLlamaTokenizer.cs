using System.Runtime.InteropServices;
using System.Text;

namespace Hydra.Core.V2;

/// <summary>
/// vocab_only llama.cpp tokenizer. Loads a GGUF with vocab_only=true (~10 MB
/// RAM, 0 VRAM), applies the GGUF-embedded chat template via
/// llama_chat_apply_template, then tokenizes with llama_tokenize(vocab, ...).
///
/// ABI mirrors /mnt/SSD/llama.cpp/include/llama.h (modern vocab-based API).
/// Symbol binding is late-bound via NativeLibrary so the library path can be
/// set with HYDRA_V2_LIBLLAMA (e.g. the sm_86 /mnt/SSD build on the 3060 host
/// or the sm_60 CUDA 12.9 build on the P100 VM). Hermetic tests use a fake
/// IV2Tokenizer and never load native code.
/// </summary>
public sealed class VocabLlamaTokenizer : IV2Tokenizer
{
    [StructLayout(LayoutKind.Sequential)]
    private struct llama_model_params
    {
        public IntPtr devices;
        public IntPtr tensor_buft_overrides;
        public int n_gpu_layers;
        public int split_mode;
        public int load_mode;
        public int lazy_mode;
        public int main_gpu;
        public IntPtr tensor_split;
        public IntPtr progress_callback;
        public IntPtr progress_callback_user_data;
        public IntPtr kv_overrides;
        public byte vocab_only;
        public byte check_tensors;
        public byte use_extra_bufts;
        public byte no_host;
        public byte no_alloc;
        public byte load_mtp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct llama_chat_message
    {
        public IntPtr Role;
        public IntPtr Content;
    }

    private delegate llama_model_params DefaultParamsFn();
    private delegate IntPtr LoadFromFileFn(IntPtr path, llama_model_params parameters);
    private delegate IntPtr ModelGetVocabFn(IntPtr model);
    private delegate IntPtr ModelChatTemplateFn(IntPtr model, IntPtr name);
    internal delegate int ChatApplyTemplateFn(IntPtr tmpl, IntPtr chat, nuint nMsg,
        [MarshalAs(UnmanagedType.I1)] bool addAssistant, IntPtr buf, int length);
    internal delegate int TokenizeFn(IntPtr vocab, IntPtr text, int textLen, IntPtr tokens,
        int nTokensMax, [MarshalAs(UnmanagedType.I1)] bool addSpecial,
        [MarshalAs(UnmanagedType.I1)] bool parseSpecial);
    private delegate void ModelFreeFn(IntPtr model);

    private readonly IntPtr _library;
    private readonly IntPtr _model;
    private readonly IntPtr _vocab;
    private readonly IntPtr _template;
    private readonly ModelChatTemplateFn? _chatTemplate;
    private readonly ChatApplyTemplateFn _applyTemplate;
    private readonly TokenizeFn _tokenize;
    private readonly ModelFreeFn? _modelFree;
    private bool _disposed;

    public string LibraryPath { get; }

    internal VocabLlamaTokenizer(ChatApplyTemplateFn applyTemplate, TokenizeFn tokenize)
    {
        LibraryPath = "<in-memory>";
        _applyTemplate = applyTemplate ?? throw new ArgumentNullException(nameof(applyTemplate));
        _tokenize = tokenize ?? throw new ArgumentNullException(nameof(tokenize));
    }

    public VocabLlamaTokenizer(string modelPath, string? libraryPath = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) throw new ArgumentException("modelPath is required", nameof(modelPath));
        LibraryPath = libraryPath ?? Environment.GetEnvironmentVariable("HYDRA_V2_LIBLLAMA") ?? "libllama.so";

        _library = NativeLibrary.Load(LibraryPath);
        try
        {
            var defaults = Bind<DefaultParamsFn>("llama_model_default_params");
            var load = Bind<LoadFromFileFn>("llama_model_load_from_file");
            var getVocab = Bind<ModelGetVocabFn>("llama_model_get_vocab");
            _chatTemplate = TryBind<ModelChatTemplateFn>("llama_model_chat_template");
            _applyTemplate = Bind<ChatApplyTemplateFn>("llama_chat_apply_template");
            _tokenize = Bind<TokenizeFn>("llama_tokenize");
            _modelFree = Bind<ModelFreeFn>("llama_model_free");

            var parameters = defaults();
            parameters.vocab_only = 1;   // exact GGUF vocab + chat template, zero weights/VRAM
            parameters.n_gpu_layers = 0;
            parameters.check_tensors = 0;

            var pathPtr = Marshal.StringToCoTaskMemUTF8(modelPath);
            try
            {
                _model = load(pathPtr, parameters);
            }
            finally
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
            if (_model == IntPtr.Zero) throw new InvalidDataException($"libllama could not load GGUF vocab: {modelPath}");

            _vocab = getVocab(_model);
            if (_vocab == IntPtr.Zero) throw new InvalidDataException("libllama returned a null vocab for vocab_only model");
            _template = _chatTemplate?.Invoke(_model, IntPtr.Zero) ?? IntPtr.Zero;
        }
        catch
        {
            NativeLibrary.Free(_library);
            throw;
        }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

    private T? TryBind<T>(string name) where T : Delegate
    {
        var ok = NativeLibrary.TryGetExport(_library, name, out var address);
        return ok ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
    }

    public int[] TokenizeChat(IReadOnlyList<Dictionary<string, object>> messages)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (messages is null || messages.Count == 0) throw new ArgumentException("messages are required", nameof(messages));

        var (textBuffer, textLen) = ApplyTemplate(messages);
        var textHandle = GCHandle.Alloc(textBuffer, GCHandleType.Pinned);
        try
        {
            var textPtr = textHandle.AddrOfPinnedObject();
            var tokens = new int[Math.Max(textLen + 2, 16)];
            int written;
            var tokensHandle = GCHandle.Alloc(tokens, GCHandleType.Pinned);
            try
            {
                written = _tokenize(_vocab, textPtr, textLen, tokensHandle.AddrOfPinnedObject(), tokens.Length, true, true);
            }
            finally
            {
                tokensHandle.Free();
            }

            if (written < 0)
            {
                if (written == int.MinValue) throw new InvalidDataException($"llama_tokenize failed ({written})");
                var needed = -written;
                tokens = new int[needed];
                var retryHandle = GCHandle.Alloc(tokens, GCHandleType.Pinned);
                try
                {
                    written = _tokenize(_vocab, textPtr, textLen, retryHandle.AddrOfPinnedObject(), needed, true, true);
                }
                finally
                {
                    retryHandle.Free();
                }
                if (written <= 0 || written > needed) throw new InvalidDataException($"llama_tokenize wrote {written}/{needed} tokens");
            }
            else if (written == 0 || written > tokens.Length)
            {
                throw new InvalidDataException($"llama_tokenize wrote {written}/{tokens.Length} tokens");
            }

            if (written == tokens.Length) return tokens;
            var result = new int[written];
            Array.Copy(tokens, result, written);
            return result;
        }
        finally
        {
            textHandle.Free();
        }
    }

    private (byte[] Buffer, int Length) ApplyTemplate(IReadOnlyList<Dictionary<string, object>> messages)
    {
        var msgArray = new llama_chat_message[messages.Count];
        var strings = new List<IntPtr>(messages.Count * 2);
        long estimatedBytes = 256;
        try
        {
            for (var i = 0; i < messages.Count; i++)
            {
                var role = Scalar(messages[i], "role") ?? "user";
                var content = Scalar(messages[i], "content") ?? "";
                estimatedBytes += Encoding.UTF8.GetMaxByteCount(role.Length)
                    + Encoding.UTF8.GetMaxByteCount(content.Length) + 64;
                var rolePtr = Marshal.StringToCoTaskMemUTF8(role);
                var contentPtr = Marshal.StringToCoTaskMemUTF8(content);
                strings.Add(rolePtr);
                strings.Add(contentPtr);
                msgArray[i] = new llama_chat_message { Role = rolePtr, Content = contentPtr };
            }

            var initialSize = (int)Math.Min(Math.Max(estimatedBytes, 256), int.MaxValue);
            var handle = GCHandle.Alloc(msgArray, GCHandleType.Pinned);
            try
            {
                var chatPtr = handle.AddrOfPinnedObject();
                var buf = new byte[initialSize];
                int written;
                var bufHandle = GCHandle.Alloc(buf, GCHandleType.Pinned);
                try
                {
                    written = _applyTemplate(_template, chatPtr, (nuint)msgArray.Length, true,
                        bufHandle.AddrOfPinnedObject(), buf.Length);
                }
                finally
                {
                    bufHandle.Free();
                }

                if (written <= 0) throw new InvalidDataException($"llama_chat_apply_template failed ({written})");

                if (written >= buf.Length)
                {
                    var needed = written;
                    buf = new byte[needed + 1];
                    var retryBufHandle = GCHandle.Alloc(buf, GCHandleType.Pinned);
                    try
                    {
                        written = _applyTemplate(_template, chatPtr, (nuint)msgArray.Length, true,
                            retryBufHandle.AddrOfPinnedObject(), buf.Length);
                    }
                    finally
                    {
                        retryBufHandle.Free();
                    }
                    if (written <= 0 || written > needed) throw new InvalidDataException($"llama_chat_apply_template wrote {written}/{needed}");
                }

                buf[written] = 0;
                return (buf, written);
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            foreach (var ptr in strings) Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static string? Scalar(Dictionary<string, object> message, string key)
    {
        if (!message.TryGetValue(key, out var value)) return null;
        return value switch
        {
            string s => s,
            System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.String => e.GetString(),
            _ => value.ToString(),
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_model != IntPtr.Zero) _modelFree?.Invoke(_model);
        if (_library != IntPtr.Zero) NativeLibrary.Free(_library);
    }
}
