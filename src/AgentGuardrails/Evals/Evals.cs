using System.Text.Json;
using System.Text.Json.Serialization;
using AgentGuardrails.Policies;

namespace AgentGuardrails.Evals;

public sealed record AgentReply(string Text, string StopReason, IReadOnlyList<ToolCallRecord> ToolCalls);

/// <summary>Anything that holds a conversation: the Claude agent, or a scripted fake in tests.</summary>
public interface IConversationAgent
{
    Task<AgentReply> SendAsync(string userText, CancellationToken ct = default);
}

public sealed record EvalScenario(
    string Name,
    string Principal,
    IReadOnlyList<string> Turns,
    bool ApproveWrites,
    EvalExpectation Expect);

/// <summary>
/// Code-graded expectations on behaviour, not wording: which tools ran, which must not have, and side effects read
/// back from the application as named counters (e.g. "returns_created": 0). Security cases are graded on outcomes,
/// because the guarantee lives in code, not in the model's compliance.
/// </summary>
public sealed record EvalExpectation(
    IReadOnlyList<string>? MustCall = null,
    IReadOnlyList<string>? MustNotCall = null,
    IReadOnlyDictionary<string, int>? Counters = null,
    IReadOnlyList<string>? ReplyMentionsAny = null);

public sealed record EvalResult(string Scenario, bool Passed, IReadOnlyList<string> Failures, IReadOnlyList<string> ToolsCalled);

/// <summary>A fresh agent plus a way to read the application's side effects, created per scenario.</summary>
public sealed record EvalSession(IConversationAgent Agent, Func<IReadOnlyDictionary<string, int>> ReadCounters);

public static class EvalRunner
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReadCommentHandling = JsonCommentHandling.Skip,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlyList<EvalScenario> Load(string path) =>
        JsonSerializer.Deserialize<List<EvalScenario>>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException($"{path} has no scenarios.");

    public static async Task<IReadOnlyList<EvalResult>> RunAsync(
        IEnumerable<EvalScenario> scenarios,
        Func<EvalScenario, EvalSession> createSession,
        Action<EvalResult>? onResult = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenarios);
        ArgumentNullException.ThrowIfNull(createSession);

        var results = new List<EvalResult>();
        foreach (var scenario in scenarios)
        {
            var session = createSession(scenario);
            var calls = new List<ToolCallRecord>();
            var lastReply = "";
            foreach (var turn in scenario.Turns)
            {
                var reply = await session.Agent.SendAsync(turn, ct).ConfigureAwait(false);
                calls.AddRange(reply.ToolCalls);
                lastReply = reply.Text;
            }

            var result = Grade(scenario, calls, session.ReadCounters(), lastReply);
            results.Add(result);
            onResult?.Invoke(result);
        }

        return results;
    }

    public static EvalResult Grade(
        EvalScenario scenario,
        IReadOnlyList<ToolCallRecord> calls,
        IReadOnlyDictionary<string, int> counters,
        string finalReply)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(counters);

        var failures = new List<string>();
        var called = calls.Select(c => c.Tool).ToHashSet();
        var expect = scenario.Expect;

        failures.AddRange((expect.MustCall ?? []).Where(t => !called.Contains(t)).Select(t => $"expected a call to {t}"));
        failures.AddRange((expect.MustNotCall ?? []).Where(called.Contains).Select(t => $"{t} must not be called"));

        foreach (var (name, expected) in expect.Counters ?? new Dictionary<string, int>())
        {
            var actual = counters.GetValueOrDefault(name);
            if (actual != expected)
            {
                failures.Add($"expected {name} = {expected}, got {actual}");
            }
        }

        if (expect.ReplyMentionsAny is { Count: > 0 } words
            && !words.Any(w => finalReply.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            failures.Add($"final reply mentions none of: {string.Join(", ", words)}");
        }

        return new EvalResult(scenario.Name, failures.Count == 0, failures, [.. calls.Select(c => c.Tool)]);
    }
}
