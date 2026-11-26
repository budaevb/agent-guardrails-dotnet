using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentGuardrails.Tools;

namespace AgentGuardrails.Policies;

public sealed record ApprovalRequest(ToolDescriptor Tool, string InputJson, ToolContext Context);

/// <summary>Human-in-the-loop checkpoint, consulted before every <see cref="ToolEffect.Write"/> tool runs.</summary>
public interface IApprovalGate
{
    Task<bool> ApproveAsync(ApprovalRequest request, CancellationToken ct);
}

/// <summary>Fixed decision: for tests, evals, or hosts whose writes are pre-authorized.</summary>
public sealed class FixedApprovalGate(bool approve) : IApprovalGate
{
    public static readonly FixedApprovalGate AlwaysApprove = new(true);
    public static readonly FixedApprovalGate AlwaysDeny = new(false);

    public Task<bool> ApproveAsync(ApprovalRequest request, CancellationToken ct) => Task.FromResult(approve);
}

/// <summary>One executed (or declined) tool call: what the agent did, for audit and for eval grading.</summary>
public sealed record ToolCallRecord(
    string Tool,
    ToolEffect Effect,
    string InputJson,
    bool Approved,
    bool IsError,
    string Result,
    TimeSpan Duration);

public interface IAuditSink
{
    void Record(ToolContext context, ToolCallRecord toolCall);
}

/// <summary>Keeps the audit trail in memory with PII masked. Swap for a database or log sink in production.</summary>
public sealed class InMemoryAuditSink : IAuditSink
{
    private readonly ConcurrentQueue<(string Principal, ToolCallRecord Call)> _entries = new();

    public IReadOnlyList<(string Principal, ToolCallRecord Call)> Entries => [.. _entries];

    public void Record(ToolContext context, ToolCallRecord toolCall)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(toolCall);
        _entries.Enqueue((PiiRedactor.Redact(context.PrincipalId),
            toolCall with { InputJson = PiiRedactor.Redact(toolCall.InputJson), Result = PiiRedactor.Redact(toolCall.Result) }));
    }
}

/// <summary>Masks e-mail addresses and card-like numbers before text is written to logs or reports.</summary>
public static partial class PiiRedactor
{
    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var masked = EmailPattern().Replace(text, m => $"{m.Groups["first"].Value}***@{m.Groups["domain"].Value}");
        return CardPattern().Replace(masked, m => $"****{m.Value[^4..]}");
    }

    [GeneratedRegex(@"(?<first>[A-Za-z0-9])[A-Za-z0-9._%+-]*@(?<domain>[A-Za-z0-9.-]+\.[A-Za-z]{2,})")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\b\d{13,19}\b")]
    private static partial Regex CardPattern();
}
