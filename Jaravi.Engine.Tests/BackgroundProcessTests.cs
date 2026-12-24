using System.Text.RegularExpressions;
using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;
using Jaravi.Engine.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jaravi.Engine.Tests;

/// <summary>
/// A sub-agent that starts something in the background and then exits, or is
/// killed, must not keep its session open nor leave that process running.
///
/// The background process inherits the agent's stdout and stderr. Before the
/// fix the engine waited for those pipes to close, so the session stayed open
/// until the background process ended on its own (45 s here, forever for a dev
/// server); a kill could not reach it either, because once its parent exits it
/// is no longer in the agent's process tree. The session then never finished
/// its cleanup and kept its path claims.
/// </summary>
public class BackgroundProcessTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("jaravi-bg-").FullName;
    private readonly List<int> _backgroundPids = [];
    private RingBufferLogStore _logStore = null!;
    private SessionManager _manager = null!;

    public Task InitializeAsync()
    {
        var options = new EngineOptions { AllowedRoots = [_root], WatchdogIntervalMs = 200 };
        _logStore = new RingBufferLogStore(options);
        _manager = new SessionManager(
            new JsonAgentRegistry(
            [
                // Leaves a 45 s child holding the output and exits at once.
                new AgentProfile { Id = "bg-exits", Command = "/bin/sh", CloseStdin = true,
                    Args = ["-c", "echo start; (sleep 45 & echo \"bg $!\"); echo parent-done"] },
                // Same orphan, but the agent itself keeps running until killed.
                new AgentProfile { Id = "bg-killed", Command = "/bin/sh", CloseStdin = true,
                    Args = ["-c", "echo start; (sleep 45 & echo \"bg $!\"); sleep 60"] },
                TestCommands.Echo(),
            ]),
            new PipeProcessFactory(), _logStore, new ChannelEventBus(), options, NullLogger<SessionManager>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        // A failing run must not leave its sleeps behind on the machine.
        foreach (var pid in _backgroundPids)
            try { System.Diagnostics.Process.GetProcessById(pid).Kill(); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [UnixFact]
    public async Task A_background_process_holding_the_output_does_not_keep_the_session_open()
    {
        var s = await _manager.SpawnAsync(Request("bg-exits"));

        var result = await _manager.AwaitSessionAsync(s.SessionId, TimeSpan.FromSeconds(15));
        RememberBackgroundPid(s.SessionId);

        Assert.False(result.TimedOut, "the session stayed open while its background process ran");
        Assert.Equal(SessionState.Completed, result.Snapshot.State);
        Assert.Equal(0, result.Snapshot.ExitCode);
    }

    [LinuxFact]
    public async Task A_background_process_holding_the_output_is_stopped_when_the_session_ends()
    {
        var s = await _manager.SpawnAsync(Request("bg-exits"));
        await _manager.AwaitSessionAsync(s.SessionId, TimeSpan.FromSeconds(15));
        var pid = RememberBackgroundPid(s.SessionId);

        Assert.True(await GoneWithinAsync(pid, TimeSpan.FromSeconds(10)), $"background process {pid} is still running");
        Assert.Contains(Log(s.SessionId), l => l.Contains("background process") && l.Contains(pid.ToString()));
    }

    [MacOSFact]
    public async Task On_macos_a_background_process_it_cannot_find_is_reported_as_possibly_still_running()
    {
        // The honest limit: only /proc lets Jaravi find a process the agent left
        // behind, so on a Mac the session ends but the process may live on. What
        // must hold is that the log says so, instead of claiming it was stopped
        // or saying nothing, which would leave the caller believing the machine
        // is clean.
        var s = await _manager.SpawnAsync(Request("bg-exits"));
        var result = await _manager.AwaitSessionAsync(s.SessionId, TimeSpan.FromSeconds(15));
        RememberBackgroundPid(s.SessionId);

        Assert.Equal(SessionState.Completed, result.Snapshot.State);
        var log = Log(s.SessionId);
        Assert.Contains(log, l => l.Contains("may") && l.Contains("still be running"));
        Assert.DoesNotContain(log, l => l.Contains("stopped it so the session can end") || l.Contains("also stopped"));
    }

    [LinuxFact]
    public async Task A_timeout_kill_also_stops_what_the_agent_orphaned_and_frees_its_claims()
    {
        var s = await _manager.SpawnAsync(Request("bg-killed", timeoutSec: 2) with { Claims = ["src/**"] });

        var result = await _manager.AwaitSessionAsync(s.SessionId, TimeSpan.FromSeconds(20));
        Assert.Equal(SessionState.Killed, result.Snapshot.State);
        var pid = RememberBackgroundPid(s.SessionId);

        // The claim is released once the session has finished its cleanup; a
        // session that never finishes it holds "src/**" until the orphan exits.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        var freed = false;
        while (!freed && DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                await _manager.SpawnAsync(Request("echo") with { Claims = ["src/**"] });
                freed = true;
            }
            catch (ClaimConflictException)
            {
                await Task.Delay(200);
            }
        }
        Assert.True(freed, "the killed session still holds its claim on src/**");

        Assert.True(await GoneWithinAsync(pid, TimeSpan.FromSeconds(10)), $"orphaned process {pid} survived the kill");
    }

    private SpawnRequest Request(string profile, int timeoutSec = 60) =>
        new() { ProfileId = profile, Task = "x", Workdir = _root, TimeoutSec = timeoutSec };

    private List<string> Log(string sessionId) =>
        _logStore.Read(sessionId, new LogQuery { MaxLines = 100 }).Select(e => e.Text).ToList();

    private int RememberBackgroundPid(string sessionId)
    {
        var line = Log(sessionId).First(l => l.StartsWith("bg "));
        var pid = int.Parse(Regex.Match(line, @"\d+").Value);
        _backgroundPids.Add(pid);
        return pid;
    }

    /// <summary>Gone means no /proc entry, or a zombie waiting for its reaper.</summary>
    private static async Task<bool> GoneWithinAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!Alive(pid)) return true;
            await Task.Delay(100);
        }
        return !Alive(pid);

        static bool Alive(int pid)
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                return stat[(stat.LastIndexOf(')') + 2)] != 'Z';
            }
            catch (IOException) { return false; }
        }
    }
}
