using Lazuli.Diagnostics;
using Lazuli.Diagnostics.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var channel = "main";
if (args.Length != 0)
{
    if (args.Length != 2 || args[0] != "--channel")
    {
        Console.Error.WriteLine("Usage: Lazuli.Diagnostics.Mcp [--channel main]");
        return 2;
    }
    channel = args[1];
}
try { _ = DiagnosticProtocol.PipeName(channel); }
catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(new DiagnosticClient(channel));
builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<DiagnosticTools>();
await builder.Build().RunAsync();
return 0;
