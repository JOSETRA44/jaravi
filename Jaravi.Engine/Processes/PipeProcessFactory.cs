using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Jaravi.Core.Abstractions;
using Jaravi.Core.Models;

namespace Jaravi.Engine.Processes;

/// <summary>
/// Pipe-based I/O strategy: redirected stdio. Child CLIs detect no TTY and
/// emit plain, non-interactive output — the deterministic default.
/// PTY (ConPTY) support plugs in behind the same <see cref="IAgentProcessFactory"/> port.
/// </summary>
public sealed class PipeProcessFactory : IAgentProcessFactory
{
    public Task<IAgentProcess> StartAsync(
        ProcessStartSpec spec,
        ChannelWriter<RawOutputLine> output,
        CancellationToken ct = default)
    {
        if (spec.Io == IoMode.Pty)
            throw new NotSupportedException(
                "PTY mode is not implemented yet; set the profile's io to \"pipe\".");

        var psi = new ProcessStartInfo
        {
            FileName = spec.Command,
            WorkingDirectory = spec.Workdir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in spec.Args)
            psi.ArgumentList.Add(arg);

        foreach (var (key, value) in spec.Env)
            psi.Environment[key] = value;

        // Every process the agent starts inherits this, including the ones it
        // leaves behind in the background, which stop being part of its process
        // tree the moment their parent exits. It is how they are found later.
        var tag = Guid.NewGuid().ToString("N");
        psi.Environment[ProcessTagVariable] = tag;

        var process = new Process { StartInfo = psi };
        process.Start();

        var agentProcess = new PipeAgentProcess(process, output, spec.CloseStdin, tag);
        return Task.FromResult<IAgentProcess>(agentProcess);
    }

    /// <summary>Environment variable that marks a sub-agent and everything it starts.</summary>
    public const string ProcessTagVariable = "JARAVI_PROCESS_TAG";

    /// <summary>
    /// How long to keep reading after the agent exits. What it wrote before
    /// exiting is at most a pipe buffer and drains in milliseconds; output still
    /// open after this comes from a process it left running.
    /// </summary>
    internal static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);

    private sealed class PipeAgentProcess : IAgentProcess
    {
        private readonly Process _process;
        private readonly ChannelWriter<RawOutputLine> _output;
        private readonly bool _stdinClosed;
        private readonly string _tag;

        public PipeAgentProcess(Process process, ChannelWriter<RawOutputLine> output, bool closeStdin, string tag)
        {
            _process = process;
            _output = output;
            _tag = tag;
            Pid = process.Id;

            // One-shot CLIs read piped stdin until EOF — hand them the EOF now
            // or they block forever before producing a single byte.
            if (closeStdin)
                process.StandardInput.Close();
            _stdinClosed = closeStdin;

            var stdout = PumpAsync(process.StandardOutput, LogStream.Stdout, output);
            var stderr = PumpAsync(process.StandardError, LogStream.Stderr, output);

            Exited = WaitForExitAsync(stdout, stderr);
        }

        public int Pid { get; }
        public Task<int> Exited { get; }

        public async ValueTask WriteInputAsync(string text, CancellationToken ct = default)
        {
            if (_stdinClosed)
                throw new NotSupportedException(
                    "This profile closes stdin at launch (closeStdin: true) — the session cannot receive input.");
            await _process.StandardInput.WriteLineAsync(text.AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }

        public ValueTask SendKeysAsync(IReadOnlyList<string> keys, CancellationToken ct = default) =>
            throw new NotSupportedException("Symbolic keys require PTY mode; this session uses pipes.");

        /// <summary>
        /// Kills the agent's process tree, then whatever it started that has
        /// already left that tree. Called on a timeout, a stuck agent or a kill,
        /// also after the agent itself has exited.
        /// </summary>
        public void KillTree()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { /* already exited */ }

            var stopped = TaggedProcesses.Kill(_tag);
            if (stopped.Count > 0)
                _output.TryWrite(new RawOutputLine(LogStream.System,
                    $"[jaravi] also stopped {Describe(stopped)} the agent had left running in the background"));
        }

        public async ValueTask DisposeAsync()
        {
            KillTree();
            try { await Exited.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            _process.Dispose();
        }

        private static async Task PumpAsync(StreamReader reader, LogStream stream, ChannelWriter<RawOutputLine> output)
        {
            // TryWrite, not WriteAsync: the channel is completed when the session
            // stops waiting for a pipe that something else still holds open, and
            // anything read after that has nowhere to go.
            while (await reader.ReadLineAsync() is { } line)
                if (!output.TryWrite(new RawOutputLine(stream, line))) return;
        }

        private async Task<int> WaitForExitAsync(Task stdout, Task stderr)
        {
            try
            {
                await _process.WaitForExitAsync();

                // Drain what the agent wrote before exiting. A process it started
                // in the background inherits these pipes, and waiting for them to
                // close used to keep the session open as long as that process
                // lived: forever for a dev server.
                var drained = Task.WhenAll(stdout, stderr);
                if (await Task.WhenAny(drained, Task.Delay(DrainGrace)) != drained)
                {
                    var stopped = TaggedProcesses.Kill(_tag);
                    if (stopped.Count > 0
                        && await Task.WhenAny(drained, Task.Delay(DrainGrace)) == drained)
                    {
                        _output.TryWrite(new RawOutputLine(LogStream.System,
                            $"[jaravi] the agent exited but left {Describe(stopped)} holding its output open;"
                            + " stopped it so the session can end"));
                    }
                    else
                    {
                        _output.TryWrite(new RawOutputLine(LogStream.System,
                            "[jaravi] the agent exited but a background process it started still holds its output"
                            + $" open; stopped waiting for it after {DrainGrace.TotalSeconds:F0}s. That process may"
                            + " still be running: Jaravi can find and stop it only on Linux."));
                    }
                }

                return _process.ExitCode;
            }
            finally
            {
                _output.TryComplete();
            }
        }

        private static string Describe(IReadOnlyList<int> pids) =>
            (pids.Count == 1 ? "1 background process" : $"{pids.Count} background processes")
            + $" (pid {string.Join(", ", pids)})";
    }
}

/// <summary>
/// Finds the processes a sub-agent started, wherever they ended up, by the tag
/// in their environment (<see cref="PipeProcessFactory.ProcessTagVariable"/>).
///
/// Linux only: it reads /proc/[pid]/environ, which a user may read for its own
/// processes. macOS and Windows have no equivalent that does not need native
/// calls, so there it finds nothing and the session still ends, but a process
/// the agent left behind keeps running. A process that clears its environment
/// before daemonizing is not found either.
/// </summary>
internal static class TaggedProcesses
{
    public static IReadOnlyList<int> Kill(string tag)
    {
        if (!OperatingSystem.IsLinux()) return [];

        var needle = Encoding.ASCII.GetBytes($"{PipeProcessFactory.ProcessTagVariable}={tag}\0");
        var self = Environment.ProcessId;
        var killed = new List<int>();

        IEnumerable<string> entries;
        try { entries = Directory.EnumerateDirectories("/proc"); }
        catch (IOException) { return killed; }
        catch (UnauthorizedAccessException) { return killed; }

        foreach (var dir in entries)
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == self) continue;

            byte[] environ;
            try { environ = File.ReadAllBytes(Path.Combine(dir, "environ")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (environ.AsSpan().IndexOf(needle) < 0) continue;

            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                killed.Add(pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception) { /* gone meanwhile */ }
        }

        return killed;
    }
}
