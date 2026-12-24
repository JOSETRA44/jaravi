using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;
using Jaravi.Engine.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jaravi.Engine.Tests;

/// <summary>End-to-end engine tests against real child processes (cmd.exe on Windows, sh elsewhere).</summary>
public class SessionManagerTests : IAsyncLifetime
{
    private static readonly TimeSpan AwaitTimeout = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("jaravi-tests-").FullName;
    private EngineOptions _options = null!;
    private RingBufferLogStore _logStore = null!;
    private ChannelEventBus _bus = null!;
    private SessionManager _manager = null!;

    public Task InitializeAsync()
    {
        _options = new EngineOptions
        {
            AllowedRoots = [_root],
            LogBufferCapacity = 100,
            MaxReadLines = 50,
            WatchdogIntervalMs = 200,
        };
        _logStore = new RingBufferLogStore(_options);
        _bus = new ChannelEventBus();
        _manager = new SessionManager(
            new JsonAgentRegistry(Profiles()),
            new PipeProcessFactory(),
            _logStore,
            _bus,
            _options,
            NullLogger<SessionManager>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static List<AgentProfile> Profiles() =>
    [
        TestCommands.Echo(),
        TestCommands.Fail(),
        TestCommands.Sleep(60),
        TestCommands.Flood(500),
        // sort reads stdin until EOF — mirrors one-shot AI CLIs (opencode run, claude -p)
        TestCommands.StdinReader(),
    ];

    private SpawnRequest Request(string profile, string task = "hello", int timeoutSec = 60) =>
        new() { ProfileId = profile, Task = task, Workdir = _root, TimeoutSec = timeoutSec };

    [Fact]
    public async Task Spawn_await_summary_happy_path()
    {
        var snapshot = await _manager.SpawnAsync(Request("echo", task: "hola-jaravi"));
        // Spawn reports the state at the moment it returns. The process was
        // started (it has a pid and was neither queued nor rejected), but an echo
        // under /bin/sh can already have exited by then, so Completed is as
        // correct as Running; demanding Running made the test a race.
        Assert.True(snapshot.State is SessionState.Running or SessionState.Completed,
            $"expected a started session, got {snapshot.State}");
        Assert.NotNull(snapshot.Pid);

        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);
        Assert.False(result.TimedOut);
        Assert.Equal(SessionState.Completed, result.Snapshot.State);
        Assert.Equal(0, result.Snapshot.ExitCode);

        var summary = _manager.GetSummary(snapshot.SessionId);
        Assert.Equal(SessionState.Completed, summary.State);
        Assert.Contains(summary.TailLines, l => l.Contains("hola-jaravi"));
    }

    [WindowsFact] // the truncation it guards against is a cmd.exe rule
    public async Task A_multiline_task_on_a_cmd_profile_is_flagged_rather_than_silently_truncated()
    {
        // cmd.exe stops reading its command line at the first newline, so the run
        // produces short output and still exits 0 — success, to every caller. It
        // bites hardest where it is least expected: chaining injects a multi-line
        // excerpt, so the feature looks inert instead of broken.
        var snapshot = await _manager.SpawnAsync(Request("echo", task: "primera linea\nsegunda linea"));
        await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);

        var lines = _logStore.Read(snapshot.SessionId, new LogQuery { MaxLines = 50 })
            .Select(e => e.Text).ToList();

        Assert.Contains(lines, l => l.Contains("WARNING") && l.Contains("newline"));
    }

    [Fact]
    public async Task A_single_line_task_produces_no_truncation_warning()
    {
        // The warning has to stay rare, or it becomes noise nobody reads.
        var snapshot = await _manager.SpawnAsync(Request("echo", task: "una sola linea"));
        await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);

        var lines = _logStore.Read(snapshot.SessionId, new LogQuery { MaxLines = 50 })
            .Select(e => e.Text).ToList();

