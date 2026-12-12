using System.Diagnostics;
using Jaravi.Core.Models;
using Jaravi.Engine.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jaravi.Engine.Tests;

/// <summary>
/// A cancelled wait is a cancellation, not a timeout.
///
/// AwaitSessionAsync raced the state change against Task.Delay(remaining, ct).
/// When ct fired, the delay completed as cancelled, WhenAny returned it without
/// throwing, and the wait reported TimedOut. Every caller then took its "still
/// running" path: the CLI exited 4 ("still running") after Ctrl+C, and run_agent's
/// cleanup for a cancelled MCP call — kill the sub-agent — never ran.
/// </summary>
public class AwaitCancellationTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("jaravi-tests-").FullName;
    private SessionManager _manager = null!;

    public Task InitializeAsync()
    {
        var options = new EngineOptions { AllowedRoots = [_root], WatchdogIntervalMs = 200 };
        _manager = new SessionManager(
            new JsonAgentRegistry([TestCommands.Sleep(60)]),
            new PipeProcessFactory(),
            new RingBufferLogStore(options),
            new ChannelEventBus(),
            options,
            NullLogger<SessionManager>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Cancelling_the_wait_throws_instead_of_reporting_a_timeout()
    {
        var spawned = await _manager.SpawnAsync(new SpawnRequest { ProfileId = "sleep", Task = "x", Workdir = _root });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _manager.AwaitSessionAsync(spawned.SessionId, TimeSpan.FromSeconds(30), cts.Token));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task An_already_cancelled_token_does_not_report_a_timeout_either()
    {
        // The shape the MCP tool's sliced wait hit: it called again with a token
        // that was already cancelled, got "timed out" instantly, and looped.
        var spawned = await _manager.SpawnAsync(new SpawnRequest { ProfileId = "sleep", Task = "x", Workdir = _root });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _manager.AwaitSessionAsync(spawned.SessionId, TimeSpan.FromSeconds(30), new CancellationToken(canceled: true)));
    }
}
