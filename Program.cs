using BrowserConsoleMcp.Cdp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// All diagnostic logging must go to stderr: stdout is the MCP stdio transport.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// CDP HTTP endpoint: default to Chrome's standard remote-debugging port.
// Override with the BROWSER_CDP_ENDPOINT env var or a single CLI arg.
var endpoint =
    Environment.GetEnvironmentVariable("BROWSER_CDP_ENDPOINT")
    ?? (args.Length > 0 && args[0].StartsWith("http", StringComparison.OrdinalIgnoreCase) ? args[0] : null)
    ?? "http://127.0.0.1:9222";

// Auto-discovery is on unless explicitly disabled, so the server finds the random
// remote-debugging port that Visual Studio assigns each run without configuration.
var autoDiscover = !string.Equals(
    Environment.GetEnvironmentVariable("BROWSER_CDP_AUTODISCOVER"), "0", StringComparison.Ordinal);

builder.Services.AddSingleton(new BrowserSession(endpoint, autoDiscover));

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
