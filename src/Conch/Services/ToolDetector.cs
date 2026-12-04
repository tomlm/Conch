using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Avalonia.Threading;
using Conch.Utilities;
using Conch.ViewModel;

namespace Conch.Services
{
    /// <summary>
    /// Works out which registered apps are actually present on this machine.
    /// </summary>
    public static class ToolDetector
    {
        private const string LogCategory = "Detect";

        /// <summary>
        /// A detect command that hangs must not hold up the catalog.
        /// </summary>
        /// <remarks>
        /// Generous on purpose. The first probe that enters WSL pays for booting the VM, which
        /// can take several seconds; a tighter budget reports installed apps as missing and
        /// offers to install them again.
        /// </remarks>
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

        /// <summary>
        /// How long one app's detect script may run inside a batch. Shorter than
        /// <see cref="BatchTimeout"/>, so a script that hangs is cut off on its own and the rest
        /// of the batch still reports.
        /// </summary>
        internal const int ScriptTimeoutSeconds = 15;

        /// <summary>
        /// A whole batch: booting WSL, then its slowest detect script.
        /// </summary>
        private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Probes that spawn a process are slow; a few at a time, across every caller, keeps the
        /// process count bounded.
        /// </summary>
        private static readonly SemaphoreSlim Throttle = new(4);

        /// <summary>The probe under way for each app, which a second asker waits for rather than repeats.</summary>
        private static readonly ConcurrentDictionary<ToolViewModel, Task> InFlight =
            new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Probes every tool and updates its <see cref="ToolViewModel.IsInstalled"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The apps that need a shell to find -- every Linux app on Windows, which lives inside
        /// WSL, and every app with a detect script -- are looked for in one shell, not one each.
        /// A wsl.exe per app cost about a second apiece, four at a time, so the startup pass over
        /// ~270 apps took over a minute, and Preferences, which waits on the apps behind its
        /// roles, waited for all of it.
        /// </para>
        /// <para>
        /// An app already being probed is not probed again: the caller waits for the probe
        /// already running. Several things ask at once -- the startup pass, Software opening, a
        /// catalog refresh -- each for "whatever is not detected yet".
        /// </para>
        /// </remarks>
        public static async Task RefreshAsync(IEnumerable<ToolViewModel> tools, CancellationToken cancellationToken = default)
        {
            var list = tools.Distinct().ToList();
            if (list.Count == 0)
            {
                return;
            }

            var waits = new List<Task>(list.Count);
            var mine = new List<Pending>();
            foreach (var tool in list)
            {
                var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var existing = InFlight.GetOrAdd(tool, result.Task);
                if (existing == result.Task)
                {
                    mine.Add(new Pending(tool, result));
                }

                waits.Add(existing);
            }

            if (mine.Count > 0)
            {
                await ProbeAllAsync(mine, cancellationToken).ConfigureAwait(false);
            }

            await Task.WhenAll(waits).ConfigureAwait(false);

            var count = list.Count(t => t.IsInstalled);
            Log.Info(LogCategory, $"{count} of {list.Count} registered app(s) present.");
        }

        /// <summary>An app this call probes, and what those waiting on it are told when it is done.</summary>
        private sealed record Pending(ToolViewModel Tool, TaskCompletionSource Done);

        private static async Task ProbeAllAsync(List<Pending> pending, CancellationToken cancellationToken)
        {
            try
            {
                var inShell = new List<Pending>();
                var windowsScripts = new List<Pending>();

                foreach (var p in pending)
                {
                    var tool = p.Tool;

                    // Nothing to look for, and on Windows without WSL a probe would only start
                    // wsl.exe to be told there is no distribution.
                    if (!tool.IsAvailableHere)
                    {
                        await RecordAsync(p, false).ConfigureAwait(false);
                    }
                    else if (string.IsNullOrWhiteSpace(tool.Detect) && !tool.RunsUnderWsl)
                    {
                        // A native binary on PATH: no process at all.
                        await RecordAsync(p, SafeIsOnPath(tool)).ConfigureAwait(false);
                    }
                    else if (Host.Current == HostOs.Windows && !tool.RunsUnderWsl)
                    {
                        // A Windows detect script is cmd.exe syntax, which the batch's shell
                        // cannot run. There are few of these.
                        windowsScripts.Add(p);
                    }
                    else
                    {
                        inShell.Add(p);
                    }
                }

                var work = new List<Task>();
                if (inShell.Count > 0)
                {
                    work.Add(ProbeBatchAsync(inShell, viaWsl: Host.Current == HostOs.Windows, cancellationToken));
                }

                work.AddRange(windowsScripts.Select(p => ProbeOneAsync(p, cancellationToken)));
                await Task.WhenAll(work).ConfigureAwait(false);
            }
            finally
            {
                // Whatever went wrong, nobody waits forever: an app not reported is not found.
                foreach (var p in pending.Where(p => !p.Done.Task.IsCompleted))
                {
                    await RecordAsync(p, false).ConfigureAwait(false);
                }
            }
        }

