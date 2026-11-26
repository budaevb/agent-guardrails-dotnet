using System.Diagnostics;
using System.Text.Json;
using AgentGuardrails.Evals;
using AgentGuardrails.Policies;
using AgentGuardrails.Tools;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace AgentGuardrails.Claude;

public enum AgentEffort
{
    Low,
    Medium,
    High,
}

public sealed record ClaudeAgentOptions
{
    /// <summary>Frozen system prompt. Keep dynamic data out of it (use tools) so the prompt cache keeps hitting.</summary>
    public required string SystemPrompt { get; init; }

    public string Model { get; init; } = "claude-opus-5-5";

    public AgentEffort Effort { get; init; } = AgentEffort.Medium;

    /// <summary>Hard stop for runaway tool loops within one user turn.</summary>
    public int MaxModelCallsPerTurn { get; init; } = 8;

    public int MaxTokens { get; init; } = 4096;

    /// <summary>Constrained decoding of tool arguments against the generated schemas.</summary>
    public bool StrictTools { get; init; } = true;

    public string RefusalMessage { get; init; } = "Sorry, I can't help with that request. A human colleague will follow up.";

    public string LoopLimitMessage { get; init; } = "I couldn't finish this automatically. A human colleague will take over.";
}

/// <summary>
/// Guarded tool-use loop over the Claude Messages API. Written by hand rather than with the SDK tool runner because
/// it owns policies a generic runner doesn't: the host-supplied <see cref="ToolContext"/> passed to every tool, the
/// approval gate on <see cref="ToolEffect.Write"/> tools, the audit trail, and a bounded loop.
/// </summary>
public sealed class ClaudeAgent : IConversationAgent
{
    private readonly AnthropicClient _client;
    private readonly ToolRegistry _tools;
    private readonly ToolContext _context;
    private readonly IApprovalGate _approvals;
    private readonly IAuditSink? _audit;
    private readonly ClaudeAgentOptions _options;
    private readonly List<BetaToolUnion> _toolDefinitions;

    // Append-only: earlier turns are never edited, so thinking blocks stay valid and the cached prefix keeps matching.
    private readonly List<BetaMessageParam> _history = [];

    public ClaudeAgent(
        AnthropicClient client,
        ToolRegistry tools,
        ToolContext context,
        IApprovalGate approvals,
        ClaudeAgentOptions options,
        IAuditSink? audit = null)
    {
        _client = client;
        _tools = tools;
        _context = context;
        _approvals = approvals;
        _options = options;
        _audit = audit;
        _toolDefinitions = [.. tools.Tools.Select(ToClaudeTool)];
    }

    public IReadOnlyList<BetaMessageParam> History => _history;

    public async Task<AgentReply> SendAsync(string userText, CancellationToken ct = default)
    {
        _history.Add(new BetaUserMessageParam { Content = userText });
        var calls = new List<ToolCallRecord>();

        for (var i = 0; i < _options.MaxModelCallsPerTurn; i++)
        {
            var response = await _client.Beta.Messages.Create(BuildRequest(), ct).ConfigureAwait(false);
            var stopReason = response.StopReason?.Raw() ?? "unknown";

            if (stopReason == "refusal")
            {
                return new AgentReply(_options.RefusalMessage, stopReason, calls);
            }

            var (echo, toolUses, text) = Split(response);
            _history.Add(new BetaAssistantMessageParam { Content = echo });

            if (toolUses.Count == 0)
            {
                return new AgentReply(text, stopReason, calls);
            }

            // Every tool_use gets exactly one tool_result, and all results go back in one user message.
            var results = new List<BetaContentBlockParam>(toolUses.Count);
            foreach (var use in toolUses)
            {
                var record = await RunToolAsync(use, ct).ConfigureAwait(false);
                calls.Add(record);
                _audit?.Record(_context, record);
                results.Add(new BetaToolResultBlockParam { ToolUseID = use.ID, Content = record.Result, IsError = record.IsError });
            }

            _history.Add(new BetaUserMessageParam { Content = results });
        }

        return new AgentReply(_options.LoopLimitMessage, "max_model_calls", calls);
    }

    private async Task<ToolCallRecord> RunToolAsync(BetaToolUseBlock use, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var input = JsonSerializer.SerializeToElement(use.Input);
        var inputJson = input.GetRawText();
        var descriptor = _tools.Find(use.Name);
        var effect = descriptor?.Effect ?? ToolEffect.Read;

        if (descriptor is { Effect: ToolEffect.Write }
            && !await _approvals.ApproveAsync(new ApprovalRequest(descriptor, inputJson, _context), ct).ConfigureAwait(false))
        {
            var declined = ToolRegistry.Error("A human reviewer declined this action. Tell the user it needs manual review; do not retry.");
            return new ToolCallRecord(use.Name, effect, inputJson, false, true, declined.Content, Stopwatch.GetElapsedTime(started));
        }

        var result = await _tools.InvokeAsync(use.Name, input, _context, ct).ConfigureAwait(false);
        return new ToolCallRecord(use.Name, effect, inputJson, true, result.IsError, result.Content, Stopwatch.GetElapsedTime(started));
    }

    private MessageCreateParams BuildRequest() => new()
    {
        Model = _options.Model,
        MaxTokens = _options.MaxTokens,
        Thinking = new BetaThinkingConfigAdaptive(),
        OutputConfig = new BetaOutputConfig { Effort = MapEffort(_options.Effort) },
        // A policy decline is re-served by a fallback model inside the same call instead of failing the conversation.
        Betas = ["server-side-fallback-2026-07-01"],
        Fallbacks = new Default(),
        System = new List<BetaTextBlockParam>
        {
            new() { Text = _options.SystemPrompt, CacheControl = new BetaCacheControlEphemeral() },
        },
        Tools = _toolDefinitions,
        Messages = _history,
    };

    private BetaToolUnion ToClaudeTool(ToolDescriptor tool) => new BetaTool
    {
        Name = tool.Name,
        Description = tool.Effect == ToolEffect.Write
            ? tool.Description + " Changes data; a human approves the call before it runs."
            : tool.Description,
        InputSchema = InputSchema.FromRawUnchecked(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(tool.InputSchema.ToJsonString())!),
        Strict = _options.StrictTools,
    };

    private static (List<BetaContentBlockParam> Echo, List<BetaToolUseBlock> ToolUses, string Text) Split(BetaMessage response)
    {
        var echo = new List<BetaContentBlockParam>();
        var toolUses = new List<BetaToolUseBlock>();
        var text = new List<string>();

        foreach (var block in response.Content)
        {
            if (block.TryPickThinking(out var thinking))
            {
                // Echoed unchanged with its signature, so the model keeps its reasoning across tool calls.
                echo.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
            }
            else if (block.TryPickRedactedThinking(out var redacted))
            {
                echo.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
            }
            else if (block.TryPickText(out var t))
            {
                echo.Add(new BetaTextBlockParam { Text = t.Text });
                text.Add(t.Text);
            }
            else if (block.TryPickToolUse(out var use))
            {
                echo.Add(new BetaToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input });
                toolUses.Add(use);
            }
        }

        return (echo, toolUses, string.Join("\n", text).Trim());
    }

    private static Effort MapEffort(AgentEffort effort) => effort switch
    {
        AgentEffort.Low => Effort.Low,
        AgentEffort.High => Effort.High,
        _ => Effort.Medium,
    };
}
