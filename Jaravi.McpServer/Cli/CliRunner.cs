using System.Text;
using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;
using Jaravi.Engine;

namespace Jaravi.McpServer.Cli;

/// <summary>
/// The shell-facing half of Jaravi.
///
/// Everything the MCP tools do is reachable here as a plain command, because MCP
/// is not always available: a client only reads its MCP config at startup, so an
/// agent that discovers Jaravi mid-session cannot register it and — until this
/// existed — had no way in at all. <c>jaravi-mcp run</c> needs no registration,
/// no server and no restart.
///
/// Output is compact text by default (the same "bounded, never the firehose"
/// contract the MCP tools honour) with <c>--json</c> for machine consumption.
/// Exit codes carry the outcome so a shell agent can branch without parsing
/// anything — see <see cref="ExitCode"/>.
/// </summary>
public static class CliRunner
{
    /// <summary>
    /// Exit codes are the only structured channel a shell caller always gets.
    /// The split between <see cref="SubAgentFailed"/> and <see cref="StillRunning"/>
    /// is the important one: "did not finish yet" is not "failed", and conflating
    /// them is the most expensive misreading agents make of this system.
    /// </summary>
    public static class ExitCode
    {
        public const int Ok = 0;
        public const int Error = 1;
        public const int Usage = 2;
        public const int SubAgentFailed = 3;
        public const int StillRunning = 4;

        /// <summary>
        /// The one mapping from a session to the shell contract, shared by run,
        /// await and status. It reads the state, never the exit code alone: a
        /// session stopped by its deadline, by the stuck detector or by a kill can
        /// be reported before its process has even exited, with no exit code yet,
        /// and "no exit code" used to read as success. A sub-agent killed by its
        /// timeout came back as 0, which tells a script the work was done.
        /// </summary>
        public static int For(SessionState state) => state switch
        {
            SessionState.Completed => Ok,
            SessionState.Failed or SessionState.Killed => SubAgentFailed,
            // Created, Queued, Starting, Running, WaitingInput: not finished.
            _ => StillRunning,
        };
    }

    internal static readonly string[] Verbs =
        ["agents", "run", "spawn", "sessions", "status", "logs", "await", "kill", "doctor",
         "install", "uninstall", "team", "hook"];

    /// <summary>
    /// True when argv carries a command, so the caller must not boot a web server.
    ///
    /// Any bare word counts, not just a known verb: a typo'd command used to fall
    /// through and silently start an HTTP server, which looks like a hang. Getting
    /// here with an unknown word produces a usage error listing the real commands.
    /// Flag-only invocations (--stdio, --http, none) are server mode, as before.
    /// </summary>
    public static bool IsCliVerb(IReadOnlyList<string> args) => new CliArgs(args).Verb.Length > 0;

    public static async Task<int> RunAsync(string[] argv, CancellationToken ct = default)
    {
        // With no token from the caller (the real entry point), Ctrl+C, SIGTERM and
        // SIGHUP become a cancellation instead of an instant process exit, so the
        // standalone engine is disposed and kills its sub-agents' process trees.
        using var signals = ct.CanBeCanceled ? null : new CancelOnSignal();
        if (signals is not null) ct = signals.Token;

        var args = new CliArgs(argv);
        try
        {
            return await DispatchAsync(args, ct);
        }
        catch (JaraviException ex)
        {
            // Domain failures (unknown profile, Scope Gate, missing session) are
            // expected outcomes, not crashes: one clean line, no stack trace.
            Console.Error.WriteLine($"jaravi: {ex.Message}");
            return ExitCode.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("jaravi: cancelled.");
            return ExitCode.Error;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            // Talking to an attached instance can fail after the attach probe
            // passed: it can wedge, be killed, or stop answering mid-call. None of
            // that is a crash, but it used to escape as an unhandled exception —
            // a thirty-line stack trace and exit 127, which every shell reads as
            // "command not found". An agent seeing that concludes Jaravi is not
            // installed and stops trying. One line, and a code from the contract.
            Console.Error.WriteLine(
                $"jaravi: the Jaravi instance stopped answering ({ex.GetType().Name}). "
                + "It may have been killed or wedged. Retry — the CLI starts its own engine "
                + "when no instance is live — or force one with --no-attach.");
            return ExitCode.Error;
        }
        catch (Exception ex)
        {
            // Last resort. Anything unforeseen still leaves through the documented
            // contract rather than as a raw crash, because the exit code is the
            // only structured channel a shell caller always has.
            Console.Error.WriteLine($"jaravi: unexpected failure: {ex.GetType().Name}: {ex.Message}");
            return ExitCode.Error;
        }
    }