        private static bool SafeIsOnPath(ToolViewModel tool)
        {
            try
            {
                return PathUtils.IsOnPath(tool.Command);
            }
            catch (Exception ex)
            {
                Log.Error(LogCategory, $"Probe failed for {tool.Id}", ex);
                return false;
            }
        }

        private static async Task ProbeOneAsync(Pending p, CancellationToken cancellationToken)
        {
            await Throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await RecordAsync(p, await ProbeAsync(p.Tool, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            }
            finally
            {
                Throttle.Release();
            }
        }

        /// <summary>
        /// Looks for every app in <paramref name="pending"/> with one shell, recording each as it
        /// is found and the rest as missing once the shell is done.
        /// </summary>
        private static async Task ProbeBatchAsync(List<Pending> pending, bool viaWsl, CancellationToken cancellationToken)
        {
            var script = BuildBatchScript(pending.Select(p => new ProbeSpec(p.Tool.Command, p.Tool.Detect)).ToList(),
                linuxPathOnly: viaWsl);
            var command = ShellCommand.ForScript(script, viaWsl);
            var watch = Stopwatch.StartNew();

            await Throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var process = BackgroundProcess.Start(BackgroundProcess.StartInfo(command.Process, command.Args));
                if (process == null)
                {
                    return;
                }

                // The login profile may well write to stderr; unread, a full pipe would stall it.
                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(BatchTimeout);

                try
                {
                    // Found apps are recorded as their lines arrive, so a role whose app is
                    // installed lights up without waiting for the slowest detect script.
                    while (await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                    {
                        if (int.TryParse(line.Trim(), out var index) && index >= 0 && index < pending.Count)
                        {
                            await RecordAsync(pending[index], true).ConfigureAwait(false);
                        }
                    }

                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryKill(process);

                    // Distinguish this from a clean "not found": a timeout is a failed probe, and
                    // silently reporting absence is how an installed app gets offered for install.
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        var missing = pending.Where(p => !p.Done.Task.IsCompleted).Select(p => p.Tool.Id);
                        Log.Warning(LogCategory,
                            $"Probe batch timed out after {BatchTimeout.TotalSeconds:0}s; not reported: {string.Join(", ", missing)}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(LogCategory, $"Probe batch of {pending.Count} app(s) failed", ex);
            }
            finally
            {
                Throttle.Release();
            }

            Log.Info(LogCategory, $"Looked for {pending.Count} app(s) {(viaWsl ? "in WSL " : string.Empty)}in {watch.Elapsed.TotalSeconds:0.0}s.");

            // Not reported: not found.
            foreach (var p in pending.Where(p => !p.Done.Task.IsCompleted))
            {
                await RecordAsync(p, false).ConfigureAwait(false);
            }
        }

        /// <summary>What to look for: a command on PATH, or a detect script that exits 0.</summary>
        public sealed record ProbeSpec(string Command, string? Detect);

        /// <summary>
        /// One shell script that looks for every app in <paramref name="probes"/> and prints the
        /// index of each one it finds, a line apiece.
        /// </summary>
        /// <remarks>
        /// A plain command is <c>command -v</c>, a builtin, so hundreds of them cost nothing.
        /// A detect script runs in a shell of its own, in the background so the slow ones overlap,
        /// and under <c>timeout</c> where there is one, so a script that hangs only loses its
        /// own answer. Each runs in the same shell the probe used to run alone in -- bash where
        /// the batch runs under bash -- with its input closed and its output discarded.
        /// </remarks>
        /// <param name="linuxPathOnly">
        /// Drop the Windows directories WSL appends to PATH (everything under <c>/mnt/</c>).
        /// Looking a missing command up through them goes over WSL's Windows-drive filesystem,
        /// about 0.13s a miss with 64 of them on PATH: a batch of ~270 apps took 32s instead of
        /// 0.3s. And what they would find is a Windows program -- codex's npm shim, for one --
        /// which is not the Linux app the catalog means.
        /// </param>
        public static string BuildBatchScript(IReadOnlyList<ProbeSpec> probes, bool linuxPathOnly = false)
        {
            var script = new StringBuilder();
            if (linuxPathOnly)
            {
                script.Append("set -f; _conch_p=; IFS=:; for _conch_d in $PATH; do case $_conch_d in /mnt/*) ;; ")
                    .Append("*) _conch_p=${_conch_p:+$_conch_p:}$_conch_d ;; esac; done; unset IFS; set +f; ")
                    .Append("PATH=$_conch_p; export PATH\n");
            }

            script.Append("_conch_sh=${BASH:-sh}\n");
            script.Append("if command -v timeout >/dev/null 2>&1; then _conch_t=\"timeout -k 2 ")
                .Append(ScriptTimeoutSeconds).Append("\"; else _conch_t=; fi\n");
            script.Append("_conch_probe() { $_conch_t \"$_conch_sh\" -c \"$2\" </dev/null >/dev/null 2>&1 && printf '%s\\n' \"$1\"; }\n");

            for (var i = 0; i < probes.Count; i++)
            {
                var probe = probes[i];
                if (!string.IsNullOrWhiteSpace(probe.Detect))
                {
                    script.Append("_conch_probe ").Append(i).Append(' ').Append(Quote(probe.Detect!)).Append(" &\n");
                }
                else
                {
                    script.Append("command -v ").Append(Quote(probe.Command))
                        .Append(" >/dev/null 2>&1 && printf '%s\\n' ").Append(i).Append('\n');
                }
            }

            script.Append("wait\n");
            return script.ToString();
        }

        /// <summary>Single-quotes <paramref name="value"/> for a POSIX shell.</summary>
        private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

        private static async Task RecordAsync(Pending p, bool installed)
        {
            if (p.Done.Task.IsCompleted)
            {
                return;
            }

            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    p.Tool.IsInstalled = installed;
                    p.Tool.IsDetected = true;
                });
            }
            finally
            {
                // Gone once finished -- by value, so a later probe of the same app that has
                // already taken its place is not removed, and a finished one never lingers to
                // answer a RECHECK with an old result.
                InFlight.TryRemove(new KeyValuePair<ToolViewModel, Task>(p.Tool, p.Done.Task));
                p.Done.TrySetResult();
            }
        }

