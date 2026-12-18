using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// Engine:DefaultTimeoutSeconds is the deadline of a session whose caller does
/// not set one. It was documented but read by nothing: the MCP tools and the CLI
/// each hardcoded 1800 and sent it with every spawn, so the setting could never
/// win.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public class DefaultTimeoutTests
{
    [Fact]
    public async Task Run_without_timeout_uses_the_configured_default()
    {
        var (exit, state, tail) = await SleeperRun.RunAsync(
            new Dictionary<string, string> { ["Engine__DefaultTimeoutSeconds"] = "1" }, "--wait", "15");

        Assert.Equal("Killed", state);
        Assert.Contains(tail, l => l.Contains("hard timeout after 1s"));
        Assert.Equal(Jaravi.McpServer.Cli.CliRunner.ExitCode.SubAgentFailed, exit);
    }

    [Fact]
    public async Task An_explicit_timeout_still_beats_the_configured_default()
    {
        var (_, state, tail) = await SleeperRun.RunAsync(
            new Dictionary<string, string> { ["Engine__DefaultTimeoutSeconds"] = "600" }, "--timeout", "1", "--wait", "15");

        Assert.Equal("Killed", state);
        Assert.Contains(tail, l => l.Contains("hard timeout after 1s"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_spawning_tools_leave_the_deadline_to_the_engine_when_the_caller_omits_it(bool run)
    {
        var sessions = new CapturingSessions();
        var tools = new JaraviTools(sessions, new FakeRegistry(FakeRegistry.Profile("codex")), new FakeLogStore(),
            new FakeCaller(Environment.CurrentDirectory));

        if (run) await tools.RunAgent(agent: "codex", task: "x", maxWaitSec: 0);
        else await tools.SpawnAgent(agent: "codex", task: "x");

        // 0 means "the engine's Engine:DefaultTimeoutSeconds"; 1800 here overrode it.
        Assert.Equal(0, sessions.Spawned!.TimeoutSec);
    }

    /// <summary>Records the spawn request; the session it returns is already finished.</summary>
    private sealed class CapturingSessions : ISessionManager
    {
        private readonly FakeSessions _inner = new();
        public SpawnRequest? Spawned { get; private set; }

        public Task<SessionSnapshot> SpawnAsync(SpawnRequest request, CancellationToken ct = default)
        {
            Spawned = request;
            var snapshot = FakeSessions.Snapshot("s1", SessionState.Completed);
            _inner.Add(snapshot);
            return Task.FromResult(snapshot);
        }

        public SessionSnapshot GetSnapshot(string sessionId) => _inner.GetSnapshot(sessionId);
        public IReadOnlyList<SessionSnapshot> ListSnapshots() => _inner.ListSnapshots();
        public SessionSummary GetSummary(string sessionId) => _inner.GetSummary(sessionId);
        public Task SendInputAsync(string sessionId, string? text, IReadOnlyList<string>? keys = null, CancellationToken ct = default) =>
            _inner.SendInputAsync(sessionId, text, keys, ct);
        public Task<AwaitResult> AwaitSessionAsync(string sessionId, TimeSpan timeout, CancellationToken ct = default) =>
            _inner.AwaitSessionAsync(sessionId, timeout, ct);
        public Task<SessionSnapshot> KillAsync(string sessionId, string? reason = null, CancellationToken ct = default) =>
            _inner.KillAsync(sessionId, reason, ct);
        public Task<TurnDelivery> DeliverTurnAsync(string sessionId, string text, bool urgent = false, Action? onSent = null, CancellationToken ct = default) =>
            _inner.DeliverTurnAsync(sessionId, text, urgent, onSent, ct);
    }
}
