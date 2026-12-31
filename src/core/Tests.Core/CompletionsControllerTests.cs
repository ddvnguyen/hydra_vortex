using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hydra.Core.Controllers;
using Hydra.Core.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Tests.Core;

public sealed class CompletionsControllerTests
{
	private sealed class RecordingScheduler : IWorkerScheduler
	{
		public bool RequiresMessageSummary { get; init; } = true;
		public string? LastDispatchedNode => "test-node";
		public string? LastDispatchedModel => "test-model";
		public string? LastDispatchedTokenizer => "test-tok";
		public string? LastDispatchedModelName => "test-model-name";
		public string? LastDispatchedModelQuant => "Q4_K_M";
		public uint LastDispatchedModelCapabilities => 0;
		public int WarmLeaseCount => 0;

		public Dictionary<string, object>? CapturedBody { get; private set; }
		public List<Dictionary<string, object>>? CapturedMessages { get; private set; }
		public string? CapturedSessionId { get; private set; }
		public int CapturedEstimatedTokens { get; private set; } = -1;
		public int CapturedMaxTokens { get; private set; } = -1;
		public string? CapturedPrefixHash { get; private set; } = "__unset__";
		public int CapturedSystemPromptTokens { get; private set; } = -1;

		public Task<object> SubmitAsync(
			Dictionary<string, object> request,
			List<Dictionary<string, object>> messages,
			string sessionId,
			int estimatedTokens,
			int maxTokens,
			string? prefixHash,
			CancellationToken ct,
			int systemPromptTokens = 0)
		{
			CapturedBody = request;
			CapturedMessages = messages;
			CapturedSessionId = sessionId;
			CapturedEstimatedTokens = estimatedTokens;
			CapturedMaxTokens = maxTokens;
			CapturedPrefixHash = prefixHash;
			CapturedSystemPromptTokens = systemPromptTokens;
			return Task.FromResult<object>(new Dictionary<string, object> { ["ok"] = true });
		}

		public Task<object> MigrateSessionAsync(string sessionId, string targetNodeName, CancellationToken ct) =>
			throw new NotSupportedException();
		public Task EvictWarmSessionAsync(string sessionId, string nodeName, CancellationToken ct) =>
			Task.CompletedTask;
		public Task RunAsync(CancellationToken ct) => Task.CompletedTask;
		public Task NotifyStreamComplete(string sessionId) => Task.CompletedTask;
		public Task<bool> TrySwapQuantAsync(string workerName, string quantKey, string tensorPattern, string traceId, CancellationToken ct) =>
			Task.FromResult(false);
	}

