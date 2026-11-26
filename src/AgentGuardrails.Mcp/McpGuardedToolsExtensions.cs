using System.Text.Json;
using AgentGuardrails.Policies;
using AgentGuardrails.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentGuardrails.Mcp;

public sealed record McpExposureOptions
{
    /// <summary>
    /// Expose <see cref="ToolEffect.Write"/> tools. MCP clients such as Claude Code ask the user before each call;
    /// set to false for read-only deployments.
    /// </summary>
    public bool IncludeWriteTools { get; init; } = true;

    public IAuditSink? Audit { get; init; }
}

public static class McpGuardedToolsExtensions
{
    /// <summary>
    /// Serves a <see cref="ToolRegistry"/> over MCP: same schemas, same validation, same error semantics as the
    /// in-process agent. <paramref name="contextFactory"/> decides who the call acts for (from server config or
    /// the authenticated transport), never from tool arguments.
    /// </summary>
    public static IMcpServerBuilder WithGuardedTools(
        this IMcpServerBuilder builder,
        ToolRegistry registry,
        Func<RequestContext<CallToolRequestParams>, ToolContext> contextFactory,
        McpExposureOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(contextFactory);
        options ??= new McpExposureOptions();

        var exposed = registry.Tools.Where(t => options.IncludeWriteTools || t.Effect == ToolEffect.Read).ToList();
        var mcpTools = exposed.Select(ToMcpTool).ToList();

        return builder
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = mcpTools }))
            .WithCallToolHandler(async (request, ct) =>
            {
                var name = request.Params?.Name ?? "";
                var descriptor = exposed.FirstOrDefault(t => t.Name == name);
                if (descriptor is null)
                {
                    return Result(ToolRegistry.Error($"Unknown tool '{name}'."));
                }

                var context = contextFactory(request);
                var input = JsonSerializer.SerializeToElement(request.Params?.Arguments ?? new Dictionary<string, JsonElement>());
                var started = DateTimeOffset.UtcNow;
                var result = await registry.InvokeAsync(name, input, context, ct).ConfigureAwait(false);

                options.Audit?.Record(context, new ToolCallRecord(
                    name, descriptor.Effect, input.GetRawText(), Approved: true, result.IsError, result.Content, DateTimeOffset.UtcNow - started));
                return Result(result);
            });
    }

    private static Tool ToMcpTool(ToolDescriptor tool) => new()
    {
        Name = tool.Name,
        Description = tool.Description,
        InputSchema = JsonSerializer.SerializeToElement(tool.InputSchema),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = tool.Effect == ToolEffect.Read,
            DestructiveHint = tool.Effect == ToolEffect.Write,
            OpenWorldHint = false,
        },
    };

    private static CallToolResult Result(ToolResult result) => new()
    {
        Content = [new TextContentBlock { Text = result.Content }],
        IsError = result.IsError,
    };
}
