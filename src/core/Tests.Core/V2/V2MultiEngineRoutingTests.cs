using Hydra.Core.V2;
using Serilog;
using Xunit;

namespace Tests.Core.V2;

public sealed class V2MultiEngineRoutingTests
{
    private static readonly ILogger Log = Serilog.Log.ForContext("component", "v2-test");

    [Fact]
    public async Task Basalt_Head_Receives_Prompt_Text_LlamaShim_Head_Receives_Tokens()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(new V2HeadInfo("h-llama", "llama-shim", "abi1", 2, true, "127.0.0.1", 9501, ModelAlias: "Qwen3.5-9B", WeightsId: "Qwen3.5-9B"));
        heads.Register(new V2HeadInfo("h-basalt", "basalt", "0.11.0", 2, true, "127.0.0.1", 9502, ModelAlias: "qwen4-35b-a3b", WeightsId: "qwen4-35b-a3b"));
        var control = new FakeHeadControl();
        var template = V2Fixtures.Template("llama-shim", "Qwen3.5-9B-Q4_K_M.gguf");
        var scheduler = new V2SchedulerService(new FakeTokenizer(1, 2, 3), dir, heads, new AffinityRouter(dir), control, Log, template);

        var reqLlama = new Dictionary<string, object> { ["model"] = "Qwen3.5-9B" };
        await scheduler.SubmitAsync(reqLlama, [new Dictionary<string, object> { ["role"] = "user", ["content"] = "hi" }], "s1", 4, 8, null, default);
        Assert.NotNull(control.Requests.Last().PromptTokens);
        Assert.True(control.Requests.Last().PromptTokens.Length > 0);
        Assert.Null(control.Requests.Last().Prompt);

        control.Requests.Clear();
        var reqBasalt = new Dictionary<string, object> { ["model"] = "qwen4-35b-a3b" };
        await scheduler.SubmitAsync(reqBasalt, [new Dictionary<string, object> { ["role"] = "user", ["content"] = "hi" }], "s2", 4, 8, null, default);
        Assert.NotNull(control.Requests.Last().Prompt);
        Assert.True(control.Requests.Last().Prompt!.Length > 0);
        Assert.Empty(control.Requests.Last().PromptTokens);
    }

    [Fact]
    public async Task Unknown_Model_Throws()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(new V2HeadInfo("h-llama", "llama-shim", "abi1", 2, true, "127.0.0.1", 9501, ModelAlias: "Qwen3.5-9B", WeightsId: "Qwen3.5-9B"));
        var control = new FakeHeadControl();
        var template = V2Fixtures.Template();
        var scheduler = new V2SchedulerService(new FakeTokenizer(1, 2, 3), dir, heads, new AffinityRouter(dir), control, Log, template);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scheduler.SubmitAsync(new Dictionary<string, object> { ["model"] = "nope" },
                [new Dictionary<string, object> { ["role"] = "user", ["content"] = "hi" }], "s", 4, 8, null, default));
    }
}