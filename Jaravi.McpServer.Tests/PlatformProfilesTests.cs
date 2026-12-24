using System.Text.Json;
using Jaravi.Core.Models;
using Jaravi.Engine;
using Jaravi.Engine.Tests;
using Jaravi.Engine.Processes;
using Jaravi.McpServer.Cli;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// The agents.json that ships in the package, checked as a user on each OS gets it.
///
/// Measured on Linux before these profiles had per-OS entries: 'doctor' marked 4
/// of 11 profiles missing (cmd.exe, paths with backslashes) and reported 6 more as
/// fine that died at spawn with MODULE_NOT_FOUND, codex among them while codex was
/// installed. Anyone installing from NuGet off Windows had to rewrite the file.
/// </summary>
public class ShippedRegistryTests
{
    // Beside the test assembly, where the build copies it. Not AppContext.BaseDirectory:
    // a console test runner reports its own directory there.
    private static string ShippedFile => Path.Combine(
        Path.GetDirectoryName(typeof(ShippedRegistryTests).Assembly.Location)!, "agents.json");

    /// <summary>The shipped profiles as written, before OS resolution and placeholder expansion.</summary>
    private static List<AgentProfile> Raw()
    {
        using var stream = File.OpenRead(ShippedFile);
        var doc = JsonSerializer.Deserialize<JsonElement>(stream, new JsonSerializerOptions
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        return [.. doc.GetProperty("agents").EnumerateArray().Select(e =>
            e.Deserialize<AgentProfile>(new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
            })!)];
    }

    private static IEnumerable<string> LaunchTokens(AgentProfile p) =>
        new[] { p.Command }.Concat(p.Args)
            .Concat(p.Live is null ? [] : new[] { p.Live.Command ?? "" }.Concat(p.Live.Args));

