using System.Text.Json;
using Jaravi.Core.Models;
using Jaravi.McpServer.Cli;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// The exit code is the only structured channel a shell caller always gets, so
/// it must never call a sub-agent that was stopped a success.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public class CliExitCodeTests
{
    [Fact]
    public async Task A_sub_agent_killed_by_its_deadline_is_not_reported_as_success()
    {
        // The deadline kill is reported the moment the session turns Killed,
        // before the process has exited, so there is no exit code yet. The CLI
        // read "no exit code" as success and exited 0: a script was told the work
        // was done when the sub-agent had been stopped halfway.
        var (exit, state, _) = await SleeperRun.RunAsync("--timeout", "1", "--wait", "60");

        Assert.Equal("Killed", state);
        Assert.Equal(CliRunner.ExitCode.SubAgentFailed, exit);
    }

    [Fact]
    public async Task A_standalone_run_stopped_at_its_wait_limit_does_not_claim_to_be_still_running()
    {
        // Without a server the engine dies with the command, so 'run' stops the
        // session when --wait runs out. Exit 4 means "still running, collect it
        // with await", and there is nothing left to collect.
        var (exit, state, _) = await SleeperRun.RunAsync("--wait", "1");

        Assert.Equal("Killed", state);
        Assert.Equal(CliRunner.ExitCode.SubAgentFailed, exit);
    }

    [Theory]
    [InlineData(SessionState.Completed, CliRunner.ExitCode.Ok)]
    [InlineData(SessionState.Failed, CliRunner.ExitCode.SubAgentFailed)]
    [InlineData(SessionState.Killed, CliRunner.ExitCode.SubAgentFailed)]
    [InlineData(SessionState.Created, CliRunner.ExitCode.StillRunning)]
    [InlineData(SessionState.Queued, CliRunner.ExitCode.StillRunning)]
    [InlineData(SessionState.Starting, CliRunner.ExitCode.StillRunning)]
    [InlineData(SessionState.Running, CliRunner.ExitCode.StillRunning)]
    [InlineData(SessionState.WaitingInput, CliRunner.ExitCode.StillRunning)]
    public void The_exit_code_follows_the_session_state(SessionState state, int expected) =>
        Assert.Equal(expected, CliRunner.ExitCode.For(state));

    [Fact]
    public void Every_session_state_has_an_exit_code_from_the_contract()
    {
        // A state added later must land on a documented code, never on a default.
        int[] contract = [CliRunner.ExitCode.Ok, CliRunner.ExitCode.SubAgentFailed, CliRunner.ExitCode.StillRunning];
        foreach (var state in Enum.GetValues<SessionState>())
            Assert.Contains(CliRunner.ExitCode.For(state), contract);
    }
}

/// <summary>
/// Runs a 30-second sub-agent through 'jaravi-mcp run --json' with a private
/// engine, isolated from the developer's config, and returns the exit code, the
/// state and the tail lines the JSON reports.
/// </summary>
internal static class SleeperRun
{
    public static Task<(int Exit, string? State, string[] Tail)> RunAsync(params string[] extra) =>
        RunAsync(new Dictionary<string, string>(), extra);

    public static async Task<(int Exit, string? State, string[] Tail)> RunAsync(
        IReadOnlyDictionary<string, string> env, params string[] extra)
    {
        var dir = Directory.CreateTempSubdirectory("jaravi-exitcode-").FullName;
        var agents = Path.Combine(dir, "agents.json");
        var sleeper = OperatingSystem.IsWindows()
            ? new { id = "sleeper", command = "cmd.exe", args = new[] { "/c", "ping -n 30 127.0.0.1 > NUL" }, closeStdin = true }
            : new { id = "sleeper", command = "/bin/sh", args = new[] { "-c", "sleep 30" }, closeStdin = true };
        File.WriteAllText(agents, JsonSerializer.Serialize(new { agents = new[] { sleeper } }));

        var vars = new Dictionary<string, string>
        {
            ["JARAVI_AGENTS"] = agents,
            // Keep first-run seeding out of the developer's real config (Linux and
            // macOS; Windows uses its known-folder API).
            ["XDG_CONFIG_HOME"] = Path.Combine(dir, "config"),
            // The deadline is checked on the watchdog tick (5 s by default).
            ["Engine__WatchdogIntervalMs"] = "200",
        };
        foreach (var (key, value) in env) vars[key] = value;

        var previous = vars.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var stdout = Console.Out;
        var stderr = Console.Error;
        var output = new StringWriter();
        try
        {
            foreach (var (key, value) in vars) Environment.SetEnvironmentVariable(key, value);
            Console.SetOut(output);
            Console.SetError(new StringWriter());

            var exit = await CliRunner.RunAsync(
                ["run", "--agent", "sleeper", "--task", "x", "--no-attach", "--json", .. extra]);

            using var result = JsonDocument.Parse(output.ToString());
            var tail = result.RootElement.GetProperty("tailLines").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
            return (exit, result.RootElement.GetProperty("state").GetString(), tail);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
