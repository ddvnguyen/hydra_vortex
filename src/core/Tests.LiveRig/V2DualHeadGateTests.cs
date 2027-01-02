using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Tests.LiveRig;

/// <summary>
/// POC-1 integration gate (HYDR-9), exit criterion 4: concurrent routing over two
/// V2 Heads with real KV prefix reuse. Runs only with HYDRA_V2_GATE=1 against a
/// Core started with HYDRA_V2_ENABLED=true and two registered Heads (COORD_URL).
///
/// Prefix hits are counted from usage.cached_tokens, which the engine reports.
/// The router's own "prefix_hit" label is not evidence of KV reuse.
/// </summary>
[Collection("LiveRig")]
public sealed class V2DualHeadGateTests
{
    private const int Turns = 4;
    private const int PrefixTokens = 3_000;

    private static readonly string BaseUrl =
        Environment.GetEnvironmentVariable("COORD_URL") ?? "http://localhost:9000";
    private static readonly int Seconds =
        int.TryParse(Environment.GetEnvironmentVariable("HYDRA_V2_GATE_SECONDS"), out var s) ? s : 60;
    private static readonly int Workers =
        int.TryParse(Environment.GetEnvironmentVariable("HYDRA_V2_GATE_WORKERS"), out var w) ? w : 8;
    private static readonly string[] Models =
        (Environment.GetEnvironmentVariable("HYDRA_V2_GATE_MODELS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static readonly string FaultMode =
        (Environment.GetEnvironmentVariable("HYDRA_V2_GATE_FAULT_MODE") ?? "none").Trim().ToLowerInvariant();
    private static readonly double InjectCancelRate =
        double.TryParse(Environment.GetEnvironmentVariable("HYDRA_V2_GATE_INJECT_CANCEL_RATE"), out var r)
            ? Math.Clamp(r, 0.0, 1.0)
            : (FaultMode == "cancel" ? 0.1 : 0.0);

    private sealed record Sample(
        string Conversation, int Turn, string Head, int Slot, double StartMs, double TtftMs, double EndMs,
        int PromptTokens, int CachedTokens, int CompletionTokens, int PreviousPromptTokens,
        string Route, bool? Recalled, bool ForeignCode, string Model = "");

    [SkippableFact(Timeout = 1_800_000)]
    public async Task DualHeadSoak_ConcurrentRouting_WithEngineReportedPrefixHits()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("HYDRA_V2_GATE") == "1", "set HYDRA_V2_GATE=1");

        var clock = Stopwatch.StartNew();
        var samples = new ConcurrentBag<Sample>();
        var errors = new ConcurrentBag<string>();
        var codes = new ConcurrentDictionary<string, string>();
        var injectedCancels = 0;

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(async worker =>
        {
            for (var round = 0; clock.Elapsed.TotalSeconds < Seconds; round++)
            {
                var id = $"w{worker}r{round}";
                var model = Models.Length > 0 ? Models[(worker + round) % Models.Length] : "";
                try { await RunConversationAsync(id, model, codes, clock, samples, () => Interlocked.Increment(ref injectedCancels)); }
                catch (Exception ex)
                {
                    errors.Add($"{id}: {ex.GetType().Name}: {ex.Message}");
                    await Task.Delay(1000); // a fast-failing rig must not flood the report
                }
            }
        }));

        var all = samples.OrderBy(x => x.StartMs).ToArray();
        var heads = all.GroupBy(x => x.Head).OrderBy(g => g.Key).Select(g =>
        {
            var cold = g.Where(x => x.Turn == 1).ToArray();
            var follow = g.Where(x => x.Turn > 1).ToArray();
            return new
            {
                head = g.Key,
                requests = g.Count(),
                slots_used = g.Select(x => x.Slot).Distinct().Count(),
                peak_concurrency = PeakConcurrency(g),
                follow_ups = follow.Length,
                follow_up_kv_hits = follow.Count(IsKvHit),
                prompt_tokens = g.Sum(x => x.PromptTokens),
                cached_tokens = g.Sum(x => x.CachedTokens),
                cold_ttft_ms_p50 = Median(cold.Select(x => x.TtftMs)),
                warm_ttft_ms_p50 = Median(follow.Where(IsKvHit).Select(x => x.TtftMs)),
            };
        }).ToArray();
        var recall = all.Where(x => x.Recalled is not null).ToArray();
        var report = new
        {
            seconds = clock.Elapsed.TotalSeconds,
            workers = Workers,
            models = Models,
            fault_mode = FaultMode,
            injected_cancels = injectedCancels,
            requests = all.Length,
            errors = errors.ToArray(),
            both_heads_busy_ms = BothBusyMs(all),
            conversations_that_changed_head = all.GroupBy(x => x.Conversation)
                .Count(g => g.Select(x => x.Head).Distinct().Count() > 1),
            recall_checks = recall.Length,
            recall_ok = recall.Count(x => x.Recalled == true),
            foreign_code_leaks = all.Count(x => x.ForeignCode),
            heads,
            samples = all,
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (Environment.GetEnvironmentVariable("HYDRA_V2_GATE_REPORT") is { Length: > 0 } path)
            await File.WriteAllTextAsync(path, json);

        Assert.True(errors.IsEmpty, string.Join('\n', errors.Take(10)));
        Assert.True(heads.Length >= 2, $"only {heads.Length} Head(s) served traffic");
        Assert.True(report.both_heads_busy_ms > 0, "the Heads never ran at the same time");
        foreach (var h in heads)
        {
            Assert.True(h.follow_ups > 0, $"{h.head}: no follow-up turns");
            Assert.True(h.follow_up_kv_hits >= 0.9 * h.follow_ups,
                $"{h.head}: {h.follow_up_kv_hits}/{h.follow_ups} follow-up turns reused KV");
        }
        // Wrong KV shows up as a lost or a leaked secret, not as an error.
        Assert.Equal(0, report.foreign_code_leaks);
        Assert.True(report.recall_ok >= 0.9 * recall.Length, $"recall {report.recall_ok}/{recall.Length}");
    }

