using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using PcPowerTools.Core;

namespace PcPowerTools.Service
{
    /// <summary>
    /// Who a command runs as, with the token to start it with and the context it gets
    /// (<see cref="CommandContexts"/>). <see cref="Desktop"/> is where its windows would go: the
    /// user's desktop for an unelevated command, none of the user's for an elevated one.
    /// </summary>
    internal sealed class SessionUser(SafeAccessTokenHandle token, CommandContext context, string? desktop) : IDisposable
    {
        public SafeAccessTokenHandle Token { get; } = token;

        public CommandContext Context { get; } = context;

        public string? Desktop { get; } = desktop;

        public void Dispose() => Token.Dispose();
    }

    /// <summary>
    /// The tokens commands run with. An unelevated command runs as the user signed in at the
    /// console, with their normal token, in their session. An elevated command runs as SYSTEM,
    /// the service's own account, in the service's session: not with the user's administrator
    /// token, because a program running as the user can change what that token reads (the
    /// user's registry hive, their Documents, their PowerShell modules) and so steer anything
    /// run with it. SYSTEM reads only what administrators can change.
    /// </summary>
    internal sealed class SessionContexts(string scriptsDirectory, string tempDirectory)
    {
        public const string NoUser = "no user is signed in";

        /// <summary>True when a user is signed in at the console.</summary>
        public static bool HasUser()
        {
            uint session = Native.WTSGetActiveConsoleSessionId();
            if (session == Native.NoSession || !Native.WTSQueryUserToken(session, out SafeAccessTokenHandle token)) return false;
            token.Dispose();
            return true;
        }

        /// <summary>Who to run a command as; null (and why) when an unelevated one has no user to run as.</summary>
        public SessionUser? Acquire(bool elevated, out string? problem)
        {
            problem = null;
            return elevated ? System() : User(out problem);
        }

