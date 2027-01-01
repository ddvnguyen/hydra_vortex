using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Hydra.Core.Models;
using Hydra.Core.Repositories;
using Hydra.Core.Services;
using Serilog;

namespace Hydra.Core.Controllers;

[ApiController]
public class ModelsController : ControllerBase
{
	[HttpGet("/v1/models")]
	public IActionResult Models()
	{
		var models = new List<object>();

		// Add all registered model aliases from ModelRegistry
		foreach (var alias in Hydra.Core.Services.ModelRegistry.RegisteredAliases)
		{
			models.Add(new { id = alias, @object = "model", owned_by = "hydra" });
		}

		// Add hydra-auto as a virtual alias for automatic routing
		models.Add(new { id = "hydra-auto", @object = "model", owned_by = "hydra" });

		return new JsonResult(new { @object = "list", data = models });
	}
}

[ApiController]
[Produces("application/json", "text/event-stream")]
public class CompletionsController : ControllerBase
{
	static JsonSerializerOptions _jsonOpts = new() { PropertyNameCaseInsensitive = true };
	private readonly IWorkerScheduler _scheduler;

	public CompletionsController(IWorkerScheduler scheduler) => _scheduler = scheduler;

	[HttpPost("/v1/chat/completions")]
	public async Task<IActionResult> ChatCompletions(CancellationToken ct)
	{
		var traceId = Router.NewTraceId();
		var sw = Stopwatch.StartNew();
		Dictionary<string, object>? body;
		try
		{
			// Read body using StreamReader which handles both Content-Length
			// and chunked transfer encoding (used by opencode's AI SDK).
			using var reader = new StreamReader(Request.Body, Encoding.UTF8);
			var json = await reader.ReadToEndAsync(ct);
			Log.Information("event=chat_completions_body_read trace_id={TraceId} elapsed_ms={ElapsedMs} body_bytes={BodyBytes}",
				traceId, sw.ElapsedMilliseconds, json.Length);
			if (string.IsNullOrWhiteSpace(json) || json.Length > 1_048_576)
			{
				return string.IsNullOrWhiteSpace(json)
					? BadRequest(new { error = "Empty request body" })
					: BadRequest(new { error = "Request body too large" });
			}
			body = JsonSerializer.Deserialize<Dictionary<string, object>>(json, _jsonOpts);
			Log.Information("event=chat_completions_body_parsed trace_id={TraceId} elapsed_ms={ElapsedMs}", traceId, sw.ElapsedMilliseconds);
		}
		catch
		{
			return BadRequest(new { error = "Invalid JSON" });
		}

		if (body is null || !body.TryGetValue("messages", out var msgObj) || msgObj is not JsonElement msgsEl)
		{
			return UnprocessableEntity(new { error = "messages is required" });
		}

		if (msgsEl.ValueKind != JsonValueKind.Array)
		{
			return UnprocessableEntity(new { error = "messages must be a JSON array" });
		}

		var messages = new List<Dictionary<string, object>>(msgsEl.GetArrayLength());
		foreach (var msgEl in msgsEl.EnumerateArray())
		{
			if (msgEl.ValueKind != JsonValueKind.Object)
			{
				return UnprocessableEntity(new { error = "each message must be a JSON object" });
			}

			var msgDict = new Dictionary<string, object>();
			foreach (var prop in msgEl.EnumerateObject())
			{
				msgDict[prop.Name] = prop.Value.Clone();
			}
			messages.Add(msgDict);
		}
		Log.Information("event=chat_completions_messages_deserialized trace_id={TraceId} elapsed_ms={ElapsedMs} message_count={MessageCount} tools_present={ToolsPresent}",
			traceId, sw.ElapsedMilliseconds, messages.Count, body.ContainsKey("tools"));

		int maxTokens = body.TryGetValue("max_tokens", out var mt)
			&& mt is JsonElement mte ? mte.GetInt32() : 1024;
		// Ensure max_tokens is in the body so llama-server gets it (OpenWebUI omits it)
		body["max_tokens"] = maxTokens;
		// Session ID resolution priority:
		//   1. X-Session-Id HTTP header (Python Coordinator compat)
		//   2. x-opencode-session HTTP header (opencode proxy injection)
		//   3. x-conversation-id HTTP header (generic conversation tracking)
		//   4. session_id from JSON body
		//   5. Auto-derived from message content (SHA256 fallback)
		string? sessionId = null;
		if (Request.Headers.TryGetValue("X-Session-Id", out var xsHdr))
			sessionId = xsHdr.FirstOrDefault();
		if (sessionId == null && Request.Headers.TryGetValue("x-opencode-session", out var osHdr))
			sessionId = osHdr.FirstOrDefault();
		if (sessionId == null && Request.Headers.TryGetValue("x-conversation-id", out var ciHdr))
			sessionId = ciHdr.FirstOrDefault();
		if (sessionId == null && body.TryGetValue("session_id", out var sid)
			&& sid is JsonElement side)
			sessionId = side.GetString();

		// Strip internal fields before forwarding to llama-server
		body.Remove("session_id");

		int estimatedTokens = 0;
		string? prefixHash = null;
		int systemPromptTokens = 0;
		if (_scheduler.RequiresMessageSummary)
		{
			// Single pass: derive session ID (only when needed), token estimate, and prefix hash
			var summary = Router.SummarizeMessages(messages, computeSessionId: sessionId is null);
			estimatedTokens = summary.EstimatedTokens;
			prefixHash = summary.PrefixHash;
			systemPromptTokens = summary.SystemPromptTokens;
			if (sessionId == null)
			{
				// Per-request salt: ensure unique session IDs for identical requests
				// when no session_id is provided by the client.
				var salt = $"|{Environment.CurrentManagedThreadId}|{Stopwatch.GetTimestamp()}";
				sessionId = $"sess_{Convert.ToHexStringLower(
					SHA256.HashData(Encoding.UTF8.GetBytes(summary.SessionId[5..] + salt)))[..24]}";
			}
		}
		else if (sessionId == null)
		{
			Span<byte> randomBytes = stackalloc byte[12];
			RandomNumberGenerator.Fill(randomBytes);
			sessionId = $"sess_{Convert.ToHexStringLower(randomBytes)}";
		}
		Log.Information("event=chat_completions_summarized trace_id={TraceId} elapsed_ms={ElapsedMs} estimated_tokens={EstimatedTokens} system_prompt_tokens={SystemPromptTokens} session_id={SessionId}",
			traceId, sw.ElapsedMilliseconds, estimatedTokens, systemPromptTokens, sessionId);

		try
		{
			Log.Information("event=chat_completions_submit_start trace_id={TraceId} elapsed_ms={ElapsedMs}", traceId, sw.ElapsedMilliseconds);
			var result = await _scheduler.SubmitAsync(body, messages, sessionId, estimatedTokens, maxTokens, prefixHash, ct, systemPromptTokens);
			Log.Information("event=chat_completions_submit_returned trace_id={TraceId} elapsed_ms={ElapsedMs} is_stream={IsStream}",
				traceId, sw.ElapsedMilliseconds, result is IAsyncEnumerable<byte[]>);
			if (result is IAsyncEnumerable<byte[]> stream)
			{
				Response.ContentType = "text/event-stream";
				Response.Headers["X-Hydra-Node"] = _scheduler.LastDispatchedNode ?? "unknown";
				// M-Perf.9 #289 / #470: surface the model identity that served this
				// response. Replaced X-Hydra-Model-Hash with per-field identity
				// headers so clients can inspect tokenizer/name/quant/caps.
				var model = _scheduler.LastDispatchedModel;
				var tokenizer = _scheduler.LastDispatchedTokenizer;
				var modelName = _scheduler.LastDispatchedModelName;
				if (!string.IsNullOrEmpty(model))
					Response.Headers["X-Hydra-Model"] = model;
				if (!string.IsNullOrEmpty(tokenizer))
					Response.Headers["X-Hydra-Tokenizer"] = tokenizer;
				if (!string.IsNullOrEmpty(modelName))
					Response.Headers["X-Hydra-Model-Name"] = modelName;
				await foreach (var chunk in stream.WithCancellation(ct))
				{
					await Response.Body.WriteAsync(chunk, ct);
				}
				return new EmptyResult();
			}

			// Non-streaming path: headers must be set on the JsonResult
			// controller context, not on the response body. We attach the
			// same model identity headers here.
			Response.Headers["X-Hydra-Node"] = _scheduler.LastDispatchedNode ?? "unknown";
			var modelNs = _scheduler.LastDispatchedModel;
			var tokenizerNs = _scheduler.LastDispatchedTokenizer;
			var modelNameNs = _scheduler.LastDispatchedModelName;
			if (!string.IsNullOrEmpty(modelNs))
				Response.Headers["X-Hydra-Model"] = modelNs;
			if (!string.IsNullOrEmpty(tokenizerNs))
				Response.Headers["X-Hydra-Tokenizer"] = tokenizerNs;
			if (!string.IsNullOrEmpty(modelNameNs))
				Response.Headers["X-Hydra-Model-Name"] = modelNameNs;
			return new JsonResult(result);
		}
		catch (OperationCanceledException)
		{
			return StatusCode(499);
		}
		catch (Exception ex)
		{
			return StatusCode(503, new { error = ex.Message });
		}
		finally
		{
			// Fire-and-forget on purpose: the SSE stream is already done (or
			// the client cancelled) — the HTTP response should not wait for the
			// round-trip to StateGet + Store Put. The race that #277 fixed
			// is still closed because NotifyStreamComplete awaits the bg-save
			// internally *before* releasing the slot lease, so the slot is not
			// returned to the pool while a save is in flight. Disposal of the
			// lease is wrapped in try/catch inside NotifyStreamComplete so an
			// exception becomes a log line rather than an unobserved task.
			_ = _scheduler.NotifyStreamComplete(sessionId);
		}
	}
}

