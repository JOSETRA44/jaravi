using Jaravi.Core.Models;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// The two waits react differently to a cancelled call, and an orchestrator has to
/// know which is which. run_agent owns the session it started, so cancelling it
/// kills that session (RelayCancellationTests). await_session only watches a
/// session someone else may own: cancelling the wait stops the waiting, not the
/// sub-agent. To stop the work, call kill_agent.
/// </summary>
public class AwaitSessionCancellationTests
{
    [Fact]
    public async Task Cancelling_await_session_leaves_the_session_running()
    {
        var sessions = new RelayCancellationTests.CancellableSessions();
        var snapshot = await sessions.SpawnAsync(new SpawnRequest { ProfileId = "slow", Workdir = Environment.CurrentDirectory });
        var tools = new JaraviTools(sessions, new FakeRegistry(), new FakeLogStore(), new FakeCaller(Environment.CurrentDirectory));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.AwaitSession(snapshot.SessionId, 30, null, cts.Token));

        Assert.False(sessions.WasKilled(snapshot.SessionId), "cancelling await_session killed the sub-agent");
        Assert.Equal(SessionState.Running, sessions.GetSnapshot(snapshot.SessionId).State);
    }
}