    private static async Task<int> DispatchAsync(CliArgs args, CancellationToken ct)
    {
        if (!Verbs.Contains(args.Verb, StringComparer.OrdinalIgnoreCase))
            return Usage($"unknown command '{args.Verb}'. Commands: {string.Join(", ", Verbs)}");

        // These three run before any engine is built. 'doctor' diagnoses the
        // installation itself and 'install' repairs it, so neither may require a
        // healthy installation in order to run — that would make the tools that
        // exist to fix a broken setup unusable on exactly a broken setup.
        if (args.Verb == "doctor") return await DoctorAsync(args, ct);

        // Team verbs and hooks always talk to the hub: a team is shared state by
        // definition, so there is no private-engine fallback for them.
        if (args.Verb == "team") return await TeamCommand.RunAsync(args.RawArgs, ct);
        if (args.Verb == "hook")
            return args.Positional(0) == "claude"
                ? await ClaudeHooks.RunAsync(args.Positional(1) ?? "", ct)
                : 0; // unknown client: a hook must never fail the agent
        if (args.Verb == "install") return InstallCommand.Run(args, removing: false);
        if (args.Verb == "uninstall") return InstallCommand.Run(args, removing: true);

        var workdir = ResolveWorkdir(args);
        JaraviConfig.SeedUserConfig(JaraviConfig.UserConfigDir);
        var configuration = JaraviConfig.BuildConfiguration(JaraviConfig.UserConfigDir);
        var engineOptions = JaraviConfig.ResolveEngineOptions(configuration);
        var agentsFile = JaraviConfig.ResolveAgentsFile(JaraviConfig.UserConfigDir);

        var resolution = args.Has("no-attach")
            ? new ClientResolution(new InProcessJaraviClient(engineOptions, agentsFile), null)
            : await JaraviClientFactory.ResolveAsync(args.Get("url"), workdir, engineOptions, agentsFile, ct);

        await using var client = resolution.Client;

        if (!args.Has("quiet") && !args.Has("json"))
            Console.Error.WriteLine($"jaravi {CommandLine.Version} — {client.Origin}");

        return args.Verb switch
        {
            "agents" => await AgentsAsync(client, args, ct),
            "run" => await RunAgentAsync(client, args, workdir, ct),
            "spawn" => await SpawnAsync(client, args, workdir, ct),
            "sessions" => await SessionsAsync(client, args, ct),
            "status" => await StatusAsync(client, args, ct),
            "logs" => await LogsAsync(client, args, ct),
            "await" => await AwaitAsync(client, args, ct),
            "kill" => await KillAsync(client, args, ct),
            _ => Usage($"unknown command '{args.Verb}'. Commands: {string.Join(", ", Verbs)}"),
        };
    }

    /// <summary>
    /// Turns termination signals into a cancellation token.
    ///
    /// Without it the runtime ended the process on the signal and nothing was
    /// disposed: measured on Linux, SIGINT, SIGTERM and SIGHUP to
    /// <c>jaravi-mcp run</c> each left the whole sub-agent tree running, orphaned.
    /// SIGTERM is what a parent agent's timeout sends, so a delegated claude or
    /// codex kept working — and spending — after its caller had given up on it.
    /// A second signal is left to the default handler, so a stuck shutdown can
    /// still be forced.
    /// </summary>
    private sealed class CancelOnSignal : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<System.Runtime.InteropServices.PosixSignalRegistration> _registrations = [];