    [Theory]
    [InlineData("linux")]
    [InlineData("macos")]
    public void Every_shipped_profile_has_a_unix_launch_line(string os)
    {
        foreach (var profile in Raw().Select(p => ProfilePlatforms.Resolve(p, os)))
        {
            foreach (var token in LaunchTokens(profile))
            {
                Assert.False(token.Contains('\\'), $"{profile.Id} on {os}: backslash path '{token}'");
                Assert.False(token.Contains("cmd.exe", StringComparison.OrdinalIgnoreCase), $"{profile.Id} on {os}: '{token}'");
                Assert.False(token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), $"{profile.Id} on {os}: '{token}'");
                // {npmRoot} is a guess off Windows (nvm, ~/.local, Homebrew all differ);
                // npm puts the launcher on PATH, which is what a unix line should use.
                Assert.False(token.Contains("{npmRoot}", StringComparison.OrdinalIgnoreCase), $"{profile.Id} on {os}: '{token}'");
            }
        }
    }

    [Fact]
    public void Windows_launch_lines_are_exactly_the_base_lines()
    {
        // Windows is the reference platform: the per-OS entries must not change a
        // single thing that is launched there.
        foreach (var profile in Raw())
            Assert.Same(profile, ProfilePlatforms.Resolve(profile, "windows"));
    }

    [Fact]
    public async Task The_shipped_echo_demo_runs_on_this_os()
    {
        // The demo is the first thing a new user runs. On Linux it used to fail
        // with "Failed to start 'cmd.exe'".
        var root = Directory.CreateTempSubdirectory("jaravi-shipped-").FullName;
        var options = new EngineOptions { AllowedRoots = [root] };
        var logs = new RingBufferLogStore(options);
        await using var manager = new SessionManager(
            JsonAgentRegistry.LoadFromFile(ShippedFile), new PipeProcessFactory(), logs,
            new ChannelEventBus(), options, NullLogger<SessionManager>.Instance);
        try
        {
            var spawned = await manager.SpawnAsync(new SpawnRequest
            {
                ProfileId = "echo-demo", Task = "hola-jaravi", Workdir = root, TimeoutSec = 60,
            });
            var done = await manager.AwaitSessionAsync(spawned.SessionId, TimeSpan.FromSeconds(30));

            Assert.Equal(SessionState.Completed, done.Snapshot.State);
            Assert.Contains(manager.GetSummary(spawned.SessionId).TailLines, l => l.Contains("hola-jaravi"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}

/// <summary>'doctor' and 'agents' must report a profile as missing when spawn would fail.</summary>
public class LaunchTargetProbeTests
{
    private static readonly string Missing =
        Path.Combine(Path.GetTempPath(), $"jaravi-missing-{Guid.NewGuid():N}", "entry.js");

    [Fact]
    public void An_interpreter_whose_script_is_missing_is_not_launchable()
    {
        // node is installed, its entry script is not: spawn dies with
        // MODULE_NOT_FOUND, so 'ok' here would be a lie.
        var profile = new AgentProfile { Id = "x", Command = Environment.ProcessPath!, Args = [Missing, "-p", "{task}"] };

        var problem = CliRunner.MissingLaunchTarget(profile);

        Assert.NotNull(problem);
        Assert.Contains(Missing, problem);
    }

    [Fact]
    public void A_missing_command_names_the_command()
    {
        var problem = CliRunner.MissingLaunchTarget(new AgentProfile { Id = "x", Command = "jaravi-no-such-cli-xyz" });

        Assert.Contains("jaravi-no-such-cli-xyz", problem);
        Assert.Contains("PATH", problem);
    }

    [Fact]
    public void Ordinary_first_arguments_are_not_mistaken_for_scripts()
    {
        // Flags, placeholders and a directory that exists are not missing files;
        // "/c" is cmd's switch, which is not a fully qualified path on Windows.
        var command = Environment.ProcessPath!;
        Assert.Null(CliRunner.MissingLaunchTarget(new AgentProfile { Id = "a", Command = command, Args = ["--print", "{task}"] }));
        Assert.Null(CliRunner.MissingLaunchTarget(new AgentProfile { Id = "b", Command = command, Args = ["{workdir}"] }));
        Assert.Null(CliRunner.MissingLaunchTarget(new AgentProfile { Id = "c", Command = command, Args = [Path.GetTempPath()] }));
        if (OperatingSystem.IsWindows())
            Assert.Null(CliRunner.MissingLaunchTarget(new AgentProfile { Id = "d", Command = command, Args = ["/c", "echo"] }));
    }
}

/// <summary>The doctor command end to end, as a shell caller runs it.</summary>
[Collection(ProcessGlobalCollection.Name)]
public class DoctorLaunchProbeTests
{
    [Fact]
    public async Task Doctor_reports_a_profile_whose_entry_script_does_not_exist()
    {
        var dir = Directory.CreateTempSubdirectory("jaravi-doctor-").FullName;
        var agents = Path.Combine(dir, "agents.json");
        var script = Path.Combine(dir, "not-installed", "entry.js");
        File.WriteAllText(agents, JsonSerializer.Serialize(new
        {
            agents = new[] { new { id = "ghost-node", command = Environment.ProcessPath, args = new[] { script, "{task}" } } },
        }));

        var previousAgents = Environment.GetEnvironmentVariable("JARAVI_AGENTS");
        var previousXdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var stdout = Console.Out;
        var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("JARAVI_AGENTS", agents);
            // Keep doctor's first-run seeding out of the developer's real config
            // (honoured on Linux and macOS; Windows uses its known-folder API).
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(dir, "config"));
            Console.SetOut(output);

            await CliRunner.RunAsync(["doctor", "--json"]);

            using var report = JsonDocument.Parse(output.ToString());
            var profile = report.RootElement.GetProperty("profiles").EnumerateArray()
                .Single(p => p.GetProperty("id").GetString() == "ghost-node");
            Assert.False(profile.GetProperty("installed").GetBoolean());
            Assert.Contains(script, profile.GetProperty("problem").GetString());
            Assert.Equal(1, report.RootElement.GetProperty("uninstalledProfiles").GetInt32());
        }
        finally
        {
            Console.SetOut(stdout);
            Environment.SetEnvironmentVariable("JARAVI_AGENTS", previousAgents);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previousXdg);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

/// <summary>Where the per-user config lives on a machine that has never had a ~/.config.</summary>
[Collection(ProcessGlobalCollection.Name)]
public class UserConfigDirTests
{
    private const string MacDefault = "/Users/ana/Library/Application Support";

    [Fact]
    public void On_macos_an_absolute_xdg_config_home_wins_over_application_support()
    {
        // .NET ignores XDG_CONFIG_HOME on macOS, but the README promises it.
        var xdg = Path.Combine(Path.GetTempPath(), "custom-cfg"); // absolute on every OS
        Assert.Equal(Path.Combine(xdg, "jaravi"),
            JaraviConfig.ResolveUserConfigDir(xdg, MacDefault, macOS: true));
    }

    [Fact]
    public void On_macos_without_xdg_the_config_stays_where_0_13_0_wrote_it()
    {
        // Moving the default would orphan the config of everyone already using a Mac.
        var expected = Path.Combine(MacDefault, "jaravi");
        Assert.Equal(expected, JaraviConfig.ResolveUserConfigDir(null, MacDefault, macOS: true));
        Assert.Equal(expected, JaraviConfig.ResolveUserConfigDir("", MacDefault, macOS: true));
        Assert.Equal(expected, JaraviConfig.ResolveUserConfigDir("  ", MacDefault, macOS: true));
    }

    [Fact]
    public void A_relative_xdg_config_home_is_ignored_as_the_xdg_spec_says()
    {
        // A relative path would resolve against whatever directory Jaravi was
        // started from, the very defect the absolute-path fix removed.
        Assert.Equal(Path.Combine(MacDefault, "jaravi"),
            JaraviConfig.ResolveUserConfigDir("cfg", MacDefault, macOS: true));
    }

    [Fact]
    public void Outside_macos_the_platform_folder_is_used_unchanged()
    {
        // Linux: .NET already honours XDG_CONFIG_HOME inside this folder.
        // Windows: XDG does not apply.
        var xdg = Path.Combine(Path.GetTempPath(), "custom-cfg");
        Assert.Equal(Path.Combine("/home/ana/.config", "jaravi"),
            JaraviConfig.ResolveUserConfigDir(xdg, "/home/ana/.config", macOS: false));
    }

    [UnixFact]
    public void The_config_dir_is_absolute_even_before_the_xdg_folder_exists()
    {
        // .NET answers "" for a special folder that does not exist yet, which made
        // the config dir the relative path "jaravi": agents.json, hub.json and
        // hub.db were then written into whatever project Jaravi was started from.
        // A fresh macOS account has no ~/.config, so that was the default there.
        var missing = Path.Combine(Path.GetTempPath(), $"jaravi-noxdg-{Guid.NewGuid():N}");
        var previous = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", missing);

            Assert.True(Path.IsPathFullyQualified(JaraviConfig.UserConfigDir), JaraviConfig.UserConfigDir);
            Assert.Equal(Path.Combine(missing, "jaravi"), JaraviConfig.UserConfigDir);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previous);
        }
    }
}

/// <summary>
/// Cancelling the CLI must not leave the sub-agent running. Driven against the
/// real binary in its own process, because the defect lived in how the process
/// reacts to a signal, which no in-process test can see.
/// </summary>
public class CliCancellationTests
{
    [UnixFact] // sends POSIX signals
    public async Task Sigterm_to_jaravi_run_takes_the_sub_agent_tree_down_with_it()
    {
        // SIGTERM is what a parent agent's timeout sends. Measured before the fix:
        // jaravi died on the signal, nothing was disposed, and the agent's whole
        // process tree kept running as orphans.
        var dir = Directory.CreateTempSubdirectory("jaravi-cancel-").FullName;
        var pidFile = Path.Combine(dir, "grandchild.pid");
        File.WriteAllText(Path.Combine(dir, "agents.json"), JsonSerializer.Serialize(new
        {
            agents = new[]
            {
                new
                {
                    id = "sleeper",
                    command = "/bin/sh",
                    // A grandchild, as real agents have (node -> tool processes).
                    args = new[] { "-c", "sleep 300 & echo $! > \"$1\"; wait", "sh", pidFile },
                    closeStdin = true,
                },
            },
        }));

        var testDir = Path.GetDirectoryName(typeof(CliCancellationTests).Assembly.Location)!;
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h ? h
            : Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet";
        var psi = new System.Diagnostics.ProcessStartInfo(host)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "exec", Path.Combine(testDir, "Jaravi.McpServer.dll"),
                     "run", "--agent", "sleeper", "--task", "x", "--wait", "120", "--no-attach", "--quiet" })
            psi.ArgumentList.Add(a);
        psi.Environment["XDG_CONFIG_HOME"] = Path.Combine(dir, "config");
        psi.Environment["JARAVI_AGENTS"] = Path.Combine(dir, "agents.json");

        int? grandchild = null;
        using var jaravi = System.Diagnostics.Process.Start(psi)!;
        try
        {
            var stderr = jaravi.StandardError.ReadToEndAsync();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (grandchild is null && DateTime.UtcNow < deadline)
            {
                if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid)) grandchild = pid;
                else await Task.Delay(100);
            }
            Assert.True(grandchild is not null, "the sub-agent never started");
            Assert.True(IsAlive(grandchild!.Value));

            Assert.Equal(0, Kill(jaravi.Id, 15 /* SIGTERM */));
            Assert.True(jaravi.WaitForExit(15_000), "jaravi did not exit after SIGTERM");

            var gone = DateTime.UtcNow.AddSeconds(10);
            while (IsAlive(grandchild.Value) && DateTime.UtcNow < gone) await Task.Delay(100);
            Assert.False(IsAlive(grandchild.Value), $"sub-agent pid {grandchild} survived its caller. stderr: {await stderr}");
        }
        finally
        {
            if (!jaravi.HasExited) jaravi.Kill(entireProcessTree: true);
            if (grandchild is { } g && IsAlive(g)) Kill(g, 9);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    /// <summary>Running and not a zombie: an orphan reaped late still counts as stopped.</summary>
    private static bool IsAlive(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)] != 'Z';
        }
        catch (IOException) { }
        // macOS has no /proc: fall back to signal 0.
        return !OperatingSystem.IsLinux() && Kill(pid, 0) == 0;
    }
}

