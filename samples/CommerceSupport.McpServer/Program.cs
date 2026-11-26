using AgentGuardrails.Mcp;
using AgentGuardrails.Tools;
using CommerceSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// The sample's tools over MCP (stdio) for Claude Code, Claude Desktop and other MCP clients.
// stdout carries the protocol, so logs go to stderr. The customer this server acts for is fixed by whoever starts it
// (COMMERCE_CUSTOMER), never by tool arguments - the same guarantee the in-process agent gives.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var app = new CommerceSupportApp();
var customer = builder.Configuration["COMMERCE_CUSTOMER"] ?? "maria@example.com";

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithGuardedTools(app.Tools, _ => new ToolContext(customer));

await builder.Build().RunAsync();
