using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;
using Jaravi.Engine;
using Jaravi.Engine.Processes;
using Jaravi.Engine.Teams;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jaravi.McpServer;

/// <summary>
/// The one place that knows how a Jaravi engine is assembled from disk.
///
/// Two very different hosts need an identical engine: the web/MCP server
/// (<see cref="Program"/>) and the CLI (<see cref="Cli.CliRunner"/>). Before this
/// existed the recipe lived inline in Program.cs, which meant anything that was
/// not the web host could not build an engine at all — the reason a shell-only
/// agent had no way to reach Jaravi. Keep the recipe here and both hosts are
/// guaranteed to resolve the same agents.json, the same Scope Gate roots and the
/// same limits.
/// </summary>
public static class JaraviConfig
{
    /// <summary>
    /// Editable per-user config. The tool store is immutable, so this is where overrides live.
    /// Resolved even when the folder does not exist yet: the default lookup answers ""
    /// for a missing ~/.config (common on macOS and in fresh containers), which made
    /// this the relative path "jaravi" — config, hub.json and hub.db then landed in
    /// whatever directory Jaravi was started from, and two processes started from
    /// different directories could not find each other's hub.
    /// </summary>
    /// <remarks>
    /// $XDG_CONFIG_HOME/jaravi when that variable holds an absolute path, on every
    /// system but Windows. .NET honours it by itself on Linux but not on macOS,
    /// where the ApplicationData folder is always ~/Library/Application Support;
    /// the macOS case is therefore resolved here. Without the variable macOS keeps
    /// ~/Library/Application Support/jaravi, where 0.13.0 already wrote its config.
    /// </remarks>
    public static string UserConfigDir => ResolveUserConfigDir(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
        ProfilePaths.Folder(Environment.SpecialFolder.ApplicationData),
        OperatingSystem.IsMacOS());

    /// <summary>The pure rule behind <see cref="UserConfigDir"/>, separated so it can be tested on any OS.</summary>
    internal static string ResolveUserConfigDir(string? xdgConfigHome, string applicationData, bool macOS) =>
        Path.Combine(
            macOS && !string.IsNullOrWhiteSpace(xdgConfigHome) && Path.IsPathFullyQualified(xdgConfigHome)
                ? xdgConfigHome
                : applicationData,
            "jaravi");