/// <summary>
/// A run_agent call the MCP client cancels must stop its sub-agent: the tool
/// promises that ("an abandoned tool call must not abandon the process behind
/// it"), and before the engine fix that cleanup could never run.
/// </summary>
public class RunAgentCancellationTests
{
    [Fact]
    public async Task A_cancelled_run_agent_call_propagates_and_kills_the_session()
    {
        var root = Directory.CreateTempSubdirectory("jaravi-runcancel-").FullName;
        var sleeper = OperatingSystem.IsWindows()
            ? new AgentProfile { Id = "sleep", Command = "cmd.exe", Args = ["/c", "ping -n 60 127.0.0.1 > NUL"] }
            : new AgentProfile { Id = "sleep", Command = "/bin/sh", Args = ["-c", "sleep 60"] };
        var options = new EngineOptions { AllowedRoots = [root], WatchdogIntervalMs = 200 };
        var logs = new RingBufferLogStore(options);
        var registry = new JsonAgentRegistry([sleeper]);
        await using var sessions = new SessionManager(registry, new PipeProcessFactory(), logs,
            new ChannelEventBus(), options, NullLogger<SessionManager>.Instance);
        var tools = new JaraviTools(sessions, registry, logs, new FakeCaller(root, root));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var clock = System.Diagnostics.Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                tools.RunAgent(agent: "sleep", workdir: root, task: "x", maxWaitSec: 20, ct: cts.Token));

            // Before the fix: no exception, a busy loop until maxWaitSec, then
            // "timedOut: true" with the sub-agent still running.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
            var session = Assert.Single(sessions.ListSnapshots());
            Assert.True(session.State.IsTerminal(), $"sub-agent left in state {session.State}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
