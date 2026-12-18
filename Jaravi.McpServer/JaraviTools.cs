using System.ComponentModel;
using Jaravi.Core;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;
using Jaravi.McpServer.Hub;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Jaravi.McpServer;

/// <summary>
/// The boss agent's remote control. Every tool returns a compact, bounded
/// payload — the raw firehose only ever flows to the Dashboard WebSocket.
/// </summary>
[McpServerToolType]
public sealed class JaraviTools(ISessionManager sessions, IAgentRegistry registry, ILogStore logStore, ICallerContext caller)
{
    [McpServerTool(Name = "list_agents", ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description(
        "Start here: lists the external CLI agents installed on this machine that Jaravi can delegate to, " +
        "with the profile id you pass to run_agent/spawn_agent. Cheap and read-only — call it before " +
        "assuming a given agent is or isn't available.")]
    public object ListAgents() =>
        registry.GetAll().Select(p => new { p.Id, p.Description, p.Command, io = p.Io.ToString().ToLowerInvariant() });

    [McpServerTool(Name = "reload_agents", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false),
     Description(
        "Re-read agents.json so profiles added or edited on disk become usable immediately — no server restart. " +
        "Use this after dropping a new CLI profile into the registry so you can drive it right away. " +
        "A malformed file is rejected and the running catalog is kept intact.")]
    public object ReloadAgents()
    {
        var result = Guard(registry.Reload);
        return new { reloaded = true, result.ProfileCount, profiles = result.ProfileIds, result.Source };
    }

    [McpServerTool(Name = "spawn_agent", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description(
        "Launch an external sub-agent session. Returns the sessionId immediately; use await_session to wait for it. " +
        "Prefer the structured 'brief' over free-text 'task' for deterministic prompts. " +
        "Chain agents with inputFromSessionId (the engine injects the previous terminal session's result into the task). " +
        "Declare 'claims' when parallel sessions may write the same paths; onConflict=queue parks the session until the claim frees.")]
    public async Task<object> SpawnAgent(
        [Description("REQUIRED. Agent profile id, e.g. \"codex\" (see list_agents). Alias: 'profile'")] string? agent = null,
        [Description("Working directory for the sub-agent. Defaults to the server's directory; must be inside an allowed root")] string? workdir = null,
        [Description("Free-text task. Ignored when brief is provided")] string? task = null,
        [Description("Structured task: objective, context, constraints, deliverables, forbidden")] TaskBrief? brief = null,
        [Description("Run fully unattended (injects the profile's non-interactive flags). Default true")] bool unattended = true,
        [Description("Hard deadline in seconds; the process tree is killed when exceeded. 0 or omitted: the server's Engine:DefaultTimeoutSeconds (1800 unless configured)")] int timeoutSec = 0,
        [Description("Extra environment variables (filtered by the profile's allowlist)")] Dictionary<string, string>? env = null,
        [Description("Labels for grouping in the dashboard")] string[]? labels = null,
        [Description("Pipeline: id of a FINISHED session whose result seeds this task")] string? inputFromSessionId = null,
        [Description("What to inject from the source session: summary (default), tail, or errors")] string? inputKind = null,
        [Description("Lines for inputKind=tail (hard cap 100). Default 40")] int inputTailLines = 40,
        [Description("Optional regex filter for inputKind=tail")] string? inputGrep = null,
        [Description("Path globs this session claims exclusively (relative to workdir), e.g. [\"src/Auth/**\"]")] string[]? claims = null,
        [Description("On claim conflict or full slots: reject (default, fails with conflict info) or queue (parks until free)")] string? onConflict = null,
        [Description("Alias of 'agent', kept so callers written against the older schema keep working")] string? profile = null,
        CancellationToken ct = default)
    {
        var request = BuildRequest(ResolveProfileId(agent, profile), ResolveWorkdir(workdir),
            task, brief, unattended, timeoutSec, env, labels,
            inputFromSessionId, inputKind, inputTailLines, inputGrep, claims, onConflict) with { CallerRoot = caller.CallerRoot };
        var snapshot = await Guard(() => sessions.SpawnAsync(request, ct));

        return new
        {
            snapshot.SessionId,
            state = snapshot.State.ToString(),
            snapshot.Pid,
            queuedBehind = snapshot.QueuedBehindSessionId,
        };
    }

    [McpServerTool(Name = "run_agent", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description(
        "Fire-and-collect: spawn a sub-agent, wait up to maxWaitSec, and return a bounded summary in ONE call. " +
        "The token-efficient path for a task that finishes quickly. " +
        "IMPORTANT: this call ALWAYS returns within maxWaitSec (default 90s) — it never hangs. " +
        "If the result says timedOut=true the sub-agent is still running: the session keeps going, " +
        "so call await_session or get_summary with the returned sessionId to collect it. " +
        "Real coding agents often take minutes; for those prefer spawn_agent (returns instantly) + await_session.")]
    public async Task<object> RunAgent(
        [Description("REQUIRED. Agent profile id, e.g. \"codex\" (see list_agents). Alias: 'profile'")] string? agent = null,
        [Description("Working directory for the sub-agent. Defaults to the server's directory; must be inside an allowed root")] string? workdir = null,
        [Description("Free-text task. Ignored when brief is provided")] string? task = null,
        [Description("Structured task: objective, context, constraints, deliverables, forbidden")] TaskBrief? brief = null,
        [Description("Max seconds to block before returning timedOut (the session keeps running). Default 90 — keep it under your MCP client's request timeout")] int maxWaitSec = 90,
        [Description("Run fully unattended (injects the profile's non-interactive flags). Default true")] bool unattended = true,
        [Description("Hard deadline in seconds; the process tree is killed when exceeded. 0 or omitted: the server's Engine:DefaultTimeoutSeconds (1800 unless configured)")] int timeoutSec = 0,
        [Description("Extra environment variables (filtered by the profile's allowlist)")] Dictionary<string, string>? env = null,
        [Description("Labels for grouping in the dashboard")] string[]? labels = null,
        [Description("Pipeline: id of a FINISHED session whose result seeds this task")] string? inputFromSessionId = null,
        [Description("What to inject from the source session: summary (default), tail, or errors")] string? inputKind = null,
        [Description("Lines for inputKind=tail (hard cap 100). Default 40")] int inputTailLines = 40,
        [Description("Optional regex filter for inputKind=tail")] string? inputGrep = null,
        [Description("Path globs this session claims exclusively (relative to workdir)")] string[]? claims = null,
        [Description("On claim conflict or full slots: reject (default) or queue")] string? onConflict = null,
        [Description("Alias of 'agent', kept so callers written against the older schema keep working")] string? profile = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var request = BuildRequest(ResolveProfileId(agent, profile), ResolveWorkdir(workdir),
            task, brief, unattended, timeoutSec, env, labels,
            inputFromSessionId, inputKind, inputTailLines, inputGrep, claims, onConflict) with { CallerRoot = caller.CallerRoot };

        var snapshot = await Guard(() => sessions.SpawnAsync(request, ct));
        progress?.Report(new ProgressNotificationValue
        {
            Progress = 0, Message = $"spawned {snapshot.ProfileId} (pid {snapshot.Pid})",
        });

        AwaitResult awaited;
        try
        {
            // Sliced polling instead of one long AwaitSessionAsync: a client that
            // never hears from the server for 90s often times out on its own side
            // (this is the exact failure an external boss agent hit). Reporting
            // progress every few seconds — a no-op if the client never asked for
            // it — keeps the call alive in clients that reset their timeout on
            // progress, and gives a live view of what the sub-agent is doing.
            awaited = await AwaitWithProgressAsync(snapshot.SessionId, maxWaitSec, progress, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The CALLER cancelled the tool call (not maxWaitSec elapsing — that
            // path returns normally with timedOut:true and deliberately leaves
            // the session running). An abandoned tool call must not abandon the
            // process behind it: best-effort kill with a fresh token, since ct
            // is already cancelled, then let the cancellation propagate.
            try { await sessions.KillAsync(snapshot.SessionId, "run_agent call was cancelled", CancellationToken.None); }
            catch (JaraviException) { /* already terminal — nothing to clean up */ }
            throw;
        }
        var summary = sessions.GetSummary(snapshot.SessionId);
        var waiting = awaited.Snapshot.State == SessionState.WaitingInput;

        // A bare "timedOut: true" left the last external client believing the
        // server had hung. Say plainly that the work continues and what to call.
        var nextStep =
            awaited.TimedOut
                ? $"Still running — this call returned after {maxWaitSec}s, the sub-agent was NOT stopped. "
                  + $"Call await_session(sessionId: \"{summary.SessionId}\") to keep waiting, or get_summary for what it has produced so far."
                : waiting
                    ? $"The sub-agent is waiting for input. Reply with send_input(sessionId: \"{summary.SessionId}\", …) or stop it with kill_agent."
                    : null;

        return new
        {
            summary.SessionId,
            summary.ProfileId,
            state = summary.State.ToString(),
            summary.ExitCode,
            summary.DurationSeconds,
            summary.TotalLogLines,
            timedOut = awaited.TimedOut,
            waiting,
            nextStep,
            summary.ErrorLines,
            summary.TailLines,
        };
    }

    /// <summary>
    /// Waits for a session in bounded slices instead of one long block, reporting
    /// progress after each slice — a no-op when the client never asked for it
    /// (no progressToken), but keeps a heartbeat flowing for clients that reset
    /// their own timeout on progress, which is exactly what silence for 90s cost
    /// us with an external boss agent.
    /// </summary>
    private async Task<AwaitResult> AwaitWithProgressAsync(
        string sessionId, int maxWaitSec, IProgress<ProgressNotificationValue>? progress, CancellationToken ct)
    {
        const int sliceSeconds = 5;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(maxWaitSec);

        while (true)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            var slice = remaining <= TimeSpan.Zero ? TimeSpan.Zero : Min(TimeSpan.FromSeconds(sliceSeconds), remaining);

            var awaited = await Guard(() => sessions.AwaitSessionAsync(sessionId, slice, ct));
            if (!awaited.TimedOut || DateTimeOffset.UtcNow >= deadline)
                return awaited;

            var s = awaited.Snapshot;
            var elapsed = Math.Round((DateTimeOffset.UtcNow - (s.StartedAt ?? s.CreatedAt)).TotalSeconds, 0);
            progress?.Report(new ProgressNotificationValue
            {
                Progress = (float)elapsed, Message = $"{s.State} — {s.LogLineCount} log lines so far",
            });
        }

        static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }

    /// <summary>
    /// The agent id, under whichever name the caller used.
    ///
    /// The schema called it 'profile' while the CLI flag, the README, the
    /// orchestrator skill and every example say 'agent'. A boss agent following
    /// any of those sent agent:"codex", the SDK could not bind the required
    /// 'profile' parameter, and the call failed before reaching a single line of
    /// our code — so the only thing the caller got back was "An error occurred
    /// invoking 'run_agent'". No stated cause, nothing to correct, and the
    /// rational next move is to stop using the tool. Both names bind now, and a
    /// missing one says what to pass.
    /// </summary>
    private static string ResolveProfileId(string? agent, string? profile)
    {
        var id = Pick(agent) ?? Pick(profile);
        if (id is not null) return id;

        throw new McpException(
            "Missing the agent id. Pass agent:\"<id>\" — for example agent:\"codex\". "
            + "Call list_agents to see the ids available on this machine. "
            + "('profile' is accepted as an alias for 'agent'.)");

        static string? Pick(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// The workdir, defaulting to where the server itself runs.
    ///
    /// It used to be required, which made the natural call — agent plus task —
    /// fail on binding. The CLI never required it either: it defaults to the
    /// current directory. An MCP client spawns the server in the project it has
    /// open, so that process's directory is the same answer the CLI would give.
    /// Nothing is loosened by this: the Scope Gate validates the result exactly
    /// as before, and rejects it if it falls outside the allowed roots.
    /// </summary>
    private string ResolveWorkdir(string? workdir) =>
        string.IsNullOrWhiteSpace(workdir) ? caller.DefaultWorkdir : workdir.Trim();

    private static SpawnRequest BuildRequest(
        string profile, string workdir, string? task, TaskBrief? brief, bool unattended, int timeoutSec,
        Dictionary<string, string>? env, string[]? labels, string? inputFromSessionId, string? inputKind,
        int inputTailLines, string? inputGrep, string[]? claims, string? onConflict)
    {
        if (brief is null && string.IsNullOrWhiteSpace(task))
            throw new McpException(
                "Provide either 'task' (free text) or 'brief' (structured). "
                + "Example: task:\"audit src/api for hardcoded secrets\".");

        PipelineInput? inputFrom = null;
        if (inputFromSessionId is not null)
        {
            if (!TryParseEnum(inputKind, PipelineInputKind.Summary, out PipelineInputKind kind))
                throw new McpException($"Unknown inputKind '{inputKind}'. Use summary, tail or errors.");
            inputFrom = new PipelineInput
            {
                SessionId = inputFromSessionId,
                Kind = kind,
                TailLines = inputTailLines,
                Grep = inputGrep,
            };
        }

        if (!TryParseEnum(onConflict, ConflictPolicy.Reject, out ConflictPolicy conflictPolicy))
            throw new McpException($"Unknown onConflict '{onConflict}'. Use reject or queue.");

        return new SpawnRequest
        {
            ProfileId = profile,
            Task = task,
            Brief = brief,
            Workdir = workdir,
            Unattended = unattended,
            TimeoutSec = timeoutSec,
            Env = env ?? new Dictionary<string, string>(),
            Labels = labels ?? [],
            InputFrom = inputFrom,
            Claims = claims ?? [],
            OnConflict = conflictPolicy,
        };
    }

    private static bool TryParseEnum<T>(string? value, T fallback, out T result) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value)) { result = fallback; return true; }
        return Enum.TryParse(value, ignoreCase: true, out result);
    }

    [McpServerTool(Name = "send_input", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description(
        "Send a line of text to a session's stdin, and/or symbolic keys (Up, Down, Enter, Ctrl+C — PTY sessions only).")]
    public async Task<object> SendInput(
        [Description("Target session id")] string sessionId,
        [Description("Text line to write to stdin")] string? text = null,
        [Description("Symbolic keys to send (PTY sessions only)")] string[]? keys = null,
        CancellationToken ct = default)
    {
        await Guard(async () => { await sessions.SendInputAsync(sessionId, text, keys, ct); return 0; });
        return new { ok = true };
    }

    [McpServerTool(Name = "get_status", ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description("Compact status of one session: state, uptime, exit code, last log lines (max 5).")]
    public object GetStatus([Description("Session id")] string sessionId)
    {
        var s = Guard(() => sessions.GetSnapshot(sessionId));
        var tail = logStore.Read(sessionId, new LogQuery { Tail = 5, MaxLines = 5 }).Select(e => e.Text);
        return new
        {
            s.SessionId, s.ProfileId, state = s.State.ToString(), s.Pid, s.ExitCode,
            s.CreatedAt, s.StartedAt, s.ExitedAt, s.LastOutputAt, s.LogLineCount, s.Labels,
            s.Claims, queuedBehind = s.QueuedBehindSessionId,
            lastLines = tail,
        };
    }

    [McpServerTool(Name = "list_sessions", ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description(
        "List all sessions with their current state. Sessions in the 'Queued' state carry " +
        "'queuedBehind' — the session holding the path claim they're waiting on.")]
    public object ListSessions() =>
        sessions.ListSnapshots().Select(s => new
        {
            s.SessionId, s.ProfileId, state = s.State.ToString(), s.Pid, s.ExitCode, s.CreatedAt, s.Labels,
            queuedBehind = s.QueuedBehindSessionId,
        });

    [McpServerTool(Name = "read_output", ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description(
        "Read session output, always bounded (hard server-side cap). Use grep and/or tail — never page through everything.")]
    public object ReadOutput(
        [Description("Session id")] string sessionId,
        [Description("Return only the last N matching lines")] int? tail = null,
        [Description("Case-insensitive regex filter")] string? grep = null,
        [Description("Pagination cursor: only lines with seq greater than this")] long? sinceSeq = null,
        [Description("Max lines to return (server caps this regardless). Default 100")] int maxLines = 100)
    {
        Guard(() => sessions.GetSnapshot(sessionId)); // validates existence
        var entries = logStore.Read(sessionId, new LogQuery
        {
            Tail = tail, Grep = grep, SinceSeq = sinceSeq, MaxLines = maxLines,
        });
        return new
        {
            totalLines = logStore.GetLineCount(sessionId),
            returned = entries.Count,
            lastSeq = entries.Count > 0 ? entries[^1].Seq : (long?)null,
            lines = entries.Select(e => new { e.Seq, stream = e.Stream.ToString().ToLowerInvariant(), e.Text }),
        };
    }

    [McpServerTool(Name = "await_session", ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description(
        "Deterministic sync point: blocks until the session finishes or needs input (or the wait times out). " +
        "Returns the resulting state — check 'timedOut'. Reports progress every few seconds while it waits " +
        "(a no-op unless your client requested it), so a long wait never looks like a hang.")]
    public async Task<object> AwaitSession(
        [Description("Session id")] string sessionId,
        [Description("Max seconds to wait. Default 120")] int timeoutSec = 120,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var result = await AwaitWithProgressAsync(sessionId, timeoutSec, progress, ct);
        return new
        {
            result.Snapshot.SessionId,
            state = result.Snapshot.State.ToString(),
            result.Snapshot.ExitCode,
            result.TimedOut,
        };
    }

    [McpServerTool(Name = "get_summary", ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description(
        "Compact digest of a session: exit code, duration, extracted error lines and output tail. Read this instead of raw logs.")]
    public object GetSummary([Description("Session id")] string sessionId) =>
        Guard(() => sessions.GetSummary(sessionId));

    [McpServerTool(Name = "kill_agent", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false),
     Description("Terminate a session's entire process tree.")]
    public async Task<object> KillAgent(
        [Description("Session id")] string sessionId,
        [Description("Reason, recorded in the session log")] string? reason = null,
        CancellationToken ct = default)
    {
        var snapshot = await Guard(() => sessions.KillAsync(sessionId, reason, ct));
        return new { snapshot.SessionId, state = snapshot.State.ToString() };
    }

    private static T Guard<T>(Func<T> action) => McpGuard.Run(action);
    private static Task<T> Guard<T>(Func<Task<T>> action) => McpGuard.Run(action);
}
