using System.Runtime.InteropServices;
using System.Text;
using Hydra.Core.V2;
using Xunit;

namespace Tests.Shared;

/// <summary>
/// HYDR-8 acceptance check #3 (and HYDR-7 tokenizer guard): verifies that
/// VocabLlamaTokenizer's GGUF vocab token IDs match an independent, direct
/// libllama.so call on the same template-rendered prompt. This catches chat
/// template drift / add-special-token mistakes in the C# wrapper.
///
/// Hermetic: when the native library or GGUF are unavailable (CI), the test
/// returns early. On the dev host set HYDRA_V2_LIBLLAMA / HYDRA_V2_MODEL to
/// run the real parity assertions; local evidence is recorded on HYDR-8.
/// </summary>
public sealed class TokenIdEqualityTests
{
    private static readonly IReadOnlyList<Dictionary<string, object>> Messages =
    [
        new() { ["role"] = "user", ["content"] = "hello" },
        new() { ["role"] = "assistant", ["content"] = "hi there" },
        new() { ["role"] = "user", ["content"] = "and now?" },
    ];

    [Fact]
    public void VocabLlamaTokenizer_TokenIdsMatchDirectLibllama()
    {
        var (library, model) = ResolveAssets();
        if (!TryLoad(model, library, out var tokenizer)) return;
        using (tokenizer)
        {
            var wrapped = tokenizer!.TokenizeChat(Messages);
            var repeat = tokenizer.TokenizeChat(Messages);
            Assert.NotEmpty(wrapped);
            Assert.Equal(wrapped, repeat);                       // deterministic
            Assert.All(wrapped, id => Assert.True(id >= 0));     // no sentinel/unset values

            var direct = DirectTokenize(model, library, Messages);
            Assert.Equal(direct.Length, wrapped.Length);         // exact token-ID parity
            Assert.Equal(direct, wrapped);
        }
    }

    [Fact]
    public void VocabLlamaTokenizer_DifferentPromptYieldsDifferentIds()
    {
        var (library, model) = ResolveAssets();
        if (!TryLoad(model, library, out var tokenizer)) return;
        using (tokenizer)
        {
            var shortIds = tokenizer!.TokenizeChat([new() { ["role"] = "user", ["content"] = "hello" }]);
            var longIds = tokenizer.TokenizeChat(Messages);
            Assert.NotEqual(shortIds, longIds);                  // prompt actually reaches the tokenizer
        }
    }

    private static (string Library, string Model) ResolveAssets() => (
        Environment.GetEnvironmentVariable("HYDRA_V2_LIBLLAMA")
            ?? "/mnt/SSD/llama-cpp-qwen4/bin/libllama.so",
        Environment.GetEnvironmentVariable("HYDRA_V2_MODEL")
            ?? "/mnt/SSD/Qwen3.5-4B-UD-Q5_K_XL.gguf");

    private static bool TryLoad(string model, string library, out VocabLlamaTokenizer? tokenizer)
    {
        if (!File.Exists(library) || !File.Exists(model)) { tokenizer = null; return false; }
        try { tokenizer = new VocabLlamaTokenizer(model, library); return true; }
        catch (Exception ex) when (ex is DllNotFoundException
                                   or EntryPointNotFoundException
                                   or InvalidDataException
                                   or TypeInitializationException)
        {
            tokenizer = null;
            return false; // native deps unavailable in this environment
        }
    }

    // ── Independent reference path ────────────────────────────────────────────
    // Declared here rather than reusing the production wrapper so a bug in the
    // wrapper's buffer sizing / add-special flags cannot make the test vacuous.

    [StructLayout(LayoutKind.Sequential)]
    private struct ModelParams
    {
        public IntPtr Devices, Overrides, ProgressCallback, ProgressUserData, KvOverrides, TensorSplit;
        public int NGpuLayers, SplitMode, LoadMode, LazyMode, MainGpu;
        public byte VocabOnly, CheckTensors, UseExtraBuilts, NoHost, NoAlloc, LoadMtp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChatMessage { public IntPtr Role, Content; }