[ApiController]
public class HealthController : ControllerBase
{
	private readonly CoordinatorConfig _cfg;
	private readonly ISessionLedger _ledger;
	private readonly IWorkerTracker _tracker;
	private readonly IHealthMonitorService _health;

	public HealthController(CoordinatorConfig cfg, ISessionLedger ledger, IWorkerTracker tracker, IHealthMonitorService health)
		=> (_cfg, _ledger, _tracker, _health) = (cfg, ledger, tracker, health);

	[HttpGet("/health")]
	public IActionResult Health()
	{
		var nodes = new Dictionary<string, object>();
		foreach (var w in _cfg.Workers)
			nodes[w.Name] = new { healthy = _tracker.IsHealthy(w.Name), slots_total = w.Slots, slots_idle = _tracker.FreeSlotCount(w.Name), stuck_slots = _health.GetNodeInfo(w.Name)?.StuckSlots ?? 0 };
		return new JsonResult(new { status = _health.IsStoreHealthy ? "healthy" : "degraded", nodes, store = new { healthy = _health.IsStoreHealthy } });
	}

	[HttpGet("/status")]
	public IActionResult Status()
	{
		var sessions = _ledger.AllSessions().Values.ToList();
		var nodes = new Dictionary<string, object>();
		foreach (var w in _cfg.Workers)
			nodes[w.Name] = new { tracker_status = _tracker.GetStatus(w.Name), busy_duration_s = _tracker.GetElapsedSeconds(w.Name), slots_total = w.Slots, slots_idle = 0 };
		return new JsonResult(new { sessions = new { active = _ledger.ActiveCount, sessions }, routing_stats = new { total = CoordinatorMetrics.RequestsTotalAll.Value }, nodes });
	}
}

[ApiController]
public class SessionsController : ControllerBase
{
	private readonly ISessionLedger _ledger;
	private readonly IWorkerScheduler _scheduler;

	public SessionsController(ISessionLedger ledger, IWorkerScheduler scheduler)
		=> (_ledger, _scheduler) = (ledger, scheduler);

	[HttpGet("/sessions")]
	public IActionResult List() => new JsonResult(_ledger.AllSessions().Values.ToList());

	[HttpDelete("/sessions/{sessionId}")]
	public IActionResult Evict(string sessionId) { _ledger.MarkEvicted(sessionId); return new JsonResult(new { evicted = true }); }

	[HttpPost("/sessions/{sessionId}/migrate")]
	public async Task<IActionResult> Migrate(string sessionId, [FromBody] Dictionary<string, object> body, CancellationToken ct)
	{
		var target = body.TryGetValue("target", out var t) ? t.ToString() : null;
		if (string.IsNullOrEmpty(target))
			return BadRequest(new { error = "target worker name required" });

		try
		{
			var result = await _scheduler.MigrateSessionAsync(sessionId, target, ct);
			return new JsonResult(result);
		}
		catch (InvalidOperationException ex)
		{
			return BadRequest(new { error = ex.Message });
		}
	}
}
