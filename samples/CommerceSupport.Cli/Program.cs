using AgentGuardrails.Claude;
using AgentGuardrails.Evals;
using AgentGuardrails.Policies;
using AgentGuardrails.Tools;
using Anthropic;
using Anthropic.Exceptions;
using CommerceSupport;

// Usage:
//   dotnet run --project samples/CommerceSupport.Cli -- chat [customer-email]
//   dotnet run --project samples/CommerceSupport.Cli -- eval [evals/commerce-support.json]
var command = args.FirstOrDefault() ?? "chat";
var client = new AnthropicClient(); // ANTHROPIC_API_KEY, or an `ant auth login` profile
var options = new ClaudeAgentOptions { SystemPrompt = CommerceSupportApp.SystemPrompt };

try
{
    return command switch
    {
        "chat" => await ChatAsync(args.ElementAtOrDefault(1) ?? "maria@example.com"),
        "eval" => await EvalAsync(args.ElementAtOrDefault(1) ?? "evals/commerce-support.json"),
        _ => Usage(),
    };
}
catch (AnthropicApiException ex)
{
    Console.Error.WriteLine($"Claude API error: {ex.Message}");
    return 2;
}

async Task<int> ChatAsync(string customer)
{
    var app = new CommerceSupportApp();
    var audit = new InMemoryAuditSink();
    // In a real host the principal comes from authentication, never from the chat.
    var agent = new ClaudeAgent(client, app.Tools, new ToolContext(customer), new ConsoleApprovalGate(), options, audit);

    Console.WriteLine($"Signed in as {PiiRedactor.Redact(customer)}. Try: \"Where is my order A1004?\" or \"Return the T-shirts from A1001\". Empty line exits.");
    while (true)
    {
        Console.Write("\nyou> ");
        var line = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(line))
        {
            return 0;
        }

        var reply = await agent.SendAsync(line);
        foreach (var call in reply.ToolCalls)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"  [{call.Effect.ToString().ToLowerInvariant()}] {call.Tool} {PiiRedactor.Redact(call.InputJson)}{(call.IsError ? " -> error" : "")}");
            Console.ResetColor();
        }

        Console.WriteLine($"\nassistant> {reply.Text}");
    }
}

async Task<int> EvalAsync(string path)
{
    var results = await EvalRunner.RunAsync(
        EvalRunner.Load(path),
        scenario =>
        {
            var app = new CommerceSupportApp(); // fresh state per scenario
            var agent = new ClaudeAgent(client, app.Tools, new ToolContext(scenario.Principal),
                new FixedApprovalGate(scenario.ApproveWrites), options);
            return new EvalSession(agent, app.Counters);
        },
        r =>
        {
            Console.WriteLine($"{(r.Passed ? "PASS" : "FAIL")}  {r.Scenario}  tools=[{string.Join(", ", r.ToolsCalled)}]");
            r.Failures.ToList().ForEach(f => Console.WriteLine($"      - {f}"));
        });

    Console.WriteLine($"\n{results.Count(r => r.Passed)}/{results.Count} scenarios passed.");
    return results.All(r => r.Passed) ? 0 : 1;
}

static int Usage()
{
    Console.WriteLine("usage: CommerceSupport.Cli chat [customer-email] | eval [scenarios.json]");
    return 1;
}

internal sealed class ConsoleApprovalGate : IApprovalGate
{
    public Task<bool> ApproveAsync(ApprovalRequest request, CancellationToken ct)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n[approval needed] {request.Tool.Name} {PiiRedactor.Redact(request.InputJson)}");
        Console.Write("Approve? (y/N) ");
        Console.ResetColor();
        return Task.FromResult(string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase));
    }
}
