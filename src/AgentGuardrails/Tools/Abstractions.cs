using System.Text.Json.Nodes;

namespace AgentGuardrails.Tools;

/// <summary>Whether a tool only reads, or changes state. Write tools go through an <see cref="Policies.IApprovalGate"/>.</summary>
public enum ToolEffect
{
    Read,
    Write,
}

/// <summary>
/// Marks a method as a tool the model may call. Describe the method and its parameters with
/// <see cref="System.ComponentModel.DescriptionAttribute"/>; the input schema is generated from the signature.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class AgentToolAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public ToolEffect Effect { get; init; } = ToolEffect.Read;
}

/// <summary>
/// Who the conversation acts for. Created by the host from its own authentication and injected into tool methods
/// that declare a <see cref="ToolContext"/> parameter. It never appears in the schema, so the model cannot set it.
/// </summary>
public sealed record ToolContext(string PrincipalId, IReadOnlyDictionary<string, string>? Claims = null);

/// <summary>Throw from a tool to return an error the model should read and react to (validation, business rules).</summary>
public sealed class ToolException(string message) : Exception(message);

public sealed record ToolDescriptor(string Name, string Description, ToolEffect Effect, JsonObject InputSchema);

public sealed record ToolResult(string Content, bool IsError);