        /// <summary>SYSTEM: a primary copy of this process's own token, and its own environment, cleaned.</summary>
        private SessionUser System()
        {
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TokenDuplicate | Native.TokenQuery, out SafeAccessTokenHandle own))
                throw new Win32Exception();
            SafeAccessTokenHandle? primary = null;
            try
            {
                if (!Native.DuplicateTokenEx(own, Native.TokenAllAccess, IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary,
                        out primary))
                {
                    throw new Win32Exception();
                }
                Directory.CreateDirectory(tempDirectory);
                var context = new CommandContext(scriptsDirectory, CommandContexts.ElevatedEnvironment(
                    CommandContexts.UserEnvironment(primary.DangerousGetHandle()), tempDirectory, scriptsDirectory));
                var system = new SessionUser(primary, context, desktop: null);
                primary = null; // the SessionUser owns it now
                return system;
            }
            finally
            {
                primary?.Dispose();
                own.Dispose();
            }
        }

        private SessionUser? User(out string? problem)
        {
            problem = null;
            SafeAccessTokenHandle? token = null;
            try
            {
                uint session = Native.WTSGetActiveConsoleSessionId();
                if (session == Native.NoSession || !Native.WTSQueryUserToken(session, out token))
                {
                    problem = NoUser;
                    return null;
                }
                Dictionary<string, string> environment = CommandContexts.UserEnvironment(token.DangerousGetHandle());
                environment[CommandContexts.ScriptsVariable] = scriptsDirectory;
                var context = new CommandContext(ProfileDirectory(token) ?? Environment.SystemDirectory, environment);
                var user = new SessionUser(token, context, @"winsta0\default");
                token = null; // the SessionUser owns it now
                return user;
            }
            finally
            {
                token?.Dispose();
            }
        }

        /// <summary>The context alone, for warnings about elevated commands; null when there is none.</summary>
        public CommandContext? Context(bool elevated)
        {
            using SessionUser? user = Acquire(elevated, out _);
            return user?.Context;
        }

        private static unsafe string? ProfileDirectory(SafeAccessTokenHandle token)
        {
            int size = 260;
            var buffer = new char[size];
            fixed (char* chars = buffer)
            {
                if (!Native.GetUserProfileDirectoryW(token, chars, ref size)) return null;
            }
            return new string(buffer, 0, Math.Max(0, size - 1));
        }
    }

    /// <summary>
    /// Runs a command for the installed service: an unelevated one in the signed-in user's
    /// session, on their desktop (so a program it starts is theirs to see), as them; an
    /// elevated one as SYSTEM, in the service's session (<see cref="SessionContexts"/>). Otherwise it behaves as <see cref="ShellCommandRunner"/>
    /// does: cmd.exe hidden, no input, output kept up to a limit, waited for on the process,
    /// the whole tree killed past the timeout. An elevated command is checked first
    /// (<see cref="ElevatedCommandCheck"/>) and not started if anything it uses can be changed
    /// without administrator rights.
    /// </summary>
    internal sealed class SessionCommandRunner(SessionContexts contexts) : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(string command, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null,
            bool elevated = false)
        {
            ArgumentNullException.ThrowIfNull(command);
            var clock = Stopwatch.StartNew();
            using SessionUser? user = contexts.Acquire(elevated, out string? problem);
            if (user == null) return CommandResult.CouldNotStart(problem ?? SessionContexts.NoUser, clock.Elapsed);
            if (elevated && user.Context.ElevatedRefusal(command, environment) is { } refusal) return CommandResult.Refused(refusal);

            var output = new BoundedText(ShellCommandRunner.MaxOutputChars);
            using var stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            using var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);

            Native.ProcessInformation started;
            try
            {
                started = Start(user, command, elevated, user.Context.EnvironmentWith(environment), stdout.ClientSafePipeHandle,
                    stdin.ClientSafePipeHandle);
            }
            catch (Win32Exception ex)
            {
                return CommandResult.CouldNotStart(ex.Message, clock.Elapsed);
            }
            // Only the command holds its ends now: its output ends when it (and what it started) let go,
            // and its input is at its end at once (no input: a prompt reads end of file).
            stdout.DisposeLocalCopyOfClientHandle();
            stdin.DisposeLocalCopyOfClientHandle();
            stdin.Dispose();
            Native.CloseHandle(started.Thread);

            using var process = new SafeWaitHandle(started.Process, ownsHandle: true);
            Task reading = Task.Factory.StartNew(() => Read(stdout, output), default, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            bool exited = await ShellCommandRunner.WaitForExitAsync(process, timeout).ConfigureAwait(false);
            if (!exited) KillTree(started.ProcessId);

            await Task.WhenAny(reading, Task.Delay(ShellCommandRunner.OutputGrace)).ConfigureAwait(false);
            int? exitCode = exited && Native.GetExitCodeProcess(process, out int code) ? code : null;
            return new CommandResult(exitCode, !exited, output.ToString(), null, clock.Elapsed);
        }

        private static unsafe Native.ProcessInformation Start(SessionUser user, string command, bool elevated,
            IReadOnlyDictionary<string, string> environment, SafePipeHandle output, SafePipeHandle input)
        {
            string shell = ShellCommandRunner.CommandShell;
            char[] commandLine = ("\"" + shell + "\" " + ShellCommandRunner.Arguments(command, elevated) + "\0").ToCharArray();
            IntPtr desktop = user.Desktop == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(user.Desktop);
            IntPtr block = Marshal.StringToHGlobalUni(CommandContexts.ToBlock(environment));
            IntPtr handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
            IntPtr attributes = IntPtr.Zero;
            bool outputAdded = false, inputAdded = false;
            try
            {
                output.DangerousAddRef(ref outputAdded);
                input.DangerousAddRef(ref inputAdded);
                Marshal.WriteIntPtr(handles, output.DangerousGetHandle());
                Marshal.WriteIntPtr(handles + IntPtr.Size, input.DangerousGetHandle());

                // Only these two handles go to the command, not every inheritable handle the service holds.
                IntPtr size = IntPtr.Zero;
                Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                if (!Native.InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
                if (!Native.UpdateProcThreadAttribute(attributes, 0, Native.ProcThreadAttributeHandleList, handles, 2 * IntPtr.Size,
                        IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception();
                }

                var startup = new Native.StartupInfoEx
                {
                    StartupInfo = new Native.StartupInfo
                    {
                        Size = Marshal.SizeOf<Native.StartupInfoEx>(),
                        Desktop = desktop,
                        Flags = Native.StartfUseStdHandles | Native.StartfUseShowWindow,
                        ShowWindow = 0, // SW_HIDE
                        StdInput = input.DangerousGetHandle(),
                        StdOutput = output.DangerousGetHandle(),
                        StdError = output.DangerousGetHandle(),
                    },
                    AttributeList = attributes,
                };
                fixed (char* line = commandLine)
                {
                    if (!Native.CreateProcessAsUserW(user.Token, shell, line, IntPtr.Zero, IntPtr.Zero, inheritHandles: true,
                            Native.CreateUnicodeEnvironment | Native.ExtendedStartupInfoPresent | Native.CreateNoWindow,
                            block, user.Context.WorkingDirectory, ref startup, out Native.ProcessInformation information))
                    {
                        throw new Win32Exception();
                    }
                    return information;
                }
            }
            finally
            {
                if (attributes != IntPtr.Zero)
                {
                    Native.DeleteProcThreadAttributeList(attributes);
                    Marshal.FreeHGlobal(attributes);
                }
                if (outputAdded) output.DangerousRelease();
                if (inputAdded) input.DangerousRelease();
                Marshal.FreeHGlobal(handles);
                Marshal.FreeHGlobal(block);
                if (desktop != IntPtr.Zero) Marshal.FreeHGlobal(desktop);
            }
        }

        /// <summary>
        /// Reads the command's output on a thread of its own: an anonymous pipe reads only
        /// synchronously, and a program the command started may hold it open for as long as it runs.
        /// </summary>
        private static void Read(Stream stdout, BoundedText output)
        {
            try
            {
                using var reader = new StreamReader(stdout, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                while (reader.ReadLine() is { } line) output.AppendLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The command is done with, or its output was given up on.
            }
        }

        private static void KillTree(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
            {
                Log.Error($"SessionCommandRunner: could not stop a timed-out command: {ex.Message}");
            }
        }
    }
}