    private delegate ModelParams DefaultParamsFn();
    private delegate IntPtr LoadFn(IntPtr path, ModelParams p);
    private delegate IntPtr GetVocabFn(IntPtr model);
    private delegate IntPtr ChatTemplateFn(IntPtr model, IntPtr name);
    private delegate int ApplyTemplateFn(IntPtr tmpl, IntPtr chat, nuint n,
        [MarshalAs(UnmanagedType.I1)] bool addAssistant, IntPtr buf, int len);
    private delegate int TokenizeFn(IntPtr vocab, IntPtr text, int textLen, IntPtr tokens,
        int max, [MarshalAs(UnmanagedType.I1)] bool addSpecial,
        [MarshalAs(UnmanagedType.I1)] bool parseSpecial);
    private delegate void FreeFn(IntPtr model);

    private static int[] DirectTokenize(string modelPath, string libraryPath,
        IReadOnlyList<Dictionary<string, object>> messages)
    {
        var lib = NativeLibrary.Load(libraryPath);
        try
        {
            var defaults = Bind<DefaultParamsFn>(lib, "llama_model_default_params");
            var load = Bind<LoadFn>(lib, "llama_model_load_from_file");
            var getVocab = Bind<GetVocabFn>(lib, "llama_model_get_vocab");
            var template = Bind<ChatTemplateFn>(lib, "llama_model_chat_template");
            var apply = Bind<ApplyTemplateFn>(lib, "llama_chat_apply_template");
            var tokenize = Bind<TokenizeFn>(lib, "llama_tokenize");
            var free = Bind<FreeFn>(lib, "llama_model_free");

            var p = defaults();
            p.VocabOnly = 1; p.NGpuLayers = 0; p.CheckTensors = 0;
            var mp = Marshal.StringToCoTaskMemUTF8(modelPath);
            IntPtr model;
            try { model = load(mp, p); }
            finally { Marshal.FreeCoTaskMem(mp); }
            if (model == IntPtr.Zero) throw new InvalidDataException("direct llama_model_load_from_file failed");
            try
            {
                var vocab = getVocab(model);
                var tmpl = template(model, IntPtr.Zero);
                var msgs = new ChatMessage[messages.Count];
                var owned = new List<IntPtr>();
                for (var i = 0; i < messages.Count; i++)
                {
                    var role = Marshal.StringToCoTaskMemUTF8(messages[i]["role"].ToString());
                    var content = Marshal.StringToCoTaskMemUTF8(messages[i]["content"].ToString());
                    owned.Add(role); owned.Add(content);
                    msgs[i] = new ChatMessage { Role = role, Content = content };
                }
                try
                {
                    var pinned = GCHandle.Alloc(msgs, GCHandleType.Pinned);
                    try
                    {
                        var chatPtr = pinned.AddrOfPinnedObject();
                        var need = apply(tmpl, chatPtr, (nuint)msgs.Length, true, IntPtr.Zero, 0);
                        var buf = new byte[need + 1];
                        var written = apply(tmpl, chatPtr, (nuint)msgs.Length, true,
                            Marshal.UnsafeAddrOfPinnedArrayElement(buf, 0), buf.Length);
                        var text = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(buf, 0, written));
                        var tp = Marshal.AllocHGlobal(text.Length + 1);
                        try
                        {
                            Marshal.Copy(text, 0, tp, text.Length);
                            Marshal.WriteByte(tp, text.Length, 0);
                            var count = tokenize(vocab, tp, text.Length, IntPtr.Zero, 0, true, false);
                            var outPtr = Marshal.AllocHGlobal(count * sizeof(int));
                            try
                            {
                                var got = tokenize(vocab, tp, text.Length, outPtr, count, true, false);
                                var ids = new int[got];
                                Marshal.Copy(outPtr, ids, 0, got);
                                return ids;
                            }
                            finally { Marshal.FreeHGlobal(outPtr); }
                        }
                        finally { Marshal.FreeHGlobal(tp); }
                    }
                    finally { pinned.Free(); }
                }
                finally { foreach (var ptr in owned) Marshal.FreeCoTaskMem(ptr); }
            }
            finally { free(model); }
        }
        finally { NativeLibrary.Free(lib); }
    }

    private static T Bind<T>(IntPtr lib, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, name));
}