	private static CompletionsController CreateController(IWorkerScheduler scheduler, string jsonBody, IDictionary<string, string>? headers = null)
	{
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(jsonBody));
		httpContext.Request.ContentType = "application/json";
		if (headers is not null)
		{
			foreach (var (k, v) in headers)
				httpContext.Request.Headers[k] = v;
		}
		return new CompletionsController(scheduler)
		{
			ControllerContext = new ControllerContext { HttpContext = httpContext }
		};
	}

	[Fact]
	public async Task V2Scheduler_SkipsMessageSummary_AndGeneratesRandomSessionId()
	{
		var scheduler = new RecordingScheduler { RequiresMessageSummary = false };
		var payload = """
		{
			"model": "hydra-auto",
			"messages": [
				{"role": "system", "content": "You are a helpful assistant."},
				{"role": "user", "content": "Hello world!", "metadata": {"turn": 1}}
			],
			"max_tokens": 128
		}
		""";

		var controller = CreateController(scheduler, payload);
		var actionResult = await controller.ChatCompletions(CancellationToken.None);

		Assert.IsType<JsonResult>(actionResult);
		Assert.Equal(0, scheduler.CapturedEstimatedTokens);
		Assert.Null(scheduler.CapturedPrefixHash);
		Assert.Equal(0, scheduler.CapturedSystemPromptTokens);
		Assert.Equal(128, scheduler.CapturedMaxTokens);

		Assert.NotNull(scheduler.CapturedSessionId);
		Assert.Matches(new Regex("^sess_[0-9a-f]{24}$"), scheduler.CapturedSessionId!);

		// Verify direct message parsing preserves all fields and JsonElement values
		Assert.NotNull(scheduler.CapturedMessages);
		Assert.Equal(2, scheduler.CapturedMessages!.Count);
		Assert.Equal("system", Assert.IsType<JsonElement>(scheduler.CapturedMessages[0]["role"]).GetString());
		Assert.Equal("You are a helpful assistant.", Assert.IsType<JsonElement>(scheduler.CapturedMessages[0]["content"]).GetString());
		Assert.Equal("user", Assert.IsType<JsonElement>(scheduler.CapturedMessages[1]["role"]).GetString());
		Assert.Equal("Hello world!", Assert.IsType<JsonElement>(scheduler.CapturedMessages[1]["content"]).GetString());
		Assert.Equal(1, Assert.IsType<JsonElement>(scheduler.CapturedMessages[1]["metadata"]).GetProperty("turn").GetInt32());
	}

	[Fact]
	public async Task V2Scheduler_GeneratesDistinctSessionIds_ForIdenticalRequests()
	{
		const string payload = """{"messages":[{"role":"user","content":"same"}]}""";
		var s1 = new RecordingScheduler { RequiresMessageSummary = false };
		var s2 = new RecordingScheduler { RequiresMessageSummary = false };

		await CreateController(s1, payload).ChatCompletions(CancellationToken.None);
		await CreateController(s2, payload).ChatCompletions(CancellationToken.None);

		Assert.NotNull(s1.CapturedSessionId);
		Assert.NotNull(s2.CapturedSessionId);
		Assert.NotEqual(s1.CapturedSessionId, s2.CapturedSessionId);
	}

	[Fact]
	public async Task V1Scheduler_ComputesMessageSummary_AndPreservesExplicitSessionId()
	{
		var scheduler = new RecordingScheduler { RequiresMessageSummary = true };
		var payload = """
		{
			"messages": [
				{"role": "system", "content": "You are a helpful assistant."},
				{"role": "user", "content": "Hello world!"}
			],
			"session_id": "client-sess-42"
		}
		""";

		var expected = Router.SummarizeMessages(
		[
			new Dictionary<string, object> { ["role"] = "system", ["content"] = "You are a helpful assistant." },
			new Dictionary<string, object> { ["role"] = "user", ["content"] = "Hello world!" },
		], computeSessionId: false);

		var controller = CreateController(scheduler, payload);
		var actionResult = await controller.ChatCompletions(CancellationToken.None);

		Assert.IsType<JsonResult>(actionResult);
		Assert.Equal("client-sess-42", scheduler.CapturedSessionId);
		Assert.Equal(expected.EstimatedTokens, scheduler.CapturedEstimatedTokens);
		Assert.Equal(expected.PrefixHash, scheduler.CapturedPrefixHash);
		Assert.Equal(expected.SystemPromptTokens, scheduler.CapturedSystemPromptTokens);
		Assert.False(scheduler.CapturedBody!.ContainsKey("session_id"));
	}

	[Theory]
	[InlineData("""{"model":"hydra-auto"}""")]
	[InlineData("""{"messages":"not-an-array"}""")]
	[InlineData("""{"messages":{"role":"user","content":"hi"}}""")]
	[InlineData("""{"messages":[123]}""")]
	[InlineData("""{"messages":[{"role":"user","content":"ok"},"bad"]}""")]
	public async Task InvalidMessagesField_ReturnsUnprocessableEntity(string payload)
	{
		var scheduler = new RecordingScheduler { RequiresMessageSummary = false };
		var controller = CreateController(scheduler, payload);

		var result = await controller.ChatCompletions(CancellationToken.None);

		Assert.IsType<UnprocessableEntityObjectResult>(result);
		Assert.Null(scheduler.CapturedMessages);
	}
}
