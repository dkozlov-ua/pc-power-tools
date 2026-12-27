using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace PcPowerTools.Core
{
    /// <summary>
    /// A client's end of the service's pipe (<see cref="ServiceProtocol"/>): requests with
    /// their replies, and the state and notifications the service sends by itself.
    ///
    /// Connecting to the installed service checks that the process at the other end is the
    /// one the Service Control Manager started as PcPowerTools, so a program that took the
    /// pipe's name while the service was stopped cannot pose as it (and read what the
    /// administrator window sends). A named <see cref="AppInstance"/> (the UI tests, a
    /// development run) talks to a console-mode service, which no such check can vouch for.
    /// </summary>
    public sealed partial class ServiceClient : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<ServiceMessage?>> _pending = new();
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly CancellationTokenSource _stop = new();
        private int _nextId;
        private int _closed;

        private ServiceClient(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
        }

        /// <summary>The service sent a state or a notification. Raised on a pool thread, in the order they came.</summary>
        public event Action<ServiceMessage>? Received;

        /// <summary>The connection is gone. Raised once, on a pool thread.</summary>
        public event Action? Disconnected;

        public bool IsConnected => Volatile.Read(ref _closed) == 0;

        /// <summary>
        /// Connects to <paramref name="pipeName"/>, trying until <paramref name="timeout"/> passes
        /// or <paramref name="giveUp"/> says to stop; null when no service answered (or, with
        /// <paramref name="verifyServer"/>, the one that answered is not the installed service).
        /// Call <see cref="Start"/> once the events are hooked.
        /// </summary>
        public static async Task<ServiceClient?> ConnectAsync(string pipeName, TimeSpan timeout, bool verifyServer,
            Func<bool>? giveUp = null, CancellationToken cancellationToken = default)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification);
                try
                {
                    await pipe.ConnectAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                    if (verifyServer && VerifyServer(pipe) is { } problem)
                    {
                        Log.Error($"ServiceClient: {problem}; not talking to it.");
                        pipe.Dispose();
                        return null;
                    }
                    return new ServiceClient(pipe);
                }
                catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
                {
                    pipe.Dispose();
                    if (clock.Elapsed > timeout || giveUp?.Invoke() == true) return null;
                    await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            }
        }

        /// <summary>Starts reading what the service sends.</summary>
        public void Start() => _ = ReadAsync();

        /// <summary>
        /// Sends <paramref name="request"/> (its id is set here) and waits for the reply; null
        /// when the connection is lost first or <paramref name="timeout"/> passes.
        /// </summary>
        public async Task<ServiceMessage?> RequestAsync(ServiceRequest request, TimeSpan timeout)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!IsConnected) return null;
            request.Id = Interlocked.Increment(ref _nextId);
            var reply = new TaskCompletionSource<ServiceMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[request.Id] = reply;
            try
            {
                byte[] line = Encoding.UTF8.GetBytes(ServiceProtocol.Serialize(request) + "\n");
                await _write.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    await _pipe.WriteAsync(line, _stop.Token).ConfigureAwait(false);
                    await _pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }
                if (!IsConnected) return null;
                Task finished = await Task.WhenAny(reply.Task, Task.Delay(timeout)).ConfigureAwait(false);
                return finished == reply.Task ? await reply.Task.ConfigureAwait(false) : null;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                Close();
                return null;
            }
            finally
            {
                _pending.TryRemove(request.Id, out _);
            }
        }

        private async Task ReadAsync()
        {
            try
            {
                using var reader = new LineReader(_pipe);
                while (true)
                {
                    string? line = await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    ServiceMessage? message = ServiceProtocol.Deserialize<ServiceMessage>(line);
                    if (message == null) continue;
                    if (message.Type == ServiceMessage.ReplyType)
                    {
                        if (_pending.TryGetValue(message.Id, out var waiting)) waiting.TrySetResult(message);
                        continue;
                    }
                    try
                    {
                        Received?.Invoke(message);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"ServiceClient: a listener failed: {ex}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                                           or InvalidDataException or JsonException)
            {
                Log.Info($"ServiceClient: the connection ended: {ex.Message}");
            }
            Close();
        }

        private void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            foreach (var waiting in _pending.Values) waiting.TrySetResult(null);
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
            _pipe.Dispose();
            try
            {
                Disconnected?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error($"ServiceClient: a listener failed: {ex}");
            }
        }

        public void Dispose()
        {
            Close();
            _stop.Dispose();
            _write.Dispose();
        }

        /// <summary>Null when the pipe's server is the process the Service Control Manager runs as PcPowerTools; otherwise why not.</summary>
        private static string? VerifyServer(NamedPipeClientStream pipe)
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server))
                return $"the pipe's server cannot be identified ({Marshal.GetLastPInvokeError()})";
            uint? service = ServiceProcessId(ServiceProtocol.ServiceName);
            if (service == null) return $"the {ServiceProtocol.ServiceName} service is not running, yet process {server} answers on its pipe";
            return service == server ? null : $"process {server} answers on the pipe, but the {ServiceProtocol.ServiceName} service is process {service}";
        }

        /// <summary>The process id of a running service; null when it is not running or cannot be asked.</summary>
        public static uint? ServiceProcessId(string serviceName)
        {
            IntPtr manager = OpenSCManagerW(null, null, ScManagerConnect);
            if (manager == IntPtr.Zero) return null;
            try
            {
                IntPtr service = OpenServiceW(manager, serviceName, ServiceQueryStatus);
                if (service == IntPtr.Zero) return null;
                try
                {
                    var status = new ServiceStatusProcess();
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, ref status, Marshal.SizeOf<ServiceStatusProcess>(), out _)) return null;
                    return status.CurrentState == ServiceRunning && status.ProcessId != 0 ? status.ProcessId : null;
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }

        private const uint ScManagerConnect = 0x0001;
        private const uint ServiceQueryStatus = 0x0004;
        private const int ScStatusProcessInfo = 0;
        private const uint ServiceRunning = 4;

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatusProcess
        {
            public uint ServiceType;
            public uint CurrentState;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
            public uint ProcessId;
            public uint ServiceFlags;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

        [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial IntPtr OpenSCManagerW(string? machine, string? database, uint access);

        [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial IntPtr OpenServiceW(IntPtr manager, string name, uint access);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool QueryServiceStatusEx(IntPtr service, int level, ref ServiceStatusProcess status, int size, out int needed);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseServiceHandle(IntPtr handle);
    }
}
