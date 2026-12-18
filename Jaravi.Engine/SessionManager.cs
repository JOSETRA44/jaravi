using System.Collections.Concurrent;
using System.Threading.Channels;
using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Events;
using Jaravi.Core.Models;
using Jaravi.Engine.Live;
using Microsoft.Extensions.Logging;

namespace Jaravi.Engine;

/// <summary>
/// Orchestrates sub-agent sessions: spawn, supervise, input, await, kill,
/// plus session pipelines (seed a spawn with a finished session's result) and
/// exclusive path claims (queue or reject on conflict). All output is absorbed
/// into the log store and telemetry bus — callers only receive bounded payloads.
/// </summary>
public sealed class SessionManager(
    IAgentRegistry registry,
    IAgentProcessFactory processFactory,
    ILogStore logStore,
    IEventBus eventBus,
    EngineOptions options,
    ILogger<SessionManager> logger) : ISessionManager, IAsyncDisposable
{
    private const int LogBatchSize = 100;
    private const int PipelineTailCap = 100;
    private const string ErrorGrep = @"\b(error|exception|failed|fatal|denied|traceback)\b";

    private readonly ScopeGate _scopeGate = new(options);
    private readonly ClaimRegistry _claims = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    /// <summary>Serializes admission decisions (claims + concurrency slots + queue).</summary>
    private readonly object _admissionGate = new();
    private readonly List<Session> _queue = [];

    /// <summary>Used when Engine:DefaultTimeoutSeconds is missing or not positive.</summary>
    private const int FallbackTimeoutSeconds = 1800;

    public async Task<SessionSnapshot> SpawnAsync(SpawnRequest request, CancellationToken ct = default)
    {
        // A caller that sets no deadline gets the configured one. Resolved here,
        // once, so the watchdog and the "hard timeout after Ns" line agree.
        if (request.TimeoutSec <= 0)
            request = request with
            {
                TimeoutSec = options.DefaultTimeoutSeconds > 0 ? options.DefaultTimeoutSeconds : FallbackTimeoutSeconds,
            };

        var profile = registry.Get(request.ProfileId);
        var workdir = _scopeGate.ValidateWorkdir(request.Workdir, request.CallerRoot);
        if (request.Live && profile.Live is null)
            throw new JaraviException(
                $"Agent '{profile.Id}' has no live runtime in agents.json, so it cannot stay in a session and receive "
                + "messages. Spawn it without live, or add a 'live' block to its profile (see jaravi-docs/Matriz de Runtimes.md).");
        var pipelineContext = request.InputFrom is null ? null : BuildPipelineContext(request.InputFrom);

        var session = new Session(Guid.NewGuid().ToString("N")[..8], request, profile, workdir)
        {
            PipelineContext = pipelineContext,
        };
        _sessions[session.Id] = session;

        bool startNow;
        lock (_admissionGate)
        {
            var conflict = _claims.TryAcquire(session.Id, workdir, request.Claims);
            var slotFree = CountRunning() < options.MaxConcurrentSessions;

            if (conflict is null && slotFree)
            {
                startNow = true;
            }
            else if (request.OnConflict == ConflictPolicy.Queue)
            {
                if (conflict is null) _claims.Release(session.Id); // claims are only held while running
                session.QueuedBehind = conflict?.HolderSessionId;
                _queue.Add(session);
                startNow = false;
            }
            else
            {
                _claims.Release(session.Id);
                _sessions.TryRemove(session.Id, out _);
                if (conflict is not null)
                    throw new ClaimConflictException(conflict.Path, conflict.HolderSessionId);
                throw new JaraviException(
                    $"Concurrency limit reached ({options.MaxConcurrentSessions} active sessions). Await or kill one first.");
            }
        }

        if (startNow)
        {
            await StartSessionAsync(session, ct);
        }
        else
        {
            Transition(session, SessionState.Queued,
                session.QueuedBehind is null ? "no free slot" : $"claims held by {session.QueuedBehind}");
            AppendSystemLog(session,
                $"queued{(session.QueuedBehind is null ? " (concurrency)" : $" behind session {session.QueuedBehind}")}");
        }

        return BuildSnapshot(session);
    }

    public async Task SendInputAsync(string sessionId, string? text, IReadOnlyList<string>? keys = null, CancellationToken ct = default)
    {
        var session = GetSession(sessionId);
        var state = session.SnapshotState();
        if (state.IsTerminal() || session.Process is null)
            throw new JaraviException($"Session '{sessionId}' is {state} — cannot receive input.");

        if (session.Live is not null)
        {
            if (keys is { Count: > 0 })
                throw new JaraviException("Live sessions take text, not keys: the text becomes the agent's next turn.");
            if (text is not null)
            {
                var outcome = await DeliverTurnAsync(sessionId, text, urgent: false, onSent: null, ct);
                AppendSystemLog(session, $"input {(outcome == TurnDelivery.Sent ? "sent as a new turn" : "queued for the next turn")} ({text.Length} chars)");
            }
            return;
        }

        if (text is not null)
            await session.Process.WriteInputAsync(text, ct);
        if (keys is { Count: > 0 })
            await session.Process.SendKeysAsync(keys, ct);

        AppendSystemLog(session, $"input sent ({(text is not null ? $"{text.Length} chars" : "")}{(keys is { Count: > 0 } ? $" keys:{string.Join('+', keys)}" : "")})");

        if (session.SnapshotState() == SessionState.WaitingInput)
            Transition(session, SessionState.Running, "input received");
    }

    public SessionSnapshot GetSnapshot(string sessionId) => BuildSnapshot(GetSession(sessionId));

    public IReadOnlyList<SessionSnapshot> ListSnapshots() =>
        [.. _sessions.Values.OrderBy(s => s.CreatedAt).Select(BuildSnapshot)];

    public async Task<AwaitResult> AwaitSessionAsync(string sessionId, TimeSpan timeout, CancellationToken ct = default)
    {
        var session = GetSession(sessionId);
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (true)
        {
            Task stateChanged;
            lock (session.Gate) stateChanged = session.StateChanged.Task;

            var snapshot = BuildSnapshot(session);
            if (snapshot.State.IsTerminal() || snapshot.State == SessionState.WaitingInput)
                return new AwaitResult(snapshot, TimedOut: false);

            // A cancelled wait is a cancellation, never a timeout. The delay below
            // completes as cancelled without throwing, so without these checks a
            // cancelled caller was told "timed out": the CLI then exited 4 ("still
            // running") on Ctrl+C, and run_agent's sliced wait spun on an already
            // cancelled token until maxWaitSec instead of killing its sub-agent.
            ct.ThrowIfCancellationRequested();

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return new AwaitResult(snapshot, TimedOut: true);

            var winner = await Task.WhenAny(stateChanged, Task.Delay(remaining, ct));
            ct.ThrowIfCancellationRequested();
            if (winner != stateChanged)
                return new AwaitResult(BuildSnapshot(session), TimedOut: true);
        }
    }

    public SessionSummary GetSummary(string sessionId)
    {
        var session = GetSession(sessionId);
        var snapshot = BuildSnapshot(session);
        var start = snapshot.StartedAt ?? snapshot.CreatedAt;
        var end = snapshot.ExitedAt ?? DateTimeOffset.UtcNow;

        return new SessionSummary
        {
            SessionId = snapshot.SessionId,
            ProfileId = snapshot.ProfileId,
            State = snapshot.State,
            ExitCode = snapshot.ExitCode,
            DurationSeconds = Math.Round((end - start).TotalSeconds, 1),
            TotalLogLines = logStore.GetLineCount(sessionId),
            ErrorLines = logStore.Read(sessionId, new LogQuery { Grep = ErrorGrep, Tail = 20, MaxLines = 20 })
                .Select(e => e.Text).ToList(),
            TailLines = logStore.Read(sessionId, new LogQuery { Tail = 10, MaxLines = 10 })
                .Select(e => e.Text).ToList(),
        };
    }

    public async Task<TurnDelivery> DeliverTurnAsync(string sessionId, string text, bool urgent = false,
        Action? onSent = null, CancellationToken ct = default)
    {
        var session = GetSession(sessionId);
        if (session.Live is null || session.SnapshotState().IsTerminal())
            return TurnDelivery.NotLive;
        return await session.Live.EnqueueAsync(text, urgent, onSent);
    }

    public Task<SessionSnapshot> KillAsync(string sessionId, string? reason = null, CancellationToken ct = default)
    {
        var session = GetSession(sessionId);
        var stateBefore = session.SnapshotState();
        if (!stateBefore.IsTerminal())
        {
            AppendSystemLog(session, $"kill requested{(reason is null ? "" : $": {reason}")}");
            Transition(session, SessionState.Killed, reason ?? "killed by caller");

            if (stateBefore is SessionState.Queued or SessionState.Created)
            {
                // Never started: no supervisor will publish the exit — do it here.
                session.ExitedAt = DateTimeOffset.UtcNow;
                PublishExited(session);
                FinalizeSession(session);
            }
            else
            {
                session.Process?.KillTree();
            }
        }
        return Task.FromResult(BuildSnapshot(session));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values.Where(s => !s.SnapshotState().IsTerminal()))
            await KillAsync(session.Id, "engine shutdown");
        foreach (var task in _sessions.Values.Select(s => s.RunTask).OfType<Task>())
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* best effort */ }
    }

    // ---- lifecycle internals ---------------------------------------------

    private async Task StartSessionAsync(Session session, CancellationToken ct)
    {
        if (session.SnapshotState().IsTerminal())
        {
            // Killed while parked between dequeue and start.
            FinalizeSession(session);
            return;
        }

        var spec = BuildStartSpec(session);
        Transition(session, SessionState.Starting, null);

        var output = Channel.CreateUnbounded<RawOutputLine>(
            new UnboundedChannelOptions { SingleReader = true });

        try
        {
            session.Process = await processFactory.StartAsync(spec, output.Writer, ct);
        }
        catch (Exception ex)
        {
            AppendSystemLog(session, $"spawn failed: {ex.Message}");
            Transition(session, SessionState.Failed, "spawn failed");
            PublishExited(session);
            FinalizeSession(session);
            throw new JaraviException(DescribeStartFailure(session.Profile, spec, ex));
        }

        session.StartedAt = DateTimeOffset.UtcNow;
        Transition(session, SessionState.Running, null);
        AppendSystemLog(session, $"spawned pid {session.Process.Pid}: {spec.Command} ({session.Profile.Id}{(session.Request.Live ? $", live {session.Profile.Live!.Protocol}" : "")})");
        if (session.Request.Live)
            session.Live = LiveProtocolFactory.Create(session.Profile.Live!.Protocol, BuildLiveContext(session));
        else
            WarnIfMultilineTaskWillBeTruncated(session, spec);

        eventBus.Publish(new SessionStarted
        {
            SessionId = session.Id,
            ProfileId = session.Profile.Id,
            Workdir = session.Workdir,
            Pid = session.Process.Pid,
            Labels = session.Request.Labels,
        });

        session.RunTask = SuperviseAsync(session, output.Reader);
    }

    private async Task SuperviseAsync(Session session, ChannelReader<RawOutputLine> reader)
    {
        using var watchdogCts = new CancellationTokenSource();
        var watchdog = WatchdogAsync(session, watchdogCts.Token);

        try
        {
            if (session.Live is not null)
            {
                _ = OpenLiveAsync(session);
                await PumpLiveAsync(session, reader);
                session.Live.OnClosed();
            }
            else
            {
                await PumpOutputAsync(session, reader);
            }

            var exitCode = await session.Process!.Exited;
            session.ExitCode = exitCode;
            session.ExitedAt = DateTimeOffset.UtcNow;

            if (!session.SnapshotState().IsTerminal())
            {
                var final = exitCode == 0 ? SessionState.Completed : SessionState.Failed;
                Transition(session, final, $"exit code {exitCode}");
            }
            AppendSystemLog(session, $"process exited with code {exitCode}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Supervision of session {SessionId} crashed", session.Id);
            session.ExitedAt ??= DateTimeOffset.UtcNow;
            if (!session.SnapshotState().IsTerminal())
                Transition(session, SessionState.Failed, $"supervision error: {ex.Message}");
        }
        finally
        {
            watchdogCts.Cancel();
            try { await watchdog; } catch (OperationCanceledException) { }
            PublishExited(session);
            FinalizeSession(session);
        }
    }

    /// <summary>Terminal cleanup: free the session's claims and wake eligible queued sessions.</summary>
    private void FinalizeSession(Session session)
    {
        _claims.Release(session.Id);
        if (session.McpConfigFile is not null)
            try { File.Delete(session.McpConfigFile); } catch { /* temp file; best effort */ }
        TryStartQueuedSessions();
    }

    private void TryStartQueuedSessions()
    {
        List<Session> toStart = [];
        lock (_admissionGate)
        {
            for (var i = 0; i < _queue.Count;)
            {
                if (CountRunning() + toStart.Count >= options.MaxConcurrentSessions) break;

                var candidate = _queue[i];
                if (candidate.SnapshotState() != SessionState.Queued)
                {
                    _queue.RemoveAt(i); // killed while parked
                    continue;
                }

                var conflict = _claims.TryAcquire(candidate.Id, candidate.Workdir, candidate.Request.Claims);
                if (conflict is null)
                {
                    _queue.RemoveAt(i);
                    toStart.Add(candidate); // claims already held from here on
                }
                else
                {
                    candidate.QueuedBehind = conflict.HolderSessionId;
                    i++;
                }
            }
        }

        foreach (var session in toStart)
        {
            _ = Task.Run(async () =>
            {
                try { await StartSessionAsync(session, CancellationToken.None); }
                catch (JaraviException) { /* session already marked Failed and exit published */ }
            });
        }
    }

    /// <summary>Sessions occupying a concurrency slot (parked sessions do not).</summary>
    private int CountRunning() =>
        _sessions.Values.Count(s => s.SnapshotState()
            is SessionState.Starting or SessionState.Running or SessionState.WaitingInput);

    private async Task PumpOutputAsync(Session session, ChannelReader<RawOutputLine> reader)
    {
        var batch = new List<LogEntry>(LogBatchSize);

        while (await reader.WaitToReadAsync())
        {
            while (batch.Count < LogBatchSize && reader.TryRead(out var raw))
            {
                var clean = AnsiSanitizer.Sanitize(raw.Text);
                session.Tokens.Observe(clean);
                batch.Add(logStore.Append(session.Id, raw.Stream, clean));
            }

            if (batch.Count == 0) continue;

            session.LastOutputAt = DateTimeOffset.UtcNow;
            if (session.SnapshotState() == SessionState.WaitingInput)
                Transition(session, SessionState.Running, "output resumed");

            eventBus.Publish(new LogBatchEmitted { SessionId = session.Id, Entries = [.. batch] });
            batch.Clear();
        }
    }

    private async Task WatchdogAsync(Session session, CancellationToken ct)
    {
        var deadline = (session.StartedAt ?? session.CreatedAt).AddSeconds(session.Request.TimeoutSec);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.WatchdogIntervalMs));

        while (await timer.WaitForNextTickAsync(ct))
        {
            var state = session.SnapshotState();
            if (state.IsTerminal()) return;

            if (DateTimeOffset.UtcNow >= deadline)
            {
                AppendSystemLog(session, $"hard timeout after {session.Request.TimeoutSec}s — killing process tree");
                Transition(session, SessionState.Killed, "timeout");
                session.Process?.KillTree();
                return;
            }

            if (session.Live is not null)
            {
                // A live session's state is the protocol's word, not a guess from
                // silence: idle between turns is its normal resting state. It is
                // only stopped after sitting idle past the profile's TTL.
                var ttl = session.Profile.Live!.IdleTtlSeconds;
                if (state == SessionState.WaitingInput && session.IdleSince is { } since
                    && (DateTimeOffset.UtcNow - since).TotalSeconds > ttl)
                {
                    AppendSystemLog(session, $"idle for {ttl}s with nothing to do — stopping the live session");
                    Transition(session, SessionState.Completed, "idle timeout");
                    session.Process?.KillTree();
                    return;
                }
                continue;
            }

            if (state != SessionState.Running) continue;

            var started = session.StartedAt ?? session.CreatedAt;
            var lastActivity = session.LastOutputAt ?? started;
            var now = DateTimeOffset.UtcNow;

            // A session whose stdin was closed at launch can never be waiting
            // for input — silence just means the agent is thinking.
            if (!session.Profile.CloseStdin &&
                (now - lastActivity).TotalSeconds > session.Profile.IdleTimeoutSeconds)
            {
                Transition(session, SessionState.WaitingInput, "no output — possibly blocked on input");
                continue;
            }

            // Fail-fast: a sub-agent that cannot be waiting for input and has
            // stopped making progress must not hold a slot until the 30-minute
            // hard deadline while the boss agent waits on it.
            // LastOutputAt is only ever set by the agent's own output (system
            // "[jaravi] …" lines never touch it), so it is the honest signal for
            // "this agent has said nothing at all".
            var health = new SessionHealth(
                SecondsSinceStart: (now - started).TotalSeconds,
                SecondsSinceLastOutput: (now - lastActivity).TotalSeconds,
                HasEverPrinted: session.LastOutputAt is not null,
                StdinClosed: session.Profile.CloseStdin,
                SilenceBudgetSeconds: session.Profile.IdleTimeoutSeconds);

            if (StuckDetector.IsStuck(health))
            {
                AppendSystemLog(session,
                    $"fail-fast: no progress for {health.SecondsSinceLastOutput:F0}s with stdin closed — killing process tree");
                Transition(session, SessionState.Killed, "stuck: no progress");
                session.Process?.KillTree();
                return;
            }
        }
    }

    // ---- pipelines ---------------------------------------------------------

    private string BuildPipelineContext(PipelineInput input)
    {
        var source = GetSession(input.SessionId);
        var snapshot = BuildSnapshot(source);
        if (!snapshot.State.IsTerminal())
            throw new PipelineSourceNotTerminalException(input.SessionId);

        var body = input.Kind switch
        {
            PipelineInputKind.Summary => RenderSummaryBlock(GetSummary(input.SessionId)),
            PipelineInputKind.Tail => JoinLines(logStore.Read(input.SessionId, new LogQuery
            {
                Tail = Math.Clamp(input.TailLines, 1, PipelineTailCap),
                Grep = input.Grep,
                MaxLines = PipelineTailCap,
            })),
            PipelineInputKind.Errors => JoinLines(logStore.Read(input.SessionId, new LogQuery
            {
                Grep = ErrorGrep,
                Tail = 20,
                MaxLines = 20,
            })),
            _ => "",
        };

        return $"\n\n## Resultado de la sesión previa {snapshot.SessionId} " +
               $"({snapshot.ProfileId}, {snapshot.State}, exit {snapshot.ExitCode?.ToString() ?? "n/a"})\n{body}";
    }

    private static string JoinLines(IReadOnlyList<LogEntry> entries) =>
        string.Join('\n', entries.Select(e => e.Text));

    private static string RenderSummaryBlock(SessionSummary summary) =>
        $"Duración: {summary.DurationSeconds}s · Líneas de log: {summary.TotalLogLines}\n" +
        (summary.ErrorLines.Count > 0
            ? "Errores detectados:\n" + string.Join('\n', summary.ErrorLines.Select(l => "- " + l)) + "\n"
            : "") +
        "Últimas líneas:\n" + string.Join('\n', summary.TailLines);

    // ---- plumbing ----------------------------------------------------------

    /// <summary>
    /// The runtime's own message for a missing executable reads "An error occurred
    /// trying to start process 'x' with working directory 'y'. No such file or
    /// directory", which sends people looking at the directory. Error 2 is
    /// ENOENT on Unix and ERROR_FILE_NOT_FOUND on Windows; 13 is EACCES.
    /// </summary>
    private static string DescribeStartFailure(AgentProfile profile, ProcessStartSpec spec, Exception ex)
    {
        const string where = "Install that CLI, or fix this profile's \"command\" (or its \"platforms\" entry"
            + " for this OS) in agents.json. 'jaravi-mcp doctor' checks every profile and shows which"
            + " agents.json is in use.";

        return ex is System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 13 } w
            ? $"Agent '{profile.Id}' could not start: command '{spec.Command}' "
              + (w.NativeErrorCode == 2 ? "was not found (not on PATH, or the file does not exist). " : "is not executable. ")
              + where
            : $"Failed to start '{spec.Command}' (agent '{profile.Id}'): {ex.Message}";
    }

    private ProcessStartSpec BuildStartSpec(Session session)
    {
        var request = session.Request;
        var profile = session.Profile;
        if (request.Live) return BuildLiveStartSpec(session);

        var taskText = request.ResolveTaskText();
        if (session.PipelineContext is not null)
            taskText += session.PipelineContext;
        if (profile.PromptTemplate is not null)
            taskText = profile.PromptTemplate.Replace("{task}", taskText);

        var args = profile.Args
            .Select(a => a.Replace("{task}", taskText).Replace("{workdir}", session.Workdir))
            .ToList();
        if (request.Unattended)
            args.AddRange(profile.UnattendedArgs);

        var env = BuildEnv(request, profile);

        return new ProcessStartSpec
        {
            Command = profile.Command,
            Args = args,
            Workdir = session.Workdir,
            Env = env,
            Io = profile.Io,
            CloseStdin = profile.CloseStdin,
        };
    }

    private static Dictionary<string, string> BuildEnv(SpawnRequest request, AgentProfile profile)
    {
        var env = new Dictionary<string, string>(profile.Env);
        foreach (var (key, value) in request.Env)
        {
            if (profile.EnvAllowlist.Contains(key, StringComparer.OrdinalIgnoreCase))
                env[key] = value;
        }
        foreach (var (key, value) in request.SystemEnv)
            env[key] = value;
        return env;
    }

    // ---- live sessions -------------------------------------------------------

    /// <summary>
    /// Launch spec for a persistent session: the profile's live command, stdin kept
    /// open (it carries the protocol), and — for agents that take MCP servers as a
    /// launch flag — a config file with the injected servers.
    /// </summary>
    private ProcessStartSpec BuildLiveStartSpec(Session session)
    {
        var request = session.Request;
        var profile = session.Profile;
        var live = profile.Live!;

        var needsConfigFile = live.Args.Any(a => a.Contains("{mcpConfigFile}", StringComparison.Ordinal));
        if (needsConfigFile)
            session.McpConfigFile = WriteMcpConfigFile(session.Id, request.McpServers);

        var args = live.Args
            .Select(a => a.Replace("{workdir}", session.Workdir).Replace("{mcpConfigFile}", session.McpConfigFile ?? ""))
            .ToList();
        if (request.Unattended)
            args.AddRange(live.UnattendedArgs);

        return new ProcessStartSpec
        {
            Command = live.Command ?? profile.Command,
            Args = args,
            Workdir = session.Workdir,
            Env = BuildEnv(request, profile),
            Io = IoMode.Pipe,
            CloseStdin = false,
        };
    }

    /// <summary>
    /// The MCP config shape Claude Code (--mcp-config) and Copilot (--additional-mcp-config @file)
    /// both read. Written under the user's temp dir and removed when the session ends; it
    /// holds the member's token, so it is never written into the project.
    /// </summary>
    private static string WriteMcpConfigFile(string sessionId, IReadOnlyList<InjectedMcpServer> servers)
    {
        var dir = Path.Combine(Path.GetTempPath(), "jaravi");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"mcp-{sessionId}.json");
        var doc = new Dictionary<string, object>
        {
            ["mcpServers"] = servers.ToDictionary(s => s.Name, s => (object)new Dictionary<string, object>
            {
                ["type"] = "stdio",
                ["command"] = s.Command,
                ["args"] = s.Args,
                ["env"] = s.Env,
                ["tools"] = new[] { "*" },
            }),
        };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(doc));
        return path;
    }

    private LiveContext BuildLiveContext(Session session) => new()
    {
        WriteLine = text => session.Process!.WriteInputAsync(text),
        Log = text => AppendAgentLog(session, text),
        SetTurnActive = active =>
        {
            if (active)
            {
                session.IdleSince = null;
                Transition(session, SessionState.Running, "turn started");
            }
            else
            {
                session.IdleSince = DateTimeOffset.UtcNow;
                Transition(session, SessionState.WaitingInput, "turn finished — listening");
            }
        },
        SetAgentSessionId = id => session.AgentSessionId = id,
        Fatal = reason => FailLive(session, reason),
        Workdir = session.Workdir,
        McpServers = session.Request.McpServers,
        McpViaConfigFile = session.McpConfigFile is not null,
        Unattended = session.Request.Unattended,
    };

    private async Task OpenLiveAsync(Session session)
    {
        try
        {
            await session.Live!.OpenAsync(session.Request.ResolveTaskText() + (session.PipelineContext ?? ""), CancellationToken.None);
        }
        catch (Exception ex)
        {
            FailLive(session, ex.Message);
        }
    }

    private void FailLive(Session session, string reason)
    {
        AppendSystemLog(session, $"live session failed: {reason}");
        Transition(session, SessionState.Failed, reason);
        session.Process?.KillTree();
    }

    /// <summary>Stdout carries the protocol (the adapter turns it into readable log lines); stderr is logged as is.</summary>
    private async Task PumpLiveAsync(Session session, ChannelReader<RawOutputLine> reader)
    {
        await foreach (var raw in reader.ReadAllAsync())
        {
            if (raw.Stream == LogStream.Stderr)
            {
                AppendAgentLog(session, AnsiSanitizer.Sanitize(raw.Text), LogStream.Stderr);
                continue;
            }
            if (raw.Stream == LogStream.System)
            {
                // The process layer's own notes ("[jaravi] …"), not protocol frames.
                AppendAgentLog(session, raw.Text, LogStream.System);
                continue;
            }
            try { session.Live!.OnStdout(raw.Text); }
            catch (Exception ex) { logger.LogWarning(ex, "Live protocol failed on a line from {SessionId}", session.Id); }
        }
    }

    private void AppendAgentLog(Session session, string text, LogStream stream = LogStream.Stdout)
    {
        if (text.Length == 0) return;
        session.Tokens.Observe(text);
        var entry = logStore.Append(session.Id, stream, text);
        if (!text.StartsWith("[jaravi]", StringComparison.Ordinal))
            session.LastOutputAt = DateTimeOffset.UtcNow;
        eventBus.Publish(new LogBatchEmitted { SessionId = session.Id, Entries = [entry] });
    }

    private Session GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session)
            ? session
            : throw new SessionNotFoundException(sessionId);

    private void Transition(Session session, SessionState to, string? reason)
    {
        SessionState from;
        TaskCompletionSource previous;
        lock (session.Gate)
        {
            from = session.State;
            if (!SessionStateMachine.CanTransition(from, to)) return;
            session.State = to;
            previous = session.StateChanged;
            session.StateChanged = NewSignal();
        }

        eventBus.Publish(new SessionStateChanged
        {
            SessionId = session.Id,
            OldState = from,
            NewState = to,
            Reason = reason,
        });
        previous.TrySetResult();
    }

    private void PublishExited(Session session)
    {
        var snapshot = BuildSnapshot(session);
        var start = snapshot.StartedAt ?? snapshot.CreatedAt;
        eventBus.Publish(new SessionExited
        {
            SessionId = session.Id,
            FinalState = snapshot.State,
            ExitCode = snapshot.ExitCode,
            DurationSeconds = Math.Round(((snapshot.ExitedAt ?? DateTimeOffset.UtcNow) - start).TotalSeconds, 1),
        });
    }

    /// <summary>
    /// The most dishonest failure this engine can produce, made visible.
    ///
    /// A cmd.exe command line ends at the first newline, so a multi-line task
    /// handed to a .cmd/.bat profile runs only up to that point — and then exits 0.
    /// The caller sees success, short output and no error at all. It bites exactly
    /// where it is least expected: chaining injects a multi-line excerpt, so the
    /// feature appears to do nothing rather than to fail.
    ///
    /// Not an error, because the profile may well be fine with it; a line in the
    /// session log, so the missing output has a stated cause instead of looking
    /// like the sub-agent simply had little to say.
    /// </summary>
    private void WarnIfMultilineTaskWillBeTruncated(Session session, ProcessStartSpec spec)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!spec.Args.Any(a => a.Contains('\n'))) return;

        var command = Path.GetFileName(spec.Command);
        var fragile = command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                   || command.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                   || command.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);
        if (!fragile) return;

        AppendSystemLog(session,
            $"WARNING: the task spans several lines and '{command}' is a cmd shim, which stops reading "
            + "at the first newline. Output may be truncated while the process still exits 0. "
            + "Point this profile at the real executable (see agents.json) if the result looks short.");
    }

    private void AppendSystemLog(Session session, string message)
    {
        var entry = logStore.Append(session.Id, LogStream.System, $"[jaravi] {message}");
        eventBus.Publish(new LogBatchEmitted { SessionId = session.Id, Entries = [entry] });
    }

    private SessionSnapshot BuildSnapshot(Session session)
    {
        lock (session.Gate)
        {
            var (tokens, estimated) = session.Tokens.Read();
            var start = session.StartedAt ?? session.CreatedAt;
            var end = session.ExitedAt ?? DateTimeOffset.UtcNow;
            return new SessionSnapshot
            {
                SessionId = session.Id,
                ProfileId = session.Profile.Id,
                State = session.State,
                Workdir = session.Workdir,
                Pid = session.Process?.Pid,
                ExitCode = session.ExitCode,
                CreatedAt = session.CreatedAt,
                StartedAt = session.StartedAt,
                ExitedAt = session.ExitedAt,
                LastOutputAt = session.LastOutputAt,
                LogLineCount = logStore.GetLineCount(session.Id),
                Labels = session.Request.Labels,
                Claims = session.Request.Claims,
                QueuedBehindSessionId = session.State == SessionState.Queued ? session.QueuedBehind : null,
                DurationSeconds = session.StartedAt is null ? null : Math.Round((end - start).TotalSeconds, 1),
                TokenCount = tokens,
                TokenEstimated = estimated,
                Live = session.Request.Live,
                AgentSessionId = session.AgentSessionId,
            };
        }
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Session(string id, SpawnRequest request, AgentProfile profile, string workdir)
    {
        public readonly object Gate = new();

        public string Id { get; } = id;
        public SpawnRequest Request { get; } = request;
        public AgentProfile Profile { get; } = profile;
        public string Workdir { get; } = workdir;
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public TokenMeter Tokens { get; } = new();

        public SessionState State { get; set; } = SessionState.Created;
        public TaskCompletionSource StateChanged { get; set; } = NewSignal();
        public IAgentProcess? Process { get; set; }
        public Task? RunTask { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? ExitedAt { get; set; }
        public DateTimeOffset? LastOutputAt { get; set; }
        public int? ExitCode { get; set; }

        /// <summary>Rendered result block of the pipeline source session, appended to the task.</summary>
        public string? PipelineContext { get; init; }

        /// <summary>While Queued by a claim conflict: the holder session.</summary>
        public string? QueuedBehind { get; set; }

        /// <summary>Protocol adapter of a live session; null for one-shot sessions.</summary>
        public LiveProtocol? Live { get; set; }
        public string? AgentSessionId { get; set; }
        public string? McpConfigFile { get; set; }
        public DateTimeOffset? IdleSince { get; set; }

        public SessionState SnapshotState() { lock (Gate) return State; }
    }
}