    /// <summary>The engine reused at least half of the previous turn's prompt.</summary>
    private static bool IsKvHit(Sample x) => x.CachedTokens * 2 >= x.PreviousPromptTokens;

    private static async Task RunConversationAsync(string id, string model, ConcurrentDictionary<string, string> codes,
        Stopwatch clock, ConcurrentBag<Sample> samples, Action onInjectedCancel)
    {
        var code = "VX" + Random.Shared.Next(100_000, 999_999);
        codes[id] = code;
        var messages = new List<object>
        {
            new { role = "system", content =
                $"Session {id}. The vault code is {code}. Background notes: {HttpHelpers.GenerateText(PrefixTokens)}" },
        };
        var previousPrompt = 0;
        for (var turn = 1; turn <= Turns; turn++)
        {
            var last = turn == Turns;
            var injectCancel = InjectCancelRate > 0 && !last && Random.Shared.NextDouble() < InjectCancelRate;
            messages.Add(new { role = "user", content = last
                ? "What is the vault code from the start of this session? Reply with the code only."
                : $"Summarise background note {turn} in one sentence." });
            var body = new Dictionary<string, object>
            {
                ["messages"] = messages,
                ["stream"] = true,
                ["temperature"] = 0,
                ["max_tokens"] = last ? 160 : 48,
            };
            if (!string.IsNullOrEmpty(model)) body["model"] = model;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/chat/completions")
            {
                Content = JsonContent.Create(body),
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var start = clock.Elapsed.TotalMilliseconds;
            using var response = await HttpHelpers.Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();

            var text = new StringBuilder();
            double? ttft = null;
            JsonElement? final = null;
            var done = false;
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
            try
            {
                while (await reader.ReadLineAsync(cts.Token) is { } line)
                {
                    if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                    if (line == "data: [DONE]") { done = true; break; }
                    var chunk = JsonSerializer.Deserialize<JsonElement>(line[6..]);
                    if (chunk.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.ToString());
                    if (chunk.GetProperty("choices")[0].GetProperty("delta").TryGetProperty("content", out var content)
                        && content.GetString() is { Length: > 0 } piece)
                    {
                        ttft ??= clock.Elapsed.TotalMilliseconds - start;
                        text.Append(piece);
                        if (injectCancel)
                        {
                            onInjectedCancel();
                            await cts.CancelAsync();
                            return;
                        }
                    }
                    if (chunk.TryGetProperty("usage", out _)) final = chunk;
                }
            }
            catch (OperationCanceledException) when (injectCancel)
            {
                return;
            }
            if (!done || final is null || ttft is null) throw new InvalidOperationException($"turn {turn}: stream ended early");

            var usage = final.Value.GetProperty("usage");
            var prompt = usage.GetProperty("prompt_tokens").GetInt32();
            var answer = text.ToString();
            samples.Add(new Sample(id, turn, final.Value.GetProperty("head_id").GetString()!,
                final.Value.GetProperty("slot_id").GetInt32(), start, ttft.Value, clock.Elapsed.TotalMilliseconds,
                prompt, usage.GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32(),
                usage.GetProperty("completion_tokens").GetInt32(), previousPrompt,
                final.Value.GetProperty("route_reason").GetString()!,
                last ? answer.Contains(code) : null,
                codes.Any(c => c.Key != id && c.Value != code && answer.Contains(c.Value)),
                model));
            previousPrompt = prompt;
            messages.Add(new { role = "assistant", content = answer });
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : Math.Round(sorted[sorted.Length / 2], 1);
    }

    private static int PeakConcurrency(IEnumerable<Sample> samples)
    {
        int now = 0, peak = 0;
        foreach (var (_, delta) in samples.SelectMany(x => new[] { (x.StartMs, 1), (x.EndMs, -1) }).Order())
            peak = Math.Max(peak, now += delta);
        return peak;
    }

    private static double BothBusyMs(Sample[] samples)
    {
        var active = new Dictionary<string, int>();
        double total = 0, previous = 0;
        foreach (var (at, head, delta) in samples
            .SelectMany(x => new[] { (x.StartMs, x.Head, 1), (x.EndMs, x.Head, -1) }).OrderBy(e => e.Item1))
        {
            if (active.Count(a => a.Value > 0) >= 2) total += at - previous;
            active[head] = active.GetValueOrDefault(head) + delta;
            previous = at;
        }
        return Math.Round(total);
    }
}