        Assert.DoesNotContain(lines, l => l.Contains("WARNING"));
    }

    [Fact]
    public async Task Nonzero_exit_code_marks_session_failed()
    {
        var snapshot = await _manager.SpawnAsync(Request("fail"));
        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);
        Assert.Equal(SessionState.Failed, result.Snapshot.State);
        Assert.Equal(3, result.Snapshot.ExitCode);
    }

    [Fact]
    public async Task Scope_gate_rejects_workdir_outside_allowed_roots()
    {
        // An existing directory that is not under the allowed root, on any OS.
        var outside = Path.GetDirectoryName(_root)!;
        var request = new SpawnRequest { ProfileId = "echo", Task = "x", Workdir = outside };
        await Assert.ThrowsAsync<ScopeGateException>(() => _manager.SpawnAsync(request));
    }

    [Fact]
    public async Task Unknown_profile_is_rejected()
    {
        await Assert.ThrowsAsync<ProfileNotFoundException>(
            () => _manager.SpawnAsync(Request("does-not-exist")));
    }

    [Fact]
    public async Task Kill_terminates_the_session()
    {
        var snapshot = await _manager.SpawnAsync(Request("sleep"));
        var killed = await _manager.KillAsync(snapshot.SessionId, "test cleanup");
        Assert.Equal(SessionState.Killed, killed.State);

        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);
        Assert.Equal(SessionState.Killed, result.Snapshot.State);
    }

    [Fact]
    public async Task Hard_timeout_kills_the_process_tree()
    {
        var snapshot = await _manager.SpawnAsync(Request("sleep", timeoutSec: 1));
        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);
        Assert.Equal(SessionState.Killed, result.Snapshot.State);
    }

    [Fact]
    public async Task A_spawn_without_a_deadline_gets_the_configured_default()
    {
        // TimeoutSec 0 is what every caller now sends when the user set nothing.
        // Read literally it is a deadline already passed, killed on the first tick.
        const int defaultSeconds = 2;
        _options.DefaultTimeoutSeconds = defaultSeconds;

        var snapshot = await _manager.SpawnAsync(Request("sleep", timeoutSec: 0));
        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);

        // Dies by the hard timeout, with the resolved default in its evidence...
        Assert.False(result.TimedOut);
        Assert.Equal(SessionState.Killed, result.Snapshot.State);
        Assert.Contains(_logStore.Read(snapshot.SessionId, new LogQuery { MaxLines = 50 }),
            e => e.Text.Contains($"hard timeout after {defaultSeconds}s"));

        // ...and only after living the full default. "Still Running after a
        // fixed sleep" raced the deadline on a slow runner. This is a lower
        // bound only: the await returns once the watchdog has moved the session
        // to Killed, which it does only after the deadline, so a slow runner
        // makes `lived` longer, never shorter. A session cut short (deadline
        // read as 0, the pre-fix behaviour) is killed on the first 200 ms tick
        // and falls about 2 s below the bound.
        var lived = DateTimeOffset.UtcNow - result.Snapshot.StartedAt!.Value;
        Assert.True(lived >= TimeSpan.FromSeconds(defaultSeconds),
            $"killed after {lived.TotalSeconds:F2}s, before the {defaultSeconds}s default");
    }

    [Fact]
    public async Task Output_flood_is_ring_buffered_and_reads_stay_capped()
    {
        var snapshot = await _manager.SpawnAsync(Request("flood"));
        await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);

        var read = _logStore.Read(snapshot.SessionId, new LogQuery { MaxLines = 10_000 });
        Assert.True(read.Count <= _options.MaxReadLines,
            $"read returned {read.Count} lines, cap is {_options.MaxReadLines}");
        Assert.True(_logStore.GetLineCount(snapshot.SessionId) >= 500);
    }

    [Fact]
    public async Task Events_flow_to_subscribers()
    {
        using var sub = _bus.Subscribe();
        var snapshot = await _manager.SpawnAsync(Request("echo"));
        await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);

        // SessionExited is published just after the awaited state transition — read until it arrives.
        var seen = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!seen.Contains("SessionExited"))
        {
            var evt = await sub.Reader.ReadAsync(cts.Token);
            if (evt.SessionId == snapshot.SessionId)
                seen.Add(evt.GetType().Name);
        }

        Assert.Contains("SessionStarted", seen);
        Assert.Contains("LogBatchEmitted", seen);
    }

    [Fact]
    public async Task CloseStdin_unblocks_one_shot_clis_that_read_stdin_until_eof()
    {
        var snapshot = await _manager.SpawnAsync(Request("stdin-reader"));
        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, AwaitTimeout);
        // without closeStdin, sort would hang forever waiting for EOF
        Assert.Equal(SessionState.Completed, result.Snapshot.State);
        Assert.Equal(0, result.Snapshot.ExitCode);
    }

    [Fact]
    public async Task Await_times_out_on_long_running_session()
    {
        var snapshot = await _manager.SpawnAsync(Request("sleep"));
        var result = await _manager.AwaitSessionAsync(snapshot.SessionId, TimeSpan.FromMilliseconds(300));
        Assert.True(result.TimedOut);
        await _manager.KillAsync(snapshot.SessionId);
    }
}
