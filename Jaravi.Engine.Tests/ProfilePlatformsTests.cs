using Jaravi.Core;
using Jaravi.Core.Models;
using Jaravi.Engine.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jaravi.Engine.Tests;

/// <summary>
/// One agents.json for every OS. The shipped profiles are written for Windows
/// (cmd.exe, node on a backslashed entry-script path); on Linux and macOS a
/// profile's "platforms" entry replaces that launch line. The OS is a parameter
/// of the resolver, so every platform's outcome is checked on any machine.
/// </summary>
public class ProfilePlatformsTests
{
    private static AgentProfile Codex() => new()
    {
        Id = "codex",
        Command = "node",
        Args = ["{npmRoot}\\@openai\\codex\\bin\\codex.js", "exec", "{task}"],
        UnattendedArgs = ["--full-auto"],
        Live = new LiveProfile
        {
            Protocol = LiveProtocolKind.CodexAppServer,
            Args = ["{npmRoot}\\@openai\\codex\\bin\\codex.js", "app-server"],
            UnattendedArgs = ["--yolo"],
        },
        Platforms = new Dictionary<string, PlatformOverride>
        {
            ["unix"] = new()
            {
                Command = "codex",
                Args = ["exec", "{task}"],
                Live = new LivePlatformOverride { Args = ["app-server"] },
            },
        },
    };

    [Theory]
    [InlineData("linux")]
    [InlineData("macos")]
    public void The_unix_entry_replaces_the_launch_line_on_linux_and_macos(string os)
    {
        var resolved = ProfilePlatforms.Resolve(Codex(), os);

        Assert.Equal("codex", resolved.Command);
        Assert.Equal(["exec", "{task}"], resolved.Args);
        // Live mode inherits the profile's command unless it names its own, so the
        // override reaches it without repeating "codex".
        Assert.Null(resolved.Live!.Command);
        Assert.Equal(["app-server"], resolved.Live.Args);
        // Flags are the agent's contract, not the OS's: they stay shared.
        Assert.Equal(["--full-auto"], resolved.UnattendedArgs);
        Assert.Equal(["--yolo"], resolved.Live.UnattendedArgs);
    }

    [Fact]
    public void Windows_keeps_the_base_line_untouched()
    {
        var profile = Codex();

        var resolved = ProfilePlatforms.Resolve(profile, "windows");

        // The very same object: nothing about a Windows launch changes.
        Assert.Same(profile, resolved);
    }

    [Fact]
    public void The_exact_os_key_wins_over_unix()
    {
        var profile = Codex() with
        {
            Platforms = new Dictionary<string, PlatformOverride>
            {
                ["unix"] = new() { Command = "codex" },
                ["macos"] = new() { Command = "/opt/homebrew/bin/codex" },
            },
        };

        Assert.Equal("/opt/homebrew/bin/codex", ProfilePlatforms.Resolve(profile, "macos").Command);
        Assert.Equal("codex", ProfilePlatforms.Resolve(profile, "linux").Command);
    }

    [Fact]
    public void A_windows_entry_lets_a_profile_be_written_unix_first()
    {
        var profile = new AgentProfile
        {
            Id = "tool",
            Command = "tool",
            Args = ["{task}"],
            Platforms = new Dictionary<string, PlatformOverride> { ["Windows"] = new() { Command = "tool.exe" } },
        };

        Assert.Equal("tool.exe", ProfilePlatforms.Resolve(profile, "windows").Command);
        Assert.Equal("tool", ProfilePlatforms.Resolve(profile, "linux").Command);
    }

    [Fact]
    public void A_misspelled_platform_is_refused_at_load_naming_the_profile()
    {
        // Ignoring "linx" would leave the Windows line in place on exactly the
        // machine the author meant to fix, with no hint why.
        var file = Path.Combine(Path.GetTempPath(), $"jaravi-agents-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "agents": [ { "id": "typo", "command": "cmd.exe",
                            "platforms": { "linx": { "command": "sh" } } } ] }
            """);
        try
        {
            var ex = Assert.Throws<JaraviException>(() => JsonAgentRegistry.LoadFromFile(file));
            Assert.Contains("typo", ex.Message);
            Assert.Contains("linx", ex.Message);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void The_registry_applies_the_entry_for_the_os_it_runs_on()
    {
        var file = Path.Combine(Path.GetTempPath(), $"jaravi-agents-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "agents": [ { "id": "demo", "command": "cmd.exe", "args": ["/c", "echo {task}"],
                            "platforms": { "unix": { "command": "/bin/sh", "args": ["-c", "echo \"$1\"", "sh", "{task}"] } } } ] }
            """);
        try
        {
            var profile = JsonAgentRegistry.LoadFromFile(file).Get("demo");
            Assert.Equal(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh", profile.Command);
        }
        finally { File.Delete(file); }
    }
}

/// <summary>What a caller sees when a profile's command is not installed.</summary>
public class SpawnFailureMessageTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("jaravi-tests-").FullName;
    private SessionManager _manager = null!;

    public Task InitializeAsync()
    {
        var options = new EngineOptions { AllowedRoots = [_root] };
        _manager = new SessionManager(
            new JsonAgentRegistry([new AgentProfile { Id = "ghost", Command = "jaravi-no-such-cli-xyz", Args = ["{task}"] }]),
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
    public async Task A_missing_command_is_named_as_missing_with_the_fix()
    {
        // The runtime's message — "An error occurred trying to start process 'x'
        // with working directory 'y'. No such file or directory" — reads as a
        // problem with the directory. The caller needs: which agent, which command,
        // that it is not installed, and where to fix it.
        var ex = await Assert.ThrowsAsync<JaraviException>(() => _manager.SpawnAsync(
            new SpawnRequest { ProfileId = "ghost", Task = "hi", Workdir = _root }));

        Assert.Contains("'ghost'", ex.Message);
        Assert.Contains("'jaravi-no-such-cli-xyz' was not found", ex.Message);
        Assert.Contains("agents.json", ex.Message);
        Assert.Contains("doctor", ex.Message);
    }
}
