using Jaravi.Core.Models;

namespace Jaravi.Engine.Tests;

/// <summary>
/// Tiny, dependency-free child processes for the engine's end-to-end tests:
/// cmd.exe on Windows (the platform the shipped profiles target), /bin/sh
/// elsewhere. The engine code under test is the same on both; only the stand-in
/// for "an agent CLI" changes, so the Linux CI job exercises real spawn, exit
/// codes, kill-tree, timeouts, output floods and closeStdin too.
///
/// On POSIX the task travels as a positional argument ("$1"), never spliced into
/// the script, so a task with quotes or newlines reaches the child verbatim.
/// </summary>
internal static class TestCommands
{
    private static bool Windows => OperatingSystem.IsWindows();

    private static AgentProfile Shell(string id, string cmdScript, string shScript, bool passTask = false) =>
        Windows
            ? new() { Id = id, Command = "cmd.exe", Args = ["/c", cmdScript] }
            : new() { Id = id, Command = "/bin/sh", Args = passTask ? ["-c", shScript, "sh", "{task}"] : ["-c", shScript] };

    /// <summary>Prints the task and exits 0.</summary>
    public static AgentProfile Echo(string id = "echo") => Shell(id, "echo {task}", "echo \"$1\"", passTask: true);

    /// <summary>Exits with code 3.</summary>
    public static AgentProfile Fail(string id = "fail") => Shell(id, "exit 3", "exit 3");

    /// <summary>Runs for roughly <paramref name="seconds"/> seconds, printing nothing.</summary>
    public static AgentProfile Sleep(int seconds, string id = "sleep") =>
        Shell(id, $"ping -n {seconds} 127.0.0.1 > NUL", $"sleep {seconds}");

    /// <summary>Prints <paramref name="lines"/> lines as fast as it can.</summary>
    public static AgentProfile Flood(int lines, string id = "flood") =>
        Shell(id, $"for /L %i in (1,1,{lines}) do @echo line %i",
            $"i=1; while [ $i -le {lines} ]; do echo line $i; i=$((i+1)); done");

    /// <summary>Reads stdin until EOF, like one-shot AI CLIs (opencode run, claude -p).</summary>
    public static AgentProfile StdinReader(string id = "stdin-reader") =>
        Shell(id, "sort", "sort") with { CloseStdin = true };
}
