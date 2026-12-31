using System.Runtime.InteropServices;
using System.Text;
using Hydra.Core.V2;

namespace Tests.Core.V2;

public sealed class VocabLlamaTokenizerTests
{
    private static readonly IReadOnlyList<Dictionary<string, object>> SampleMessages =
    [
        new() { ["role"] = "system", ["content"] = "You are helpful." },
        new() { ["role"] = "user", ["content"] = "Hello UTF-8: café 🚀 日本語" },
    ];

    [Fact]
    public void TokenizeChat_SinglePassSuccess_CallsEachNativeFnOnce_AndPassesDirectUtf8()
    {
        var applyCalls = 0;
        var tokenizeCalls = 0;
        var expectedTemplate = "<|im_start|>system\nYou are helpful.<|im_end|>\n<|im_start|>user\nHello UTF-8: café 🚀 日本語<|im_end|>\n<|im_start|>assistant\n";
        var expectedBytes = Encoding.UTF8.GetBytes(expectedTemplate);
        byte[]? observedTextBytes = null;
        int[] expectedTokens = [101, 202, 303, 404, 505];

        int FakeApply(IntPtr tmpl, IntPtr chat, nuint nMsg, bool addAssistant, IntPtr buf, int length)
        {
            applyCalls++;
            Assert.Equal((nuint)2, nMsg);
            Assert.True(addAssistant);
            Assert.True(length > expectedBytes.Length);
            Marshal.Copy(expectedBytes, 0, buf, expectedBytes.Length);
            Marshal.WriteByte(buf, expectedBytes.Length, 0);
            return expectedBytes.Length;
        }

        int FakeTokenize(IntPtr vocab, IntPtr text, int textLen, IntPtr tokens, int nTokensMax, bool addSpecial, bool parseSpecial)
        {
            tokenizeCalls++;
            Assert.True(addSpecial);
            Assert.True(parseSpecial);
            Assert.Equal(expectedBytes.Length, textLen);
            Assert.True(nTokensMax >= Math.Max(textLen + 2, 16));
            observedTextBytes = new byte[textLen];
            Marshal.Copy(text, observedTextBytes, 0, textLen);
            // Verify NUL terminator is present right after textLen
            Assert.Equal(0, Marshal.ReadByte(text, textLen));
            Marshal.Copy(expectedTokens, 0, tokens, expectedTokens.Length);
            return expectedTokens.Length;
        }

        using var tokenizer = new VocabLlamaTokenizer(FakeApply, FakeTokenize);
        var actual = tokenizer.TokenizeChat(SampleMessages);

        Assert.Equal(1, applyCalls);
        Assert.Equal(1, tokenizeCalls);
        Assert.Equal(expectedBytes, observedTextBytes);
        Assert.Equal(expectedTokens, actual);
    }

    [Fact]
    public void TokenizeChat_ApplyTemplateResizeRetry_RetriesOnceWithExactSize()
    {
        var applyCalls = 0;
        var tokenizeCalls = 0;
        // Larger than the optimistic initial buffer for a tiny message
        var hugeTemplate = new string('A', 4096);
        var hugeBytes = Encoding.UTF8.GetBytes(hugeTemplate);
        var observedApplyLengths = new List<int>();
        byte[]? observedTextBytes = null;
        int[] expectedTokens = [1, 2, 3];

        int FakeApply(IntPtr tmpl, IntPtr chat, nuint nMsg, bool addAssistant, IntPtr buf, int length)
        {
            applyCalls++;
            observedApplyLengths.Add(length);
            if (length <= hugeBytes.Length)
            {
                return hugeBytes.Length;
            }
            Marshal.Copy(hugeBytes, 0, buf, hugeBytes.Length);
            Marshal.WriteByte(buf, hugeBytes.Length, 0);
            return hugeBytes.Length;
        }

        int FakeTokenize(IntPtr vocab, IntPtr text, int textLen, IntPtr tokens, int nTokensMax, bool addSpecial, bool parseSpecial)
        {
            tokenizeCalls++;
            observedTextBytes = new byte[textLen];
            Marshal.Copy(text, observedTextBytes, 0, textLen);
            Marshal.Copy(expectedTokens, 0, tokens, expectedTokens.Length);
            return expectedTokens.Length;
        }

        using var tokenizer = new VocabLlamaTokenizer(FakeApply, FakeTokenize);
        var actual = tokenizer.TokenizeChat([new() { ["role"] = "user", ["content"] = "hi" }]);

        Assert.Equal(2, applyCalls);
        Assert.Equal(1, tokenizeCalls);
        Assert.Equal(hugeBytes.Length + 1, observedApplyLengths[1]);
        Assert.Equal(hugeBytes, observedTextBytes);
        Assert.Equal(expectedTokens, actual);
    }

