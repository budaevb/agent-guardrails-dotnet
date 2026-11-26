using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentGuardrails.Tools;

namespace AgentGuardrails.Tests.Framework;

public enum Priority
{
    Low,
    VeryHigh,
}

public sealed record NoteAdded(string Owner, string Text, Priority Priority);

/// <summary>A deliberately non-commerce tool host: the framework must not care what the domain is.</summary>
public sealed class NotesTools
{
    private readonly List<(string Owner, string Text)> _notes = [("alice", "a1"), ("alice", "a2"), ("bob", "b1")];

    [AgentTool("list_notes")]
    [Description("List the caller's notes.")]
    public IReadOnlyList<string> List(ToolContext context, [Description("Maximum notes to return")] int limit = 10) =>
        [.. _notes.Where(n => n.Owner == context.PrincipalId).Take(limit).Select(n => n.Text)];

    [AgentTool("add_note", Effect = ToolEffect.Write)]
    [Description("Add a note.")]
    public async Task<NoteAdded> AddAsync(ToolContext context, string text, Priority priority, CancellationToken ct)
    {
        await Task.Delay(1, ct);
        _notes.Add((context.PrincipalId, text));
        return new NoteAdded(context.PrincipalId, text, priority);
    }

    [AgentTool("count_tags")]
    [Description("Count tags.")]
    public ValueTask<int> CountTags(string[] tags) => ValueTask.FromResult(tags.Length);

    [AgentTool("reject")]
    [Description("Fails with a business error.")]
    public string Reject() => throw new ToolException("Notes are read-only on Sundays.");

    [AgentTool("explode")]
    [Description("Fails with a bug.")]
    public string Explode() => throw new InvalidOperationException("Server=prod;Password=hunter2");
}

public class ToolRegistryTests
{
    private readonly ToolRegistry _registry = new(new NotesTools());
    private static readonly ToolContext Alice = new("alice");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private JsonObject Schema(string tool) => _registry.Find(tool)!.InputSchema;

    [Fact]
    public void Schema_is_generated_from_the_signature_without_host_injected_parameters()
    {
        var schema = Schema("add_note");

        Assert.Equal(["text", "priority"], schema["required"]!.AsArray().Select(n => (string)n!));
        Assert.False((bool)schema["additionalProperties"]!);
        Assert.Null(schema["properties"]!["context"]);
        Assert.Null(schema["properties"]!["ct"]);
        Assert.Equal(["low", "very_high"], schema["properties"]!["priority"]!["enum"]!.AsArray().Select(n => (string)n!));
    }

    [Fact]
    public void Optional_parameters_are_not_required_and_carry_their_description()
    {
        var schema = Schema("list_notes");

        Assert.Empty(schema["required"]!.AsArray());
        Assert.Equal("Maximum notes to return", (string?)schema["properties"]!["limit"]!["description"]);
    }

    [Fact]
    public void Numbers_are_plain_json_types_without_patterns()
    {
        var limit = Schema("list_notes")["properties"]!["limit"]!;

        Assert.Equal("integer", (string?)limit["type"]);
        Assert.Null(limit["pattern"]);
    }

    [Fact]
    public void Effect_and_description_come_from_attributes()
    {
        Assert.Equal(ToolEffect.Write, _registry.Find("add_note")!.Effect);
        Assert.Equal(ToolEffect.Read, _registry.Find("list_notes")!.Effect);
        Assert.Equal("Add a note.", _registry.Find("add_note")!.Description);
    }

    [Fact]
    public async Task Context_scopes_what_a_tool_can_see()
    {
        var alice = await _registry.InvokeAsync("list_notes", Json("{}"), Alice);
        var bob = await _registry.InvokeAsync("list_notes", Json("""{"limit":5}"""), new ToolContext("bob"));

        Assert.Equal("""["a1","a2"]""", alice.Content);
        Assert.Equal("""["b1"]""", bob.Content);
    }

    [Fact]
    public async Task Async_tools_and_enums_round_trip_in_snake_case()
    {
        var result = await _registry.InvokeAsync("add_note", Json("""{"text":"hi","priority":"very_high"}"""), Alice);

        Assert.False(result.IsError);
        Assert.Equal("""{"owner":"alice","text":"hi","priority":"very_high"}""", result.Content);
    }

    [Fact]
    public async Task ValueTask_tools_are_awaited()
    {
        var result = await _registry.InvokeAsync("count_tags", Json("""{"tags":["a","b","c"]}"""), Alice);

        Assert.Equal("3", result.Content);
    }

    [Theory]
    [InlineData("""{"priority":"low"}""", "Missing required argument 'text'")]
    [InlineData("""{"text":"x","priority":"low","owner":"bob"}""", "Unknown argument 'owner'")]
    [InlineData("""{"text":"x","priority":"urgent"}""", "Invalid input")]
    [InlineData("""{"text":5,"priority":"low"}""", "Invalid input")]
    [InlineData("""[]""", "must be a JSON object")]
    public async Task Bad_arguments_become_tool_errors_the_model_can_fix(string input, string expected)
    {
        var result = await _registry.InvokeAsync("add_note", Json(input), Alice);

        Assert.True(result.IsError);
        Assert.Contains(expected, result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Business_errors_reach_the_model_verbatim()
    {
        var result = await _registry.InvokeAsync("reject", Json("{}"), Alice);

        Assert.True(result.IsError);
        Assert.Contains("read-only on Sundays", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unexpected_exceptions_do_not_leak_internals()
    {
        var result = await _registry.InvokeAsync("explode", Json("{}"), Alice);

        Assert.True(result.IsError);
        Assert.DoesNotContain("hunter2", result.Content, StringComparison.Ordinal);
        Assert.Contains("failed unexpectedly", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_tools_are_errors()
    {
        var result = await _registry.InvokeAsync("drop_tables", Json("{}"), Alice);

        Assert.True(result.IsError);
    }

    [Fact]
    public void Duplicate_tool_names_are_rejected() =>
        Assert.Throws<InvalidOperationException>(() => new ToolRegistry(new NotesTools(), new NotesTools()));

    [Fact]
    public void Tools_must_be_described() =>
        Assert.Throws<InvalidOperationException>(() => new ToolRegistry(new UndocumentedTools()));

    private sealed class UndocumentedTools
    {
        [AgentTool("mystery")]
        public string Mystery() => "?";
    }
}
