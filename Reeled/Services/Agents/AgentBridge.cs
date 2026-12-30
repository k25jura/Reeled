using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Reeled.Services.Agents;

/// <summary>One call from the bridge to the app and its answer: a line of JSON each way over the pipe.</summary>
internal sealed record AgentCall(string Tool, JsonElement Arguments, string? Client);
internal sealed record AgentReply(bool Ok, string Text);

/// <summary>
/// "Reeled.exe --mcp": the process an agent's program starts and speaks MCP to over standard input and output.
/// It only knows the list of tools; every call goes to the running app, which checks the permissions and does
/// the work. It runs without the app too, so agents see the tools and get a clear answer instead of a failure.
/// </summary>
internal static class AgentBridge
{
    public const string Argument = "--mcp";

    private const string NotReachable =
        "Reeled can't be reached. Ask the user to open Reeled and to check that \"Allow AI agents to use Reeled\" is on in its settings, under AI agents.";

    public static async Task RunAsync()
    {
        var tools = AgentCatalog.Tools.Select(tool => new Tool
        {
            Name = tool.Name,
            Title = tool.Title,
            Description = tool.Description,
            InputSchema = JsonSerializer.Deserialize<JsonElement>(tool.InputSchema),
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = tool.ReadOnly,
                DestructiveHint = tool.Destructive,
                OpenWorldHint = tool.OpenWorld
            }
        }).ToList();

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = "reeled",
                Title = "Reeled",
                Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0"
            },
            ServerInstructions = AgentCatalog.Instructions,
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() }
        };
        options.Handlers.ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = tools });
        options.Handlers.CallToolHandler = CallAsync;

        await using var transport = new StdioServerTransport(options);
        await using var server = McpServer.Create(transport, options);
        await server.RunAsync();
    }

    private static async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> context, CancellationToken token)
    {
        var request = context.Params ?? throw new McpException("The call has no parameters.");
        if (AgentCatalog.Find(request.Name) == null) throw new McpException($"Unknown tool: {request.Name}");

        // A confirmation or an upload can take minutes; progress keeps the agent's program from giving up
        using var finished = CancellationTokenSource.CreateLinkedTokenSource(token);
        var heartbeat = request.ProgressToken is { } progress ? BeatAsync(context.Server, progress, finished.Token) : Task.CompletedTask;
        try
        {
            var call = new AgentCall(request.Name, JsonSerializer.SerializeToElement(request.Arguments), context.Server.ClientInfo?.Name);
            var reply = await SendAsync(call, token);
            return new CallToolResult { Content = [new TextContentBlock { Text = reply.Text }], IsError = !reply.Ok };
        }
        finally
        {
            finished.Cancel();
            await heartbeat;
        }
    }

    private static async Task BeatAsync(McpServer server, ProgressToken progress, CancellationToken token)
    {
        try
        {
            for (int i = 1; ; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(8), token);
                await server.NotifyProgressAsync(progress, new ProgressNotificationValue { Progress = i }, cancellationToken: token);
            }
        }
        catch (Exception) { } // finished, or the agent's program is gone
    }

    private static async Task<AgentReply> SendAsync(AgentCall call, CancellationToken token)
    {
        try
        {
            // Closing the pipe is also how a cancelled call reaches the app
            await using var pipe = new NamedPipeClientStream(".", SingleInstanceService.AgentPipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000, token);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(call) + "\n"), token);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            string? line = await reader.ReadLineAsync(token);
            return line == null ? new(false, "Reeled closed or agents were turned off before the call finished.")
                : JsonSerializer.Deserialize<AgentReply>(line) ?? new(false, "Reeled sent an empty answer.");
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return new(false, NotReachable);
        }
    }
}
