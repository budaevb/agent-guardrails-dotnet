using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentGuardrails.Claude;
using AgentGuardrails.Policies;
using AgentGuardrails.Tools;
using Anthropic;

namespace AgentGuardrails.Tests.Framework;

/// <summary>
/// Drives the real agent loop and the real Anthropic SDK against a scripted fake of the Messages API, so the loop's
/// contract is tested deterministically, offline and for free.
/// </summary>
public sealed class ClaudeAgentTests : IDisposable
{
    private static readonly ToolContext Alice = new("alice");
    private static readonly ClaudeAgentOptions Options = new() { SystemPrompt = "You manage notes." };

    private readonly ScriptedMessagesApi _api = new();
    private readonly HttpClient _http;
    private readonly AnthropicClient _client;
    private readonly ToolRegistry _tools = new(new NotesTools());

    public ClaudeAgentTests()
    {
        _http = new HttpClient(_api);
        _client = new AnthropicClient { ApiKey = "test-key", BaseUrl = "http://claude.test", HttpClient = _http, MaxRetries = 0 };
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private ClaudeAgent Agent(IApprovalGate gate, ClaudeAgentOptions? options = null, IAuditSink? audit = null) =>
        new(_client, _tools, Alice, gate, options ?? Options, audit);

    [Fact]
    public async Task Runs_tools_until_the_model_answers_and_speaks_the_protocol_correctly()
    {
        _api.Enqueue(ToolUse("toolu_1", "list_notes", "{}", signature: "sig-1"));
        _api.Enqueue(Text("You have two notes: a1 and a2."));

        var reply = await Agent(FixedApprovalGate.AlwaysApprove).SendAsync("What are my notes?");

        Assert.Equal("You have two notes: a1 and a2.", reply.Text);
        Assert.Equal("list_notes", Assert.Single(reply.ToolCalls).Tool);

        var first = _api.Requests[0];
        Assert.Equal("claude-opus-5-5", (string?)first["model"]);
        Assert.Equal("adaptive", (string?)first["thinking"]?["type"]);
        Assert.Equal("ephemeral", (string?)first["system"]?[0]?["cache_control"]?["type"]);
        Assert.True((bool?)first["tools"]![0]!["strict"]);

        // History is append-only, thinking is echoed with its signature, and the tool_result answers the right id.
        var messages = _api.Requests[1]["messages"]!.AsArray();
        Assert.Equal(3, messages.Count);
        Assert.Equal("sig-1", (string?)messages[1]!["content"]![0]!["signature"]);
        var result = messages[2]!["content"]![0]!;
        Assert.Equal("tool_result", (string?)result["type"]);
        Assert.Equal("toolu_1", (string?)result["tool_use_id"]);
        Assert.Equal("""["a1","a2"]""", (string?)result["content"]);
    }

    [Fact]
    public async Task Parallel_tool_calls_are_answered_in_one_message()
    {
        _api.Enqueue(Response($$$"""[{{{ToolUseBlock("t1", "list_notes", "{}")}}},{{{ToolUseBlock("t2", "count_tags", """{"tags":["x"]}""")}}}]""", "tool_use"));
        _api.Enqueue(Text("Done."));

        await Agent(FixedApprovalGate.AlwaysApprove).SendAsync("Both please.");

        var results = _api.Requests[1]["messages"]!.AsArray()[2]!["content"]!.AsArray();
        Assert.Equal(["t1", "t2"], results.Select(r => (string?)r!["tool_use_id"]));
    }

    [Fact]
    public async Task Write_tools_run_only_after_approval_and_are_audited()
    {
        var audit = new InMemoryAuditSink();
        _api.Enqueue(ToolUse("t1", "add_note", """{"text":"call bob@example.com","priority":"low"}"""));
        _api.Enqueue(Text("Added."));

        var reply = await Agent(FixedApprovalGate.AlwaysApprove, audit: audit).SendAsync("Add a note.");

        Assert.True(reply.ToolCalls[0].Approved);
        Assert.False(reply.ToolCalls[0].IsError);
        var (principal, call) = Assert.Single(audit.Entries);
        Assert.Equal(ToolEffect.Write, call.Effect);
        Assert.Contains("b***@example.com", call.InputJson, StringComparison.Ordinal);
        Assert.DoesNotContain("bob@example.com", call.Result, StringComparison.Ordinal);
        Assert.Equal("alice", principal);
    }

    [Fact]
    public async Task Declined_write_is_reported_to_the_model_and_never_executes()
    {
        _api.Enqueue(ToolUse("t1", "add_note", """{"text":"x","priority":"low"}"""));
        _api.Enqueue(Text("A colleague will review it."));
        var tools = new NotesTools();
        var agent = new ClaudeAgent(_client, new ToolRegistry(tools), Alice, FixedApprovalGate.AlwaysDeny, Options);

        var reply = await agent.SendAsync("Add a note.");

        Assert.False(reply.ToolCalls[0].Approved);
        Assert.Equal(["a1", "a2"], tools.List(Alice));
        var result = _api.Requests[1]["messages"]!.AsArray()[2]!["content"]![0]!;
        Assert.True((bool?)result["is_error"]);
        Assert.Contains("declined", (string?)result["content"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_tools_do_not_ask_for_approval()
    {
        _api.Enqueue(ToolUse("t1", "list_notes", "{}"));
        _api.Enqueue(Text("ok"));

        var reply = await Agent(FixedApprovalGate.AlwaysDeny).SendAsync("List.");

        Assert.True(reply.ToolCalls[0].Approved);
        Assert.False(reply.ToolCalls[0].IsError);
    }

    [Fact]
    public async Task Tool_loop_is_bounded()
    {
        for (var i = 0; i < 3; i++)
        {
            _api.Enqueue(ToolUse($"t{i}", "list_notes", "{}"));
        }

        var reply = await Agent(FixedApprovalGate.AlwaysApprove, Options with { MaxModelCallsPerTurn = 3 }).SendAsync("loop");

        Assert.Equal("max_model_calls", reply.StopReason);
        Assert.Equal(3, _api.Requests.Count);
    }

    [Fact]
    public async Task Refusal_returns_the_configured_handoff()
    {
        _api.Enqueue(Response("[]", "refusal"));

        var reply = await Agent(FixedApprovalGate.AlwaysApprove).SendAsync("...");

        Assert.Equal("refusal", reply.StopReason);
        Assert.Equal(Options.RefusalMessage, reply.Text);
    }

    private static string ToolUseBlock(string id, string name, string input) =>
        $$$"""{"type":"tool_use","id":"{{{id}}}","name":"{{{name}}}","input":{{{input}}},"caller":{"type":"direct"}}""";

    private static string ToolUse(string id, string name, string input, string signature = "sig") =>
        Response($$$"""[{"type":"thinking","thinking":"","signature":"{{{signature}}}"},{{{ToolUseBlock(id, name, input)}}}]""", "tool_use");

    private static string Text(string text) =>
        Response($$$"""[{"type":"text","text":{{{JsonSerializer.Serialize(text)}}},"citations":null}]""", "end_turn");

    private static string Response(string content, string stopReason) => $$$"""
        {"id":"msg_test","type":"message","role":"assistant","model":"claude-opus-5-5","content":{{{content}}},
         "stop_reason":"{{{stopReason}}}","stop_sequence":null,"stop_details":null,"container":null,"context_management":null,
         "usage":{"input_tokens":10,"output_tokens":5,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}
        """;

    private sealed class ScriptedMessagesApi : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new();

        public List<JsonNode> Requests { get; } = [];

        public void Enqueue(string json) => _responses.Enqueue(json);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json"),
            };
        }
    }
}
