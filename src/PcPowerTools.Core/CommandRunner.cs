using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>
    /// How a command ended. <see cref="Refusal"/> is set when it was never started because it
    /// runs elevated and uses something a non-administrator can change (<see cref="ElevatedCommandCheck"/>).
    /// </summary>
    public sealed record CommandResult(int? ExitCode, bool TimedOut, string Output, string? StartError, TimeSpan Duration,
        string? Refusal = null)
    {
        public bool Succeeded => StartError == null && Refusal == null && !TimedOut && ExitCode == 0;

        public static CommandResult Refused(string reason) => new(null, false, string.Empty, null, TimeSpan.Zero, reason);

        public static CommandResult CouldNotStart(string reason, TimeSpan duration) => new(null, false, string.Empty, reason, duration);

        /// <summary>What went wrong, for a notification or the window's status: "exited with code 1" and the like.</summary>
        public string Describe()
        {
            if (Refusal != null) return $"was not run as administrator: {Refusal}";
            if (StartError != null) return $"could not start: {StartError}";
            if (TimedOut) return $"did not finish within {Duration.TotalSeconds:0} s and was stopped";
            return ExitCode == 0 ? "succeeded" : $"exited with code {ExitCode}";
        }
    }

    /// <summary>Runs one command line. A seam so the controller's tests need no processes.</summary>
    public interface ICommandRunner
    {
        /// <summary>
        /// Runs <paramref name="command"/>; <paramref name="environment"/> is added to the
        /// environment it would get anyway. <paramref name="elevated"/>: with the signed-in user's
        /// administrator rights, a clean environment, and only if <see cref="ElevatedCommandCheck"/>
        /// finds nothing a non-administrator can change.
        /// </summary>
        Task<CommandResult> RunAsync(string command, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null,
            bool elevated = false);
    }

    /// <summary>Where a command starts and its whole environment.</summary>
    public sealed record CommandContext(string WorkingDirectory, IReadOnlyDictionary<string, string> Environment)
    {
        /// <summary>This environment with <paramref name="extra"/> laid over it.</summary>
        public Dictionary<string, string> EnvironmentWith(IReadOnlyDictionary<string, string>? extra)
        {
            var merged = new Dictionary<string, string>(Environment, StringComparer.OrdinalIgnoreCase);
            if (extra != null)
            {
                foreach (var (name, value) in extra) merged[name] = value;
            }
            return merged;
        }

        /// <summary>Null when <paramref name="command"/> may run elevated in this context, otherwise the first reason it may not.</summary>
        public string? ElevatedRefusal(string command, IReadOnlyDictionary<string, string>? extra)
        {
            IReadOnlyList<string> problems = ElevatedCommandCheck.Problems(command, EnvironmentWith(extra), WorkingDirectory);
            return problems.Count == 0 ? null : problems[0];
        }
    }

    /// <summary>
    /// Runs a command line the way a terminal would: <c>cmd.exe /d /s /c "command"</c>, with no
    /// window, so a step can be a program with arguments, a .bat, <c>powershell -File x.ps1</c>, a
    /// pipe or a redirect. It runs as this process: the service's console mode (development and
    /// the UI tests) uses it, and an "elevated" command then runs with this process's rights,
    /// but in the elevated command's context (<see cref="CommandContexts"/>) and only once it
    /// passes the same check. The installed service runs commands in the user's session instead
    /// (PcPowerTools.Service's SessionCommandRunner), sharing the rest of this.
    ///
    /// The command must exit within its timeout; past it, the whole process tree it started is
    /// killed. A step that should start something long-running (a fan-control app that is not
    /// running yet, say) uses <c>start "" "app.exe" ...</c>, which returns at once.
    ///
    /// Waiting is on the process, never on its output: a program started from the command keeps
    /// the output pipe open for as long as it runs, so waiting for the end of the output would
    /// wait for it too. Output that arrives after the exit (or a short grace after it) is not
    /// kept.
    /// </summary>
    public sealed class ShellCommandRunner(Func<bool, CommandContext?>? context = null) : ICommandRunner
    {
        internal const int MaxOutputChars = 4000;
        internal static readonly TimeSpan OutputGrace = TimeSpan.FromMilliseconds(500);

        public async Task<CommandResult> RunAsync(string command, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null,
            bool elevated = false)
        {
            ArgumentNullException.ThrowIfNull(command);
            var clock = Stopwatch.StartNew();
            CommandContext? where = context?.Invoke(elevated);
            if (elevated)
            {
                if (where == null) return CommandResult.CouldNotStart("elevated commands run only in the service", clock.Elapsed);
                if (where.ElevatedRefusal(command, environment) is { } refusal) return CommandResult.Refused(refusal);
            }

            var output = new BoundedText(MaxOutputChars);
            var outputDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var errorDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var psi = new ProcessStartInfo(CommandShell)
            {
                Arguments = Arguments(command, elevated),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = where?.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (where != null)
            {
                psi.Environment.Clear();
                foreach (var (name, value) in where.Environment)
                    psi.Environment[name] = value;
            }
            if (environment != null)
            {
                foreach (var (name, value) in environment)
                    psi.Environment[name] = value;
            }

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => { if (e.Data == null) outputDone.TrySetResult(); else output.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data == null) errorDone.TrySetResult(); else output.AppendLine(e.Data); };
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                return new CommandResult(null, false, string.Empty, ex.Message, clock.Elapsed);
            }

            // No input: a command that asks for some (pause, a y/n prompt) reads end of file
            // instead of waiting out its timeout.
            try { process.StandardInput.Close(); } catch (IOException) { }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            bool exited = await WaitForExitAsync(process, timeout).ConfigureAwait(false);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    Log.Error($"ShellCommandRunner: could not stop a timed-out command: {ex.Message}");
                }
            }

            await Task.WhenAny(Task.WhenAll(outputDone.Task, errorDone.Task), Task.Delay(OutputGrace)).ConfigureAwait(false);
            int? exitCode = null;
            try { if (process.HasExited) exitCode = process.ExitCode; }
            catch (InvalidOperationException) { }
            return new CommandResult(exited ? exitCode : null, !exited, output.ToString(), null, clock.Elapsed);
        }

        /// <summary>cmd.exe from System32, not whatever a PATH or the working folder offers under that name.</summary>
        internal static string CommandShell =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

        /// <summary>
        /// cmd.exe's arguments. /d: no AutoRun commands from the registry; /s /c "...": cmd strips
        /// exactly the outer quotes and runs the rest as typed, inner quotes included. An elevated
        /// command also gets /v:off, so the user's registry cannot turn on delayed expansion (!VAR!) for it.
        /// </summary>
        internal static string Arguments(string command, bool elevated) =>
            (elevated ? "/d /v:off /s /c \"" : "/d /s /c \"") + command + "\"";

        private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
        {
            using var handle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(process.Handle, ownsHandle: false);
            return await WaitForExitAsync(handle, timeout).ConfigureAwait(false);
        }

        /// <summary>Waits on the process handle itself (Process.WaitForExitAsync also waits for the end of the output).</summary>
        internal static async Task<bool> WaitForExitAsync(Microsoft.Win32.SafeHandles.SafeWaitHandle process, TimeSpan timeout)
        {
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handle = new ProcessExitHandle(process);
            RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
                handle, (_, timedOut) => exited.TrySetResult(!timedOut), null, timeout, executeOnlyOnce: true);
            try
            {
                return await exited.Task.ConfigureAwait(false);
            }
            finally
            {
                registration.Unregister(null);
            }
        }

        /// <summary>A wait handle over a process handle it does not own: disposing it leaves the process handle open.</summary>
        private sealed class ProcessExitHandle : WaitHandle
        {
            public ProcessExitHandle(Microsoft.Win32.SafeHandles.SafeWaitHandle process) =>
                SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
        }
    }

    /// <summary>The first <c>max</c> characters of a command's output, safe to append to from both readers.</summary>
    internal sealed class BoundedText(int max)
    {
        private readonly StringBuilder _text = new();
        private bool _truncated;

        public void AppendLine(string line)
        {
            lock (_text)
            {
                if (_text.Length >= max)
                {
                    _truncated = true;
                    return;
                }
                int room = max - _text.Length;
                if (line.Length > room)
                {
                    _text.Append(line.AsSpan(0, room));
                    _truncated = true;
                    return;
                }
                _text.Append(line).Append('\n');
            }
        }

        public override string ToString()
        {
            lock (_text)
                return _text.ToString().TrimEnd() + (_truncated ? "\n…" : string.Empty);
        }
    }
}