    /// <summary>
    /// First run seeds an editable copy of the package defaults. Best-effort: a
    /// read-only or unavailable profile directory must not stop the server.
    /// </summary>
    public static void SeedUserConfig(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var agentsTarget = Path.Combine(dir, "agents.json");
            var agentsDefault = Path.Combine(AppContext.BaseDirectory, "agents.json");
            if (!File.Exists(agentsTarget) && File.Exists(agentsDefault))
                File.Copy(agentsDefault, agentsTarget);

            var settingsTarget = Path.Combine(dir, "appsettings.json");
            if (!File.Exists(settingsTarget))
                File.WriteAllText(settingsTarget,
                    "{\n  // Overrides de usuario para jaravi-mcp (gana sobre los defaults del paquete).\n" +
                    "  \"Engine\": {\n    \"AllowedRoots\": []\n  }\n}\n");
        }
        catch (IOException) { /* config dir unavailable → package defaults still work */ }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// agents.json resolution: JARAVI_AGENTS env → ./agents.json (project-local) →
    /// user config dir (only when running from the immutable tool store) → package default.
    /// </summary>
    public static string ResolveAgentsFile(string userConfigDir)
    {
        var inToolStore = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}.store{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase);

        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("JARAVI_AGENTS"),
            Path.Combine(Directory.GetCurrentDirectory(), "agents.json"),
            inToolStore ? Path.Combine(userConfigDir, "agents.json") : null,
            Path.Combine(AppContext.BaseDirectory, "agents.json"),
        ];

        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            ?? throw new JaraviException(
                "No agents.json found (checked JARAVI_AGENTS, working directory, user config and package defaults).");
    }

    /// <param name="Missing">Profiles the package ships that the user's copy has never seen.</param>
    /// <param name="Divergent">Same id, different command line after placeholder expansion.</param>
    public sealed record AgentDrift(IReadOnlyList<string> Missing, IReadOnlyList<string> Divergent)
    {
        public bool Any => Missing.Count > 0 || Divergent.Count > 0;
    }

    /// <summary>
    /// How far the user's editable agents.json has drifted from the one shipped.
    ///
    /// Seeding copies the package defaults exactly once and then never touches the
    /// file again — correct, because it is the user's to edit, but it means every
    /// profile fix ever shipped has been invisible to anyone who already ran
    /// Jaravi. Observed on a machine running the newest build: still pointing at a
    /// claude.cmd that does not exist, still carrying absolute paths from the
    /// laptop the file was authored on, months after both were fixed upstream.
    ///
    /// Comparison happens after placeholder expansion, so a user path that is
    /// merely the literal form of what {npmRoot} resolves to is not reported —
    /// only a real difference in what would be launched.
    /// </summary>
    public static AgentDrift CompareAgents(string userFile, string packageFile)
    {
        if (!File.Exists(userFile) || !File.Exists(packageFile) ||
            Path.GetFullPath(userFile) == Path.GetFullPath(packageFile))
            return new AgentDrift([], []);

        try
        {
            var user = JsonAgentRegistry.LoadFromFile(userFile).GetAll()
                .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var shipped = JsonAgentRegistry.LoadFromFile(packageFile).GetAll();

            var missing = shipped.Where(p => !user.ContainsKey(p.Id)).Select(p => p.Id).ToList();
            var divergent = shipped
                .Where(p => user.TryGetValue(p.Id, out var mine) && CommandLineOf(mine) != CommandLineOf(p))
                .Select(p => p.Id)
                .ToList();

            return new AgentDrift(missing, divergent);
        }
        catch (JaraviException)
        {
            // A registry we cannot read is already reported elsewhere; a drift
            // check must never be the thing that fails the command.
            return new AgentDrift([], []);
        }
    }

    /// <summary>
    /// The live runtime counts: a user copy seeded before 'live' existed launches
    /// fine one-shot, but its members can never receive a message — exactly the
    /// kind of silent gap the drift check is for.
    /// </summary>
    private static string CommandLineOf(AgentProfile profile) =>
        profile.Command + "\0" + string.Join('\0', profile.Args)
        + (profile.Live is { } live ? "\0live\0" + live.Protocol + "\0" + string.Join('\0', live.Args) : "");

    /// <summary>Path to the read-only defaults inside the installed package.</summary>
    public static string PackageAgentsFile => Path.Combine(AppContext.BaseDirectory, "agents.json");

    /// <summary>
    /// Replaces the user's registry with the shipped one, keeping the previous
    /// file beside it. Deliberately opt-in: the file is the user's, and an
    /// installer that silently discards hand-tuned profiles would be worse than
    /// one that never updates them.
    /// </summary>
    public static void RefreshUserAgents(string userConfigDir)
    {
        var target = Path.Combine(userConfigDir, "agents.json");
        var source = PackageAgentsFile;

        if (!File.Exists(source))
            throw new JaraviException($"No packaged agents.json to refresh from (looked in {AppContext.BaseDirectory}).");

        Directory.CreateDirectory(userConfigDir);
        if (File.Exists(target)) File.Copy(target, target + ".jaravi.bak", overwrite: true);
        File.Copy(source, target, overwrite: true);
    }

    /// <summary>
    /// Configuration exactly as the web host layers it, for hosts that have no
    /// WebApplicationBuilder to do it for them: package defaults, then the user's
    /// editable overrides, then environment variables (which keep the last word).
    /// </summary>
    public static IConfigurationRoot BuildConfiguration(string userConfigDir) =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddJsonFile(Path.Combine(userConfigDir, "appsettings.json"), optional: true)
            .AddEnvironmentVariables()
            .Build();

    /// <summary>
    /// Scope Gate roots come from config; an empty list would reject every spawn,
    /// so we fall back to the current directory — the same rule in both hosts.
    /// </summary>
    /// <param name="defaultToCwd">
    /// False for the hub: it runs from the config dir and serves many projects, so
    /// "the current directory" means nothing there. Each caller's own directory is
    /// granted per request instead (ScopeGate callerRoot).
    /// </param>
    public static EngineOptions ResolveEngineOptions(IConfiguration configuration, bool defaultToCwd = true)
    {
        var options = configuration.GetSection("Engine").Get<EngineOptions>() ?? new EngineOptions();
        if (options.AllowedRoots.Count == 0 && defaultToCwd)
            options.AllowedRoots.Add(Directory.GetCurrentDirectory());
        return options;
    }

    /// <summary>
    /// Team layer. <paramref name="databasePath"/> is the hub's durable store;
    /// <paramref name="mcpServerForMember"/> builds the MCP server injected into
    /// spawned members (null outside the hub: a private server cannot be reached by
    /// its members' own MCP connections, so they get messages but no team tools).
    /// </summary>
    public static IServiceCollection AddJaraviTeams(this IServiceCollection services, string databasePath,
        EngineOptions engineOptions, Func<string, InjectedMcpServer>? mcpServerForMember)
    {
        services.AddSingleton(new TeamOptions { McpServerForMember = mcpServerForMember, Engine = engineOptions });
        services.AddSingleton(_ => new TeamStore(databasePath));
        services.AddSingleton<TeamService>();
        return services;
    }

    /// <summary>The team MCP server a spawned member gets: this same build, in relay mode, as that member.</summary>
    public static InjectedMcpServer SelfRelayFor(string memberToken)
    {
        var (file, prefix) = Hub.HubLauncher.SelfCommand();
        return new InjectedMcpServer
        {
            Name = "jaravi",
            Command = file,
            Args = [.. prefix, "--stdio"],
            Env = new Dictionary<string, string>
            {
                ["JARAVI_MEMBER_TOKEN"] = memberToken,
                ["JARAVI_DELIVERY"] = "Live",
            },
        };
    }

    /// <summary>Registers the full engine graph. Identical for the web host and the CLI.</summary>
    public static IServiceCollection AddJaraviEngine(
        this IServiceCollection services, EngineOptions engineOptions, string agentsFile)
    {
        services.AddSingleton(engineOptions);
        services.AddSingleton<IAgentRegistry>(_ => JsonAgentRegistry.LoadFromFile(agentsFile));
        services.AddSingleton<IAgentProcessFactory, PipeProcessFactory>();
        services.AddSingleton<ILogStore, RingBufferLogStore>();
        services.AddSingleton<IEventBus, ChannelEventBus>();
        services.AddSingleton<ISessionManager, SessionManager>();
        return services;
    }
}
