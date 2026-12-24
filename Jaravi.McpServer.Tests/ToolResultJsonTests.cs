using System.IO.Pipelines;
using System.Text.Json;
using Jaravi.Core.Abstractions;
using Jaravi.McpServer.Hub;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// What a tool result looks like on the wire, end to end through the SDK.
///
/// The MCP SDK serializes whatever a tool returns. Its preview defaults left null
/// properties out; the stable 2.x defaults write them, so the upgrade alone turned
/// every list_sessions entry of a running session into one carrying
/// "exitCode":null and "queuedBehind":null — tokens the boss agent pays for and
/// learns nothing from. Asserting on our own method would not catch that: only a
/// real call through the SDK's serializer shows it, so this test runs a server and
/// a client of the SDK against each other over in-memory pipes.
/// </summary>
public class ToolResultJsonTests
{
    [Fact]
    public async Task Null_fields_are_left_out_of_a_tool_result()
    {
        // A running session: no exit code yet and not queued behind anything.
        var sessions = new FakeSessions().Add(FakeSessions.Snapshot("s-1"));

        var services = new ServiceCollection();
        services.AddSingleton<ISessionManager>(sessions);
        services.AddSingleton<IAgentRegistry>(new FakeRegistry());
        services.AddSingleton<ILogStore>(new FakeLogStore());
        services.AddSingleton<ICallerContext>(new FakeCaller(Environment.CurrentDirectory));
        services.AddMcpServer().WithTools<JaraviTools>(McpToolJson.Options);
        await using var provider = services.BuildServiceProvider();

        var toServer = new Pipe();
        var toClient = new Pipe();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var server = ModelContextProtocol.Server.McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), options, null, provider);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = server.RunAsync(stop.Token);

        await using (var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: stop.Token))
        {
            var result = await client.CallToolAsync("list_sessions", new Dictionary<string, object?>(), cancellationToken: stop.Token);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

            var session = Assert.Single(JsonDocument.Parse(text).RootElement.EnumerateArray());
            Assert.Equal("s-1", session.GetProperty("sessionId").GetString());
            Assert.False(session.TryGetProperty("exitCode", out _), $"null exitCode was written: {text}");
            Assert.False(session.TryGetProperty("queuedBehind", out _), $"null queuedBehind was written: {text}");
        }

        await stop.CancelAsync();
        try { await serving; } catch (OperationCanceledException) { }
    }
}
