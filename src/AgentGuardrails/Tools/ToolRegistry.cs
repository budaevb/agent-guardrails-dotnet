using System.ComponentModel;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AgentGuardrails.Tools;

/// <summary>
/// Discovers <see cref="AgentToolAttribute"/> methods, generates strict JSON schemas for them and invokes them
/// with validated input. Provider-neutral: the Claude agent and the MCP adapter both sit on top of it.
/// </summary>
public sealed class ToolRegistry
{
    /// <summary>snake_case on the wire, unknown members rejected, constructor parameters and nullability enforced.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        // Numbers are numbers: no quoted-number leniency, which would also put regex patterns into the schemas.
        NumberHandling = JsonNumberHandling.Strict,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        // Output goes to a model, not into HTML: keep quotes and non-ASCII text readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Dictionary<string, RegisteredTool> _tools = new(StringComparer.Ordinal);

    public ToolRegistry(params object[] toolHosts)
    {
        ArgumentNullException.ThrowIfNull(toolHosts);
        foreach (var host in toolHosts)
        {
            foreach (var method in host.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.GetCustomAttribute<AgentToolAttribute>() is not { } attribute)
                {
                    continue;
                }

                var tool = RegisteredTool.Create(host, method, attribute);
                if (!_tools.TryAdd(tool.Descriptor.Name, tool))
                {
                    throw new InvalidOperationException($"Tool '{tool.Descriptor.Name}' is registered twice.");
                }
            }
        }
    }

    public IReadOnlyList<ToolDescriptor> Tools => [.. _tools.Values.Select(t => t.Descriptor)];

    public ToolDescriptor? Find(string name) => _tools.GetValueOrDefault(name)?.Descriptor;

    /// <summary>
    /// Runs a tool. Never throws for model mistakes or business-rule failures: those come back as
    /// <see cref="ToolResult.IsError"/> so the model can correct itself. Unexpected exceptions are reported
    /// generically, without internals, and rethrown only for cancellation.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(string name, JsonElement input, ToolContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!_tools.TryGetValue(name, out var tool))
        {
            return Error($"Unknown tool '{name}'.");
        }

        try
        {
            var value = await tool.InvokeAsync(input, context, ct).ConfigureAwait(false);
            return new ToolResult(JsonSerializer.Serialize(value, Json), false);
        }
        catch (JsonException ex)
        {
            return Error($"Invalid input for {name}: {ex.Message}");
        }
        catch (ToolException ex)
        {
            return Error(ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // A tool bug must not crash the conversation or leak a stack trace to the model.
        catch (Exception)
#pragma warning restore CA1031
        {
            return Error($"{name} failed unexpectedly. Tell the user the action could not be completed.");
        }
    }

    public static ToolResult Error(string message) =>
        new(JsonSerializer.Serialize(new { error = message }, Json), true);

    private sealed class RegisteredTool
    {
        private readonly object _host;
        private readonly MethodInfo _method;
        private readonly ParameterInfo[] _parameters;

        private RegisteredTool(object host, MethodInfo method, ToolDescriptor descriptor)
        {
            _host = host;
            _method = method;
            _parameters = method.GetParameters();
            Descriptor = descriptor;
        }

        public ToolDescriptor Descriptor { get; }

        public static RegisteredTool Create(object host, MethodInfo method, AgentToolAttribute attribute)
        {
            var description = method.GetCustomAttribute<DescriptionAttribute>()?.Description
                ?? throw new InvalidOperationException($"Tool '{attribute.Name}' needs a [Description].");
            var descriptor = new ToolDescriptor(attribute.Name, description, attribute.Effect, BuildSchema(method));
            return new RegisteredTool(host, method, descriptor);
        }

        public async Task<object?> InvokeAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            if (input.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Input must be a JSON object.");
            }

            var known = ModelParameters(_parameters).Select(WireName).ToHashSet(StringComparer.Ordinal);
            var unknown = input.EnumerateObject().Select(p => p.Name).FirstOrDefault(n => !known.Contains(n));
            if (unknown is not null)
            {
                throw new JsonException($"Unknown argument '{unknown}'.");
            }

            var args = new object?[_parameters.Length];
            for (var i = 0; i < _parameters.Length; i++)
            {
                var p = _parameters[i];
                args[i] = p.ParameterType switch
                {
                    var t when t == typeof(ToolContext) => context,
                    var t when t == typeof(CancellationToken) => ct,
                    _ => Bind(p, input),
                };
            }

            // DoNotWrapExceptions: a ToolException thrown by the tool must surface as itself, not as TargetInvocationException.
            var result = _method.Invoke(_host, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
            return result switch
            {
                Task task => await Unwrap(task).ConfigureAwait(false),
                ValueTask vt => await UnwrapValueTask(vt).ConfigureAwait(false),
                _ when _method.ReturnType.IsGenericType && _method.ReturnType.GetGenericTypeDefinition() == typeof(ValueTask<>) =>
                    await Unwrap((Task)_method.ReturnType.GetMethod("AsTask")!.Invoke(result, null)!).ConfigureAwait(false),
                _ => result,
            };
        }

        private static object? Bind(ParameterInfo p, JsonElement input)
        {
            if (!input.TryGetProperty(WireName(p), out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return IsRequired(p) ? throw new JsonException($"Missing required argument '{WireName(p)}'.") : p.DefaultValue;
            }

            return value.Deserialize(p.ParameterType, Json);
        }

        private static async Task<object?> Unwrap(Task task)
        {
            await task.ConfigureAwait(false);
            return task.GetType().IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
        }

        private static async Task<object?> UnwrapValueTask(ValueTask task)
        {
            await task.ConfigureAwait(false);
            return null;
        }

        private static JsonObject BuildSchema(MethodInfo method)
        {
            var properties = new JsonObject();
            var required = new JsonArray();
            var exporter = new JsonSchemaExporterOptions
            {
                TreatNullObliviousAsNonNullable = true,
                TransformSchemaNode = AddDescriptions,
            };

            foreach (var p in ModelParameters(method.GetParameters()))
            {
                var schema = Json.GetJsonSchemaAsNode(p.ParameterType, exporter);
                if (p.GetCustomAttribute<DescriptionAttribute>() is { } d && schema is JsonObject obj)
                {
                    obj["description"] = d.Description;
                }

                properties[WireName(p)] = schema;
                if (IsRequired(p))
                {
                    required.Add(WireName(p));
                }
            }

            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = required,
                ["additionalProperties"] = false,
            };
        }

        private static JsonNode AddDescriptions(JsonSchemaExporterContext ctx, JsonNode schema)
        {
            var provider = ctx.PropertyInfo?.AttributeProvider;
            if (provider?.GetCustomAttributes(typeof(DescriptionAttribute), inherit: true).FirstOrDefault() is DescriptionAttribute d
                && schema is JsonObject obj)
            {
                obj["description"] = d.Description;
            }

            return schema;
        }

        private static IEnumerable<ParameterInfo> ModelParameters(IEnumerable<ParameterInfo> parameters) =>
            parameters.Where(p => p.ParameterType != typeof(ToolContext) && p.ParameterType != typeof(CancellationToken));

        private static bool IsRequired(ParameterInfo p) => !p.HasDefaultValue;

        private static string WireName(ParameterInfo p) => Json.PropertyNamingPolicy!.ConvertName(p.Name!);
    }
}