        /// <summary>
        /// Determines whether a single tool is present.
        /// </summary>
        public static async Task<bool> ProbeAsync(ToolViewModel tool, CancellationToken cancellationToken = default)
        {
            try
            {
                if (!tool.IsAvailableHere)
                {
                    return false;
                }

                // An explicit detect command wins: it is the only way to find an app that is not
                // simply a binary sitting on PATH.
                if (!string.IsNullOrWhiteSpace(tool.Detect))
                {
                    return await RunProbeAsync(ShellCommand.ForScript(tool.Detect!, tool.RunsUnderWsl), cancellationToken)
                        .ConfigureAwait(false);
                }

                if (tool.RunsUnderWsl)
                {
                    // The Windows PATH says nothing about what exists inside WSL.
                    var probe = ShellCommand.ForScript($"command -v {tool.Command}", viaWsl: true);
                    return await RunProbeAsync(probe, cancellationToken).ConfigureAwait(false);
                }

                return PathUtils.IsOnPath(tool.Command);
            }
            catch (Exception ex)
            {
                Log.Error(LogCategory, $"Probe failed for {tool.Id}", ex);
                return false;
            }
        }

        private static async Task<bool> RunProbeAsync(ResolvedCommand command, CancellationToken cancellationToken)
        {
            var startInfo = BackgroundProcess.StartInfo(command.Process, command.Args);

            using var process = BackgroundProcess.Start(startInfo);
            if (process == null)
            {
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);

            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                TryKill(process);

                if (!cancellationToken.IsCancellationRequested)
                {
                    Log.Warning(LogCategory, $"Probe timed out after {ProbeTimeout.TotalSeconds:0}s: {command}");
                }

                return false;
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort; the probe already reported a negative result.
            }
        }
    }
}
