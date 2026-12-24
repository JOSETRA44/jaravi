using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;
using Jaravi.McpServer.Hub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// Cancelling a call on the default path: client → stdio relay → hub.
///
/// The hub serves MCP over the SDK's Streamable HTTP transport in stateless mode
/// (no Mcp-Session-Id), so every POST is its own world. The relay used to forward
/// the client's notifications/cancelled as one more POST: the hub answered 202 and
/// the call it named, a different request, never heard of it. Measured on
/// 2026-12-24 against a real hub: the sub-agent was still Running 10 s later.
/// Closing the call's own HTTP request is what reaches the handler's token.
///
/// These tests run the real relay against the SDK's real HTTP transport and the
/// real tools, with an engine that honours cancellation the way the real one does.
/// The hub is hosted in memory (TestServer, no sockets) and, for the main case,
/// also on real Kestrel over loopback with the relay's production HttpClient — the
/// variant that proves the abort travels over TCP. That one needs local TCP, which
/// the sandboxed dev VM denies to .NET processes; CI runs it on every platform.
/// </summary>
public class RelayCancellationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_a_call_through_the_relay_kills_its_session_and_nothing_else(bool overTcp)
    {
        await using var rig = await RelayRig.StartAsync(overTcp);
        await rig.InitializeAsync();

        await rig.SendAsync(RunAgent(10, "slow-a", maxWaitSec: 60));
        await rig.SendAsync(RunAgent(11, "slow-b", maxWaitSec: 6));
        await rig.WaitForAsync(m => IsProgressFor(m, "p10"), "first progress of the call to cancel");
        await rig.WaitForAsync(m => IsProgressFor(m, "p11"), "first progress of the concurrent call");
        var cancelled = rig.Sessions.SessionOf("slow-a");
        var bystander = rig.Sessions.SessionOf("slow-b");

        await rig.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled",
            ["params"] = new JsonObject { ["requestId"] = 10, ["reason"] = "test" },
        });

        // The cancelled call's session is killed, promptly, by run_agent itself.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var killed = await rig.Sessions.KilledAsync(cancelled, TimeSpan.FromSeconds(10));
        Assert.True(killed, "the cancelled run_agent's session was never killed");
        output.WriteLine($"session killed {clock.ElapsedMilliseconds} ms after notifications/cancelled");

        // The concurrent call is untouched: it keeps reporting progress and ends normally.
        var other = await rig.WaitForAsync(m => m["id"]?.GetValue<int>() == 11, "result of the concurrent call", 20);
        Assert.Null(other["error"]);
        Assert.False(other["result"]!["isError"]?.GetValue<bool>() ?? false, other.ToJsonString());
        Assert.Contains("\"timedOut\":true", other["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.False(rig.Sessions.WasKilled(bystander), "cancelling one call killed another session");

        // No reply of any kind for the cancelled request, as the MCP spec requires.
        await Task.Delay(500);
        Assert.DoesNotContain(rig.Received, m => m["id"]?.GetValue<int>() == 10);

        // The relay itself is still serving, and shuts down cleanly when stdin closes.
        await rig.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 12, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "list_sessions", ["arguments"] = new JsonObject() },
        });
        var list = await rig.WaitForAsync(m => m["id"]?.GetValue<int>() == 12, "list_sessions after the cancel");
        Assert.Contains("\"state\":\"Killed\"", list["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(0, await rig.StopAsync());
    }

    [Fact]
    public async Task Cancelling_a_request_that_already_finished_changes_nothing()
    {
        await using var rig = await RelayRig.StartAsync();
        await rig.InitializeAsync();

        await rig.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 20, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "list_agents", ["arguments"] = new JsonObject() },
        });
        await rig.WaitForAsync(m => m["id"]?.GetValue<int>() == 20, "list_agents");

        // Late or unknown cancellations are normal (the reply and the cancel cross).
        await rig.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled",
            ["params"] = new JsonObject { ["requestId"] = 20 },
        });
        await rig.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled",
            ["params"] = new JsonObject { ["requestId"] = "never-sent" },
        });

        await rig.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 21, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "list_agents", ["arguments"] = new JsonObject() },
        });
        var again = await rig.WaitForAsync(m => m["id"]?.GetValue<int>() == 21, "list_agents after stray cancels");
        Assert.Null(again["error"]);
        Assert.Equal(0, await rig.StopAsync());
    }

    private static JsonObject RunAgent(int id, string agent, int maxWaitSec) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call",
        ["params"] = new JsonObject
        {
            ["name"] = "run_agent",
            ["arguments"] = new JsonObject { ["agent"] = agent, ["task"] = "wait", ["maxWaitSec"] = maxWaitSec },
            ["_meta"] = new JsonObject { ["progressToken"] = $"p{id}" },
        },
    };

    private static bool IsProgressFor(JsonNode m, string token) =>
        m["method"]?.GetValue<string>() == "notifications/progress" && m["params"]?["progressToken"]?.GetValue<string>() == token;

    /// <summary>The relay wired to an in-memory hub, with the client's stdin and stdout as pipes.</summary>
    private sealed class RelayRig : IAsyncDisposable
    {
        private readonly WebApplication _hub;
        private readonly Pipe _stdin = new();
        private readonly Pipe _stdout = new();
        private readonly Task<int> _relay;
        private readonly Task _reader;
        private readonly ConcurrentQueue<JsonNode> _received = new();

        public CancellableSessions Sessions { get; }
        public IReadOnlyCollection<JsonNode> Received => _received;

        private RelayRig(WebApplication hub, CancellableSessions sessions, bool overTcp)
        {
            _hub = hub;
            Sessions = sessions;
            var info = new HubInfo(0, overTcp ? BoundUrl(hub) : "http://localhost", "test-token", "test", DateTimeOffset.UtcNow);
            var relay = new McpRelay(
                info,
                overTcp ? HubLauncher.CreateClient(info, Timeout.InfiniteTimeSpan) : hub.GetTestClient(),
                new StreamReader(_stdin.Reader.AsStream(), new UTF8Encoding(false)),
                _stdout.Writer.AsStream(),
                // Never start a real hub from a test: an unreachable test hub is a failure to report.
                _ => throw new InvalidOperationException("test hub unreachable; no restart in tests"));
            _relay = relay.RunAsync(CancellationToken.None);
            _reader = Task.Run(async () =>
            {
                using var reader = new StreamReader(_stdout.Reader.AsStream(), Encoding.UTF8);
                while (await reader.ReadLineAsync() is { } line)
                    if (JsonNode.Parse(line) is { } node) _received.Enqueue(node);
            });
        }

        public static async Task<RelayRig> StartAsync(bool overTcp = false)
        {
            var sessions = new CancellableSessions();
            var builder = WebApplication.CreateBuilder();
            if (overTcp) builder.WebHost.UseUrls("http://127.0.0.1:0");
            else builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<ISessionManager>(sessions);
            builder.Services.AddSingleton<IAgentRegistry>(new FakeRegistry());
            builder.Services.AddSingleton<ILogStore>(new FakeLogStore());
            builder.Services.AddSingleton<ICallerContext>(new FakeCaller(Environment.CurrentDirectory));
            // Same transport registration as the hub in Program.cs (stateless by default).
            builder.Services.AddMcpServer().WithHttpTransport().WithTools<JaraviTools>(McpToolJson.Options);
            var app = builder.Build();
            app.MapMcp("/mcp");
            await app.StartAsync();
            return new RelayRig(app, sessions, overTcp);
        }

        public async Task InitializeAsync()
        {
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "relay-test", ["version"] = "1.0" },
                },
            });
            await WaitForAsync(m => m["id"]?.GetValue<int>() == 1, "initialize");
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        }

        public async Task SendAsync(JsonObject message)
        {
            await _stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"));
            await _stdin.Writer.FlushAsync();
        }

        public async Task<JsonNode> WaitForAsync(Func<JsonNode, bool> match, string what, int seconds = 10)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                if (_received.FirstOrDefault(m => Safe(match, m)) is { } hit) return hit;
                await Task.Delay(50);
            }
            throw new TimeoutException($"no {what} within {seconds}s; received: "
                + string.Join(" | ", _received.Select(m => m.ToJsonString()[..Math.Min(160, m.ToJsonString().Length)])));
        }

        public async Task<int> StopAsync()
        {
            await _stdin.Writer.CompleteAsync();
            return await _relay.WaitAsync(TimeSpan.FromSeconds(15));
        }

        public async ValueTask DisposeAsync()
        {
            await _stdin.Writer.CompleteAsync();
            try { await _relay.WaitAsync(TimeSpan.FromSeconds(15)); } catch { /* reported by the test */ }
            await _stdout.Writer.CompleteAsync();
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            foreach (var id in Sessions.Running()) await Sessions.KillAsync(id);
            await _hub.StopAsync();
            await _hub.DisposeAsync();
        }

        private static string BoundUrl(WebApplication app) =>
            app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First();

        private static bool Safe(Func<JsonNode, bool> match, JsonNode m)
        {
            try { return match(m); } catch (InvalidOperationException) { return false; }
        }
    }

    /// <summary>
    /// An engine whose sessions run until killed, and whose waits honour the
    /// caller's token by throwing, as SessionManager.AwaitSessionAsync does.
    /// </summary>
    internal sealed class CancellableSessions : ISessionManager
    {
        private readonly ConcurrentDictionary<string, SessionSnapshot> _sessions = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _killed = new();
        private int _next;

        public string SessionOf(string profileId) => _sessions.Values.Single(s => s.ProfileId == profileId).SessionId;
        public bool WasKilled(string id) => _killed[id].Task.IsCompleted;
        public IEnumerable<string> Running() => _sessions.Values.Where(s => s.State == SessionState.Running).Select(s => s.SessionId).ToArray();

        public async Task<bool> KilledAsync(string id, TimeSpan within)
        {
            try { await _killed[id].Task.WaitAsync(within); return true; }
            catch (TimeoutException) { return false; }
        }

        public Task<SessionSnapshot> SpawnAsync(SpawnRequest request, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref _next);
            var s = new SessionSnapshot
            {
                SessionId = $"s{n}", ProfileId = request.ProfileId, State = SessionState.Running,
                Workdir = request.Workdir, Pid = 4000 + n, CreatedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow,
            };
            _killed[s.SessionId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessions[s.SessionId] = s;
            return Task.FromResult(s);
        }

        public async Task<AwaitResult> AwaitSessionAsync(string sessionId, TimeSpan timeout, CancellationToken ct = default)
        {
            var s = GetSnapshot(sessionId);
            if (s.State != SessionState.Running) return new AwaitResult(s, false);
            var winner = await Task.WhenAny(_killed[sessionId].Task, Task.Delay(timeout, ct));
            ct.ThrowIfCancellationRequested();
            return new AwaitResult(GetSnapshot(sessionId), winner != _killed[sessionId].Task);
        }

        public Task<SessionSnapshot> KillAsync(string sessionId, string? reason = null, CancellationToken ct = default)
        {
            var s = _sessions[sessionId] = GetSnapshot(sessionId) with { State = SessionState.Killed, ExitCode = 137 };
            _killed[sessionId].TrySetResult();
            return Task.FromResult(s);
        }

        public SessionSnapshot GetSnapshot(string sessionId) =>
            _sessions.TryGetValue(sessionId, out var s) ? s : throw new SessionNotFoundException(sessionId);

        public IReadOnlyList<SessionSnapshot> ListSnapshots() => _sessions.Values.ToArray();

        public SessionSummary GetSummary(string sessionId)
        {
            var s = GetSnapshot(sessionId);
            return new SessionSummary { SessionId = s.SessionId, ProfileId = s.ProfileId, State = s.State, ExitCode = s.ExitCode };
        }

        public Task SendInputAsync(string sessionId, string? text, IReadOnlyList<string>? keys = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TurnDelivery> DeliverTurnAsync(string sessionId, string text, bool urgent = false, Action? onSent = null, CancellationToken ct = default) =>
            Task.FromResult(TurnDelivery.NotLive);
    }
}