    [Fact]
    public void TokenizeChat_TokenizeResizeRetry_RetriesOnceWithExactNegativeCount()
    {
        var applyCalls = 0;
        var tokenizeCalls = 0;
        var rendered = Encoding.UTF8.GetBytes("hi");
        var expectedTokens = Enumerable.Range(10, 64).ToArray();
        var observedCapacities = new List<int>();

        int FakeApply(IntPtr tmpl, IntPtr chat, nuint nMsg, bool addAssistant, IntPtr buf, int length)
        {
            applyCalls++;
            Marshal.Copy(rendered, 0, buf, rendered.Length);
            return rendered.Length;
        }

        int FakeTokenize(IntPtr vocab, IntPtr text, int textLen, IntPtr tokens, int nTokensMax, bool addSpecial, bool parseSpecial)
        {
            tokenizeCalls++;
            observedCapacities.Add(nTokensMax);
            if (nTokensMax < expectedTokens.Length)
            {
                return -expectedTokens.Length;
            }
            Marshal.Copy(expectedTokens, 0, tokens, expectedTokens.Length);
            return expectedTokens.Length;
        }

        using var tokenizer = new VocabLlamaTokenizer(FakeApply, FakeTokenize);
        var actual = tokenizer.TokenizeChat([new() { ["role"] = "user", ["content"] = "hi" }]);

        Assert.Equal(1, applyCalls);
        Assert.Equal(2, tokenizeCalls);
        Assert.Equal(16, observedCapacities[0]); // Math.Max(2 + 2, 16)
        Assert.Equal(expectedTokens.Length, observedCapacities[1]);
        Assert.Equal(expectedTokens, actual);
    }

    [Fact]
    public void TokenizeChat_InvalidNativeReturns_ThrowInvalidDataException()
    {
        using var badTemplate = new VocabLlamaTokenizer(
            (_, _, _, _, _, _) => -1,
            (_, _, _, _, _, _, _) => 1);
        Assert.Throws<InvalidDataException>(() => badTemplate.TokenizeChat(SampleMessages));

        using var badTokenizeZero = new VocabLlamaTokenizer(
            (_, _, _, _, buf, _) => { Marshal.WriteByte(buf, 0, (byte)'x'); return 1; },
            (_, _, _, _, _, _, _) => 0);
        Assert.Throws<InvalidDataException>(() => badTokenizeZero.TokenizeChat(SampleMessages));

        using var badTokenizeMinValue = new VocabLlamaTokenizer(
            (_, _, _, _, buf, _) => { Marshal.WriteByte(buf, 0, (byte)'x'); return 1; },
            (_, _, _, _, _, _, _) => int.MinValue);
        Assert.Throws<InvalidDataException>(() => badTokenizeMinValue.TokenizeChat(SampleMessages));
    }

    [Fact]
    public void V2SchedulerService_DoesNotRequireMessageSummary()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        var scheduler = new V2SchedulerService(
            new FakeTokenizer([1, 2, 3]),
            dir,
            heads,
            new AffinityRouter(dir),
            new FakeHeadControl(),
            Serilog.Log.ForContext("component", "v2-test"),
            V2Fixtures.Template());

        Assert.False(scheduler.RequiresMessageSummary);
    }
}