        public CancelOnSignal()
        {
            foreach (var signal in new[]
                     {
                         System.Runtime.InteropServices.PosixSignal.SIGINT,
                         System.Runtime.InteropServices.PosixSignal.SIGTERM,
                         System.Runtime.InteropServices.PosixSignal.SIGHUP,
                     })
            {
                try
                {
                    _registrations.Add(System.Runtime.InteropServices.PosixSignalRegistration.Create(signal, context =>
                    {
                        if (_cts.IsCancellationRequested) return; // second signal: default behaviour
                        context.Cancel = true;
                        _cts.Cancel();
                    }));
                }
                catch (PlatformNotSupportedException) { /* that signal does not exist here */ }
            }
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            foreach (var registration in _registrations) registration.Dispose();
            _cts.Dispose();
        }
    }

    // ---- commands -----------------------------------------------------------

    private static async Task<int> AgentsAsync(IJaraviClient client, CliArgs args, CancellationToken ct)
    {
        var profiles = await client.ListAgentsAsync(ct);

        if (args.Has("json"))
        {
            Json(profiles.Select(p => new
            {
                p.Id,
                p.Description,
                p.Command,
                io = p.Io.ToString().ToLowerInvariant(),
                installed = MissingLaunchTarget(p) is null,
            }));
            return ExitCode.Ok;
        }

        if (profiles.Count == 0)
        {
            Console.Error.WriteLine("No agent profiles registered. Add them to agents.json.");
            return ExitCode.Error;
        }

        var width = profiles.Max(p => p.Id.Length);
        foreach (var profile in profiles)
        {
            var mark = MissingLaunchTarget(profile) is null ? "ok" : "??";
            Console.WriteLine($"  {profile.Id.PadRight(width)}  {mark}  {Truncate(profile.Description, 90)}");
        }

        Console.Error.WriteLine($"{Environment.NewLine}{profiles.Count} profiles"
            + " ('??' = that CLI is not installed where the profile looks for it; run 'jaravi-mcp doctor').");
        return ExitCode.Ok;
    }

    private static async Task<int> RunAgentAsync(IJaraviClient client, CliArgs args, string workdir, CancellationToken ct)
    {
        var request = BuildSpawnRequest(args, workdir, out var error);
        if (request is null) return Usage(error!);

        var maxWait = args.GetInt("wait", 90);
        var snapshot = await client.SpawnAsync(request, ct);

        if (!args.Has("json") && !args.Has("quiet"))
            Console.Error.WriteLine($"  spawned {snapshot.SessionId} ({snapshot.ProfileId}, pid {snapshot.Pid})"
                + $" — waiting up to {maxWait}s");

        var awaited = await client.AwaitAsync(snapshot.SessionId, TimeSpan.FromSeconds(maxWait), ct);

        // A private engine dies with this command, so reporting the session as
        // "still running" would be a lie: nothing would be left to run it. Stop it
        // and say so, rather than handing back an id about to become meaningless.
        // That holds for a session waiting for input too: nobody could answer it.
        var finished = awaited.Snapshot.State.IsTerminal();
        var waitingInput = awaited.Snapshot.State == SessionState.WaitingInput;
        var stopped = !finished && !client.IsPersistent;
        if (stopped) await TryKillAsync(client, snapshot.SessionId, ct);

        var summary = await client.GetSummaryAsync(snapshot.SessionId, ct);

        // A stopped session reads Killed, so it exits 3: there is nothing left to
        // collect, and 4 would send the caller to 'await' an id that is gone.
        var outcome = ExitCode.For(summary.State);

        if (args.Has("json"))
        {
            Json(new
            {
                summary.SessionId,
                summary.ProfileId,
                state = summary.State.ToString(),
                summary.ExitCode,
                summary.DurationSeconds,
                timedOut = awaited.TimedOut,
                stopped,
                summary.ErrorLines,
                summary.TailLines,
            });
            return outcome;
        }

        PrintSummary(summary);

        if (!finished)
        {
            var notFinished = waitingInput
                ? "WAITING FOR INPUT (it went quiet with stdin open)"
                : $"STILL RUNNING after {maxWait}s";
            Console.Error.WriteLine(stopped
                ? $"{Environment.NewLine}{notFinished}, and standalone mode cannot outlive this"
                  + " command, so the session was stopped." + Environment.NewLine
                  + "  To let long sub-agents finish, keep a server up ('jaravi-mcp --http' in the background)"
                  + " and re-run — the CLI attaches to it automatically."
                : $"{Environment.NewLine}{notFinished}. This is NOT a failure: the session"
                  + " continues on the server." + Environment.NewLine
                  + (waitingInput
                      ? $"  Answer it over MCP (send_input) or POST /api/sessions/{summary.SessionId}/input,"
                        + $" or stop it with: jaravi-mcp kill {summary.SessionId}"
                      : $"  Collect it with: jaravi-mcp await {summary.SessionId}"));
        }

        return outcome;
    }

    private static async Task<int> SpawnAsync(IJaraviClient client, CliArgs args, string workdir, CancellationToken ct)
    {
        if (!client.IsPersistent)
            throw new JaraviException(
                "'spawn' hands back a session id to collect later, but no Jaravi server is running, so the "
                + "session would die with this command. Use 'jaravi-mcp run' (waits and returns the result), "
                + "or start a server with 'jaravi-mcp --http' in the background and try again.");

        var request = BuildSpawnRequest(args, workdir, out var error);
        if (request is null) return Usage(error!);

        var snapshot = await client.SpawnAsync(request, ct);

        if (args.Has("json"))
        {
            Json(new
            {
                snapshot.SessionId,
                state = snapshot.State.ToString(),
                snapshot.Pid,
                queuedBehind = snapshot.QueuedBehindSessionId,
            });
            return ExitCode.Ok;
        }

        // The id alone on stdout so it composes: ID=$(jaravi-mcp spawn ... --quiet)
        Console.WriteLine(snapshot.SessionId);
        Console.Error.WriteLine($"  {snapshot.State.ToString().ToLowerInvariant()}"
            + (snapshot.QueuedBehindSessionId is { } behind ? $" behind {behind}" : $" (pid {snapshot.Pid})")
            + $" — collect with: jaravi-mcp await {snapshot.SessionId}");
        return ExitCode.Ok;
    }

    private static async Task<int> SessionsAsync(IJaraviClient client, CliArgs args, CancellationToken ct)
    {
        var sessions = await client.ListSessionsAsync(ct);
        if (args.Has("json")) { Json(sessions); return ExitCode.Ok; }

        if (sessions.Count == 0)
        {
            Console.Error.WriteLine("  no sessions.");
            return ExitCode.Ok;
        }

        foreach (var s in sessions.OrderByDescending(s => s.CreatedAt))
            Console.WriteLine($"  {s.SessionId}  {s.State.ToString().ToLowerInvariant(),-13}"
                + $" {s.ProfileId,-14} {(s.DurationSeconds is { } d ? $"{d,7:F1}s" : "        ")}  {s.Workdir}");
        return ExitCode.Ok;
    }

    private static async Task<int> StatusAsync(IJaraviClient client, CliArgs args, CancellationToken ct)
    {
        if (RequireId(args, "status") is not { } id) return ExitCode.Usage;

        var summary = await client.GetSummaryAsync(id, ct);
        var outcome = ExitCode.For(summary.State);

        if (args.Has("json")) Json(summary);
        else PrintSummary(summary);

        return outcome;
    }

    private static async Task<int> LogsAsync(IJaraviClient client, CliArgs args, CancellationToken ct)
    {
        if (RequireId(args, "logs") is not { } id) return ExitCode.Usage;

        var query = new LogQuery
        {
            Tail = args.GetInt("tail", 40),
            Grep = args.Get("grep"),
            MaxLines = args.GetInt("max-lines", 200),
        };

        var entries = await client.ReadLogsAsync(id, query, ct);
        if (args.Has("json")) { Json(entries); return ExitCode.Ok; }

        foreach (var entry in entries)
            Console.WriteLine(entry.Stream == LogStream.Stdout
                ? entry.Text
                : $"[{entry.Stream.ToString().ToLowerInvariant()}] {entry.Text}");
        return ExitCode.Ok;
    }

    private static async Task<int> AwaitAsync(IJaraviClient client, CliArgs args, CancellationToken ct)
    {
        if (RequireId(args, "await") is not { } id) return ExitCode.Usage;

        var maxWait = args.GetInt("wait", 300);
        var awaited = await client.AwaitAsync(id, TimeSpan.FromSeconds(maxWait), ct);
        var summary = await client.GetSummaryAsync(id, ct);

        var outcome = ExitCode.For(summary.State);

        if (args.Has("json"))
        {
            Json(new
            {
                summary.SessionId,
                state = summary.State.ToString(),
                summary.ExitCode,
                summary.DurationSeconds,
                timedOut = awaited.TimedOut,
                summary.ErrorLines,
                summary.TailLines,
            });
            return outcome;
        }

        PrintSummary(summary);

        if (summary.State == SessionState.WaitingInput)
            Console.Error.WriteLine($"{Environment.NewLine}WAITING FOR INPUT — not finished and not a failure."
                + $" Answer it over MCP (send_input) or stop it with 'jaravi-mcp kill {id}'.");
        else if (!summary.State.IsTerminal())
            Console.Error.WriteLine($"{Environment.NewLine}STILL RUNNING after {maxWait}s — not a failure."
                + $" Re-run 'jaravi-mcp await {id}' to keep waiting.");

        return outcome;
    }

    private static async Task<int> KillAsync(IJaraviClient client, CliArgs args, CancellationToken ct)
    {
        if (RequireId(args, "kill") is not { } id) return ExitCode.Usage;

        var snapshot = await client.KillAsync(id, ct);
        if (args.Has("json"))
        {
            Json(new { snapshot.SessionId, state = snapshot.State.ToString(), snapshot.ExitCode });
            return ExitCode.Ok;
        }

        Console.Error.WriteLine($"  {snapshot.SessionId} -> {snapshot.State.ToString().ToLowerInvariant()}");
        return ExitCode.Ok;
    }

    // ---- doctor -------------------------------------------------------------

    /// <summary>
    /// Answers "is this thing actually usable right now?" in one command.
    ///
    /// Every line here was a real dead end for someone: where the binary lives,
    /// which agents.json won the resolution, what the Scope Gate allows, whether a
    /// server is listening, and — the one that silently ruins delegations — whether
    /// the agent CLIs named in agents.json are installed on this machine at all.
    /// </summary>
    private static async Task<int> DoctorAsync(CliArgs args, CancellationToken ct)
    {
        var report = new StringBuilder();
        var problems = 0;
        var findings = new List<DoctorFinding>();
        // Every finding is reported where it is found, with its Fix: line right under it.
        void Found(DoctorFinding finding, string indent)
        {
            findings.Add(finding);
            if (finding.Severity == DoctorFinding.Problem) problems++;
            report.AppendLine($"{indent}Fix: {finding.Fix}");
        }

        report.AppendLine($"jaravi-mcp {CommandLine.Version}");
        report.AppendLine($"  executable    {Environment.ProcessPath}");
        report.AppendLine($"  config dir    {JaraviConfig.UserConfigDir}");

        JaraviConfig.SeedUserConfig(JaraviConfig.UserConfigDir);
        var configuration = JaraviConfig.BuildConfiguration(JaraviConfig.UserConfigDir);
        var engineOptions = JaraviConfig.ResolveEngineOptions(configuration);

        string? agentsFile = null;
        try
        {
            agentsFile = JaraviConfig.ResolveAgentsFile(JaraviConfig.UserConfigDir);
            report.AppendLine($"  agents.json   {agentsFile}");
        }
        catch (JaraviException ex)
        {
            report.AppendLine($"  agents.json   MISSING — {ex.Message}");
            Found(new DoctorFinding("agents-file-missing", DoctorFinding.Problem, "agents.json", ex.Message,
                DoctorFixes.AgentsFileMissing()), "                ");
        }

        var cwd = Directory.GetCurrentDirectory();
        var agentsSource = agentsFile is null
            ? DoctorFixes.AgentsSource.Other
            : DoctorFixes.SourceOf(agentsFile, JaraviConfig.UserConfigDir, cwd, JaraviConfig.PackageAgentsFile);

        // A registry that does not parse used to abort doctor with one line on
        // stderr — and nothing at all on stdout under --json, which is exactly the
        // moment a caller most needs the report. It is a problem to report, not a crash.
        IReadOnlyList<AgentProfile> profiles = [];
        var agentsReadable = false;
        if (agentsFile is not null)
        {
            try
            {
                await using var local = new InProcessJaraviClient(engineOptions, agentsFile);
                profiles = await local.ListAgentsAsync(ct);
                agentsReadable = true;
            }
            catch (JaraviException ex)
            {
                report.AppendLine($"                INVALID — {ex.Message}");
                Found(new DoctorFinding("agents-file-invalid", DoctorFinding.Problem, agentsFile, ex.Message,
                    DoctorFixes.AgentsFileInvalid(agentsFile, agentsSource, JaraviConfig.PackageAgentsFile)), "                ");
            }
        }

        report.AppendLine($"  scope gate    {string.Join("; ", engineOptions.AllowedRoots)}");
        if (!engineOptions.AllowedRoots.Any(root => JaraviClientFactory.Covers(root, cwd)))
        {
            var appSettings = Path.Combine(JaraviConfig.UserConfigDir, "appsettings.json");
            report.AppendLine("                WARNING: this directory is outside every allowed root,"
                + " so spawns here are rejected.");
            report.AppendLine("                Add it to Engine:AllowedRoots in " + appSettings);
            Found(new DoctorFinding("cwd-outside-scope", DoctorFinding.Problem, cwd,
                "This directory is outside every allowed root, so spawns here are rejected.",
                DoctorFixes.OutsideScope(cwd, appSettings, engineOptions.AllowedRoots)), "                ");
        }

        var instances = JaraviClientFactory.RankInstances(cwd);
        report.AppendLine(instances.Count == 0
            ? "  server        none running — 'run' still works (standalone); 'spawn' needs a server."
            : $"  server        {instances.Count} live: "
              + string.Join(", ", instances.Select(i => $"{i.Url} (pid {i.Pid})")));

        report.AppendLine($"{Environment.NewLine}agent profiles ({profiles.Count})");
        var missing = 0;
        var launchProblems = profiles.ToDictionary(p => p.Id, MissingLaunchTarget, StringComparer.OrdinalIgnoreCase);
        var profileFixes = profiles.ToDictionary(p => p.Id,
            p => launchProblems[p.Id] is null
                ? null
                : DoctorFixes.ProfileCannotStart(new AgentProfileView(p.Id, p.Command, MissingScript(p)),
                    agentsFile ?? "agents.json", ProfilePlatforms.Current),
            StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            var problem = launchProblems[profile.Id];
            if (problem is not null) missing++;
            report.AppendLine($"  {(problem is null ? "ok  " : "MISS")}  {profile.Id,-16} {profile.Command}");
            if (problem is not null)
            {
                report.AppendLine($"        {problem}");
                Found(new DoctorFinding("profile-cannot-start", DoctorFinding.Warning, profile.Id, problem,
                    profileFixes[profile.Id]!), "        ");
            }
        }
        // Deliberately NOT counted as a problem: a sub-agent CLI you never installed
        // means fewer agents to delegate to, not a broken Jaravi. Exit 1 is reserved
        // for "this install cannot do its job here", so a caller can use 'doctor' as
        // a health check without a missing optional CLI reading as a failure.
        if (missing > 0)
            report.AppendLine($"  {missing} profile(s) cannot start on this machine as configured. To fix one:"
                + " install that CLI so its command is on PATH, or edit the profile's \"command\" — or its"
                + $" \"platforms\".\"{ProfilePlatforms.Current}\" entry — in {agentsFile ?? "agents.json"}."
                + " Profiles for agents you do not use can be ignored.");

        // The user's agents.json is seeded once and never touched again, so every
        // profile fix ever shipped is invisible to anyone who already ran Jaravi.
        // Saying so is the whole fix: the file is theirs, and overwriting it behind
        // their back would be worse than leaving it stale.
        var drift = agentsFile is null || !agentsReadable
            ? new JaraviConfig.AgentDrift([], [])
            : JaraviConfig.CompareAgents(agentsFile, JaraviConfig.PackageAgentsFile);
        if (drift.Any)
        {
            if (drift.Missing.Count > 0)
                report.AppendLine($"  this build ships profiles your copy does not have: {string.Join(", ", drift.Missing)}");
            if (drift.Divergent.Count > 0)
                report.AppendLine($"  these differ from the shipped version: {string.Join(", ", drift.Divergent)}"
                    + " (yours may be a deliberate edit, or a profile fixed upstream after you seeded it)");
            // The old one-size remedy, kept verbatim for the user copy it is right for.
            if (agentsSource == DoctorFixes.AgentsSource.UserCopy)
                report.AppendLine("  Take the shipped registry with: jaravi-mcp install --refresh-agents"
                    + " (your current file is kept as agents.json.jaravi.bak)");
            Found(new DoctorFinding("agents-drift", DoctorFinding.Warning, agentsFile!,
                $"Missing shipped profiles: [{string.Join(", ", drift.Missing)}]; differing: [{string.Join(", ", drift.Divergent)}].",
                DoctorFixes.Drift(agentsFile!, agentsSource, JaraviConfig.PackageAgentsFile)), "  ");
        }

        // Which MCP clients live on this machine, where each keeps its registry,
        // and whether Jaravi is in it. This is the block an agent needs in order to
        // configure itself; without it 'doctor' could say Jaravi was healthy while
        // the caller still had no way to reach it.
        var clients = ProbeClients();
        report.AppendLine($"{Environment.NewLine}mcp clients on this machine");
        foreach (var client in clients)
        {
            report.AppendLine($"  {(client.Installed ? "ok  " : "--  ")}  {client.Id,-10}"
                + $" {(client.Installed ? client.Registered ? "registered" : "NOT registered" : "not installed"),-14}"
                + $" {client.ConfigPath}");
            if (client.Installed && !client.Registered)
                Found(new DoctorFinding("client-not-registered", DoctorFinding.Warning, client.Id,
                    $"{client.Id} is installed but its MCP config ({client.ConfigPath}) does not list Jaravi.",
                    DoctorFixes.ClientNotRegistered(client.Id)), "        ");
        }

        var unregistered = clients.Count(c => c.Installed && !c.Registered);
        report.AppendLine(unregistered > 0
            ? $"  {unregistered} installed client(s) do not have Jaravi registered."
              + " Fix all of them with: jaravi-mcp install"
            : "  Every installed client has Jaravi registered.");
        report.AppendLine("  MCP config is read only at client startup, so restart a client after registering it.");
        report.AppendLine("  No restart needed for the shell CLI: jaravi-mcp run --agent <id> --task \"...\"");

        var warnings = findings.Count(f => f.Severity == DoctorFinding.Warning);
        report.AppendLine();
        report.AppendLine(findings.Count == 0
            ? "summary: no problems, no warnings."
            : $"summary: {problems} problem(s), {warnings} warning(s); each has a Fix: line above."
              + (problems > 0 ? " Problems make doctor exit 1; warnings do not." : ""));

        if (args.Has("json"))
        {
            Json(new
            {
                version = CommandLine.Version,
                executable = Environment.ProcessPath,
                agentsFile,
                allowedRoots = engineOptions.AllowedRoots,
                cwdAllowed = engineOptions.AllowedRoots.Any(root => JaraviClientFactory.Covers(root, cwd)),
                instances,
                platform = ProfilePlatforms.Current,
                profiles = profiles.Select(p => new
                {
                    p.Id,
                    p.Command,
                    installed = launchProblems[p.Id] is null,
                    problem = launchProblems[p.Id],
                    fix = profileFixes[p.Id],
                }),
                uninstalledProfiles = missing,
                agentsMissingFromUserCopy = drift.Missing,
                agentsDivergentFromPackage = drift.Divergent,
                clients,
                problems,
                warnings,
                findings,
            });
        }
        else
        {
            Console.Write(report.ToString());
        }

        return problems == 0 ? ExitCode.Ok : ExitCode.Error;
    }

    // ---- helpers ------------------------------------------------------------

    /// <summary>
    /// Test seam. Argument-to-request mapping is where flags go silently missing
    /// — chaining and claims were absent here for a whole release — and running
    /// a real sub-agent is far too blunt an instrument to catch that.
    /// </summary>
    internal static SpawnRequest? BuildSpawnRequestForTest(CliArgs args, string workdir, out string? error) =>
        BuildSpawnRequest(args, workdir, out error);

    private static SpawnRequest? BuildSpawnRequest(CliArgs args, string workdir, out string? error)
    {
        error = null;

        var profile = args.GetAny("agent", "profile");
        if (string.IsNullOrWhiteSpace(profile))
        {
            error = "--agent is required (see 'jaravi-mcp agents')";
            return null;
        }

        var objective = args.Get("objective");
        var task = args.Get("task") ?? args.Positional(0);
        if (string.IsNullOrWhiteSpace(task) && string.IsNullOrWhiteSpace(objective))
        {
            error = "--task is required (the instruction for the sub-agent)";
            return null;
        }

        return new SpawnRequest
        {
            ProfileId = profile,
            Workdir = workdir,
            // A structured brief renders a deterministic prompt; free-text --task
            // stays first-class because that is what a shell caller reaches for.
            Brief = objective is null ? null : new TaskBrief
            {
                Objective = objective,
                Context = args.Get("context"),
                Constraints = SplitList(args.Get("constraints")),
                Deliverables = SplitList(args.Get("deliverables")),
            },
            Task = task,
            Unattended = !args.Has("attended"),
            // 0: the engine's Engine:DefaultTimeoutSeconds (the server's, when attached).
            TimeoutSec = args.GetInt("timeout", 0),
            Labels = SplitList(args.Get("labels")),
            // Chaining and the claim registry existed only over MCP, which made the
            // instructions wrong for half their readers: they tell an agent to chain
            // with inputFromSessionId, and a shell-only agent could not. Same defect
            // class as having no CLI at all — the capability was real and off the
            // surface the caller was looking at.
            InputFrom = BuildPipelineInput(args),
            Claims = SplitList(args.Get("claims")),
            OnConflict = ParseEnum<ConflictPolicy>(args.Get("on-conflict"), ConflictPolicy.Reject, "--on-conflict"),
        };
    }

    /// <summary>
    /// The engine feeds a bounded excerpt of a finished session into the next one,
    /// so the intermediate output never passes through the caller. That is the
    /// whole point, so the CLI must not make the caller paste it by hand.
    /// </summary>
    private static PipelineInput? BuildPipelineInput(CliArgs args)
    {
        var sourceId = args.GetAny("input-from", "input-from-session");
        if (string.IsNullOrWhiteSpace(sourceId)) return null;

        return new PipelineInput
        {
            SessionId = sourceId,
            Kind = ParseEnum<PipelineInputKind>(args.Get("input-kind"), PipelineInputKind.Summary, "--input-kind"),
            TailLines = args.GetInt("input-tail", 40),
            Grep = args.Get("input-grep"),
        };
    }

    /// <summary>
    /// Names the valid values on a bad one. Silently falling back to the default
    /// would let "--on-conflict quue" queue nothing and reject a spawn the caller
    /// believed was parked.
    /// </summary>
    private static T ParseEnum<T>(string? value, T fallback, string option) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (Enum.TryParse<T>(value, ignoreCase: true, out var parsed)) return parsed;

        throw new JaraviException(
            $"{option} must be one of: {string.Join(", ", Enum.GetNames<T>().Select(n => n.ToLowerInvariant()))}"
            + $" (got '{value}').");
    }

    private static IReadOnlyList<string> SplitList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string ResolveWorkdir(CliArgs args) =>
        Path.GetFullPath(args.Get("workdir") ?? Directory.GetCurrentDirectory());

    private static string? RequireId(CliArgs args, string verb)
    {
        var id = args.Positional(0) ?? args.Get("session");
        if (!string.IsNullOrWhiteSpace(id)) return id;

        Usage($"'{verb}' needs a session id: jaravi-mcp {verb} <sessionId>");
        return null;
    }

    private static async Task TryKillAsync(IJaraviClient client, string sessionId, CancellationToken ct)
    {
        try { await client.KillAsync(sessionId, ct); }
        catch (JaraviException) { /* already terminal — nothing left to stop */ }
    }

    /// <summary>
    /// Status and errors go to stderr, the sub-agent's own output to stdout, so
    /// piping a command gives the result and nothing else.
    /// </summary>
    private static void PrintSummary(SessionSummary summary)
    {
        Console.Error.WriteLine($"  {summary.SessionId}  {summary.State.ToString().ToLowerInvariant()}"
            + (summary.ExitCode is { } code ? $"  exit {code}" : "")
            + (summary.DurationSeconds is { } seconds ? $"  {seconds:F1}s" : "")
            + $"  {summary.TotalLogLines} lines");

        foreach (var line in summary.ErrorLines)
            Console.Error.WriteLine($"  ! {line}");

        foreach (var line in summary.TailLines)
            Console.WriteLine(line);
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..(max - 1)] + "…";
    }

    /// <summary>
    /// Prints and nothing else. It deliberately does NOT return an exit code: when
    /// it did, every --json command reported success even for a sub-agent that had
    /// exited non-zero — silently breaking the exit-code contract in exactly the
    /// mode a scripted caller relies on most. Each command decides its code once,
    /// and both output formats then report the same thing.
    /// </summary>
    private static void Json(object payload) =>
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload, JaraviJson.Options));

    private static int Usage(string message)
    {
        Console.Error.WriteLine($"jaravi: {message}");
        Console.Error.WriteLine("Run 'jaravi-mcp --help' for the full command list.");
        return ExitCode.Usage;
    }

    /// <param name="Installed">The client's CLI is on PATH here.</param>
    /// <param name="Registered">Its config already carries a Jaravi entry.</param>
    internal sealed record ClientState(string Id, bool Installed, bool Registered, string? ConfigPath);

    /// <summary>
    /// User-scope only, deliberately: that is the scope 'install' writes by default,
    /// so the two commands report on the same file and cannot contradict each other.
    /// </summary>
    internal static IReadOnlyList<ClientState> ProbeClients()
    {
        var home = ClientCatalog.HomeDirectory;
        return [.. ClientCatalog.All.Select(client =>
        {
            var path = client.Resolve(home, client.UserConfigRelative);
            var content = path is not null && File.Exists(path) ? SafeRead(path) : null;
            return new ClientState(client.Id, IsOnPath(client.Command),
                McpConfigWriter.IsRegistered(content, client), path);
        })];
    }

    /// <summary>A config we cannot read is a config we cannot confirm — never a crash.</summary>
    private static string? SafeRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// What a profile needs on disk that is not there, or null when it can launch.
    ///
    /// The command alone is not enough. Profiles that run "node &lt;entry.js&gt;"
    /// always passed the PATH check — node is installed — and then died at spawn
    /// with MODULE_NOT_FOUND because the entry script was not where the profile
    /// said. Measured on Linux with the shipped registry: six profiles reported
    /// "ok" by doctor, every one of them unlaunchable. So an absolute path in the
    /// first argument (the script an interpreter would run) has to exist too.
    /// </summary>
    /// <summary>The interpreter script a profile names that is not on disk, or null.</summary>
    private static string? MissingScript(AgentProfile profile)
    {
        var script = profile.Args.Count > 0 ? profile.Args[0] : null;
        return IsOnPath(profile.Command) && script is not null && Path.IsPathFullyQualified(script) && !Path.Exists(script)
            ? script
            : null;
    }

    internal static string? MissingLaunchTarget(AgentProfile profile)
    {
        if (!IsOnPath(profile.Command))
            return Path.IsPathRooted(profile.Command)
                ? $"'{profile.Command}' does not exist."
                : $"'{profile.Command}' is not on PATH.";

        var script = profile.Args.Count > 0 ? profile.Args[0] : null;
        if (script is not null && Path.IsPathFullyQualified(script) && !Path.Exists(script))
            return $"'{profile.Command}' is installed, but the script it would run does not exist: {script}";

        return null;
    }

    /// <summary>
    /// Best-effort PATH probe so 'agents' and 'doctor' can flag a profile whose CLI
    /// is not installed. Without it that failure only surfaces as a cryptic spawn
    /// error, minutes into a delegation the caller believed was underway.
    /// </summary>
    internal static bool IsOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (Path.IsPathRooted(command)) return File.Exists(command);

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim();
            if (dir.Length == 0) continue;

            try
            {
                // A command written with its own extension ("cmd.exe") needs the
                // bare check too, not just PATHEXT combinations.
                if (File.Exists(Path.Combine(dir, command))) return true;
                foreach (var ext in extensions)
                    if (File.Exists(Path.Combine(dir, command + ext))) return true;
            }
            catch (ArgumentException) { /* malformed PATH entry — skip it */ }
        }

        return false;
    }
}
