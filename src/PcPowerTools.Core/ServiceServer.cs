using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>
    /// The service's end of the pipe (<see cref="ServiceProtocol"/>). Any signed-in user may
    /// connect; what each client may do is decided from its own token when it connects
    /// (<see cref="ClientIdentity"/>), and enforced on every update (<see cref="ElevationPolicy"/>).
    ///
    /// Only this process may create instances of the pipe, and the first one is created with
    /// FILE_FLAG_FIRST_PIPE_INSTANCE whenever none of its own is open, so another process
    /// cannot sit on the name and pose as the service: if one got there first, the server
    /// does not start listening (and says so in the log) rather than share the name.
    /// </summary>
    public sealed class ServiceServer : IDisposable
    {
        private static readonly TimeSpan StateDelay = TimeSpan.FromMilliseconds(50);

        /// <summary>More clients than any PC has windows and scripts at once: the rest are turned away, not served.</summary>
        internal const int MaxConnections = 32;
        private static readonly byte[] NewLine = "\n"u8.ToArray();

        private readonly ServiceCore _core;
        private readonly string _pipeName;
        private readonly string _version;
        private readonly ClientRights? _fixedRights;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Connection> _connections = [];
        private readonly Timer _stateTimer;
        private int _openInstances;

        /// <param name="fixedRights">
        /// Console mode only (development and the UI tests): every client gets these rights
        /// instead of what its token says. The installed service never takes it.
        /// </param>
        public ServiceServer(ServiceCore core, string pipeName, string version, ClientRights? fixedRights = null)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _pipeName = pipeName;
            _version = version;
            _fixedRights = fixedRights;
            _stateTimer = new Timer(_ => BroadcastState(), null, Timeout.Infinite, Timeout.Infinite);
            _core.StateChanged += OnStateChanged;
            _core.Notification += OnNotification;
        }

        public void Start() => _ = ListenAsync();

        private static PipeSecurity Security()
        {
            var security = new PipeSecurity();
            using WindowsIdentity self = WindowsIdentity.GetCurrent();
            // This process (SYSTEM, or the console mode's user) creates the instances; clients only read and write.
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            // Only this PC's own sign-ins: never another machine's over the network.
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            return security;
        }

        private async Task ListenAsync()
        {
            PipeSecurity security = Security();
            while (!_stop.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    PipeOptions options = PipeOptions.Asynchronous;
                    if (Volatile.Read(ref _openInstances) == 0) options |= PipeOptions.FirstPipeInstance;
                    pipe = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, options, 0, 0, security);
                    Interlocked.Increment(ref _openInstances);
                    try
                    {
                        await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        Interlocked.Decrement(ref _openInstances);
                        throw;
                    }
                    // Each client on its own: one waiting for a long profile must not hold up the next.
                    _ = ServeAsync(pipe);
                    pipe = null;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error($"ServiceServer: cannot listen on {_pipeName}: {ex.Message}" +
                              (Volatile.Read(ref _openInstances) == 0 ? " (another process may hold the name)" : string.Empty));
                    try { await Task.Delay(1000, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
                finally
                {
                    pipe?.Dispose();
                }
            }
        }

        private async Task ServeAsync(NamedPipeServerStream pipe)
        {
            bool full;
            lock (_connections) full = _connections.Count >= MaxConnections;
            if (full)
            {
                Log.Error($"ServiceServer: {MaxConnections} clients are connected already; one more is turned away.");
                pipe.Dispose();
                Interlocked.Decrement(ref _openInstances);
                return;
            }
            ClientRights rights = _fixedRights ?? ClientIdentity.Of(pipe);
            var connection = new Connection(pipe, rights);
            lock (_connections) _connections.Add(connection);
            try
            {
                using var reader = new LineReader(pipe);
                while (!_stop.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    ServiceRequest? request = ServiceProtocol.Deserialize<ServiceRequest>(line);
                    if (request == null) break;
                    _ = HandleAsync(connection, request);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or JsonException
                                           or ObjectDisposedException)
            {
                Log.Info($"ServiceServer: a client left: {ex.Message}");
            }
            finally
            {
                lock (_connections) _connections.Remove(connection);
                connection.Dispose();
                Interlocked.Decrement(ref _openInstances);
            }
        }

        private async Task HandleAsync(Connection connection, ServiceRequest request)
        {
            try
            {
                ServiceMessage reply = await AnswerAsync(connection, request).ConfigureAwait(false);
                reply.Type = ServiceMessage.ReplyType;
                reply.Id = request.Id;
                if (request.Type is ServiceRequest.SubscribeType or ServiceRequest.UpdateType)
                {
                    // Built as it is sent, so no client ever gets an older state after a newer one.
                    await connection.SendAsync(() =>
                    {
                        // From here on, every newer state follows this one.
                        if (request.Type == ServiceRequest.SubscribeType) connection.Subscribed = true;
                        reply.State = _core.State();
                        return reply;
                    }).ConfigureAwait(false);
                }
                else
                {
                    await connection.SendAsync(() => reply).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                Log.Info($"ServiceServer: a reply was not delivered: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Error($"ServiceServer: {request.Type} failed: {ex}");
                try { await connection.SendAsync(() => new ServiceMessage { Type = ServiceMessage.ReplyType, Id = request.Id, Error = ex.Message }).ConfigureAwait(false); }
                catch (Exception sendEx) when (sendEx is IOException or ObjectDisposedException) { }
            }
        }

        private async Task<ServiceMessage> AnswerAsync(Connection connection, ServiceRequest request)
        {
            switch (request.Type)
            {
                case ServiceRequest.HelloType:
                    return new ServiceMessage { Rights = connection.Rights, Version = _version };

                case ServiceRequest.SubscribeType:
                    return new ServiceMessage();

                case ServiceRequest.ApplyType:
                case ServiceRequest.ApplyByNameType:
                {
                    string profile = (request.Profile ?? string.Empty).Trim();
                    Log.Info($"ServiceServer: {request.Type} {profile} ({connection.Rights})");
                    ApplyResult result = request.Type == ServiceRequest.ApplyType
                        ? await _core.ApplyAsync(profile).ConfigureAwait(false)
                        : await _core.ApplyByNameAsync(profile).ConfigureAwait(false);
                    return new ServiceMessage { Outcome = result.Outcome, Message = result.Message };
                }

                case ServiceRequest.ApplyBySourceType:
                {
                    if (request.Source is not { } source || !Enum.IsDefined(source))
                        return new ServiceMessage { Error = "No power source was sent." };
                    Log.Info($"ServiceServer: {request.Type} {PowerSourceText.Token(source)} ({connection.Rights})");
                    ApplyResult result = await _core.ApplyBySourceAsync(source).ConfigureAwait(false);
                    return new ServiceMessage { Outcome = result.Outcome, Message = result.Message };
                }

                case ServiceRequest.DetectType:
                {
                    PowerSourceReading reading = await _core.DetectAsync().ConfigureAwait(false);
                    return new ServiceMessage { Source = reading.Source, SourceProblem = reading.Problem };
                }

                case ServiceRequest.UpdateType:
                {
                    if (request.Settings == null) return new ServiceMessage { Error = "No settings were sent." };
                    ReplaceResult result = _core.Update(request.Settings, request.BaseRevision, connection.Rights);
                    return result.Outcome switch
                    {
                        ReplaceOutcome.Saved => new ServiceMessage(),
                        ReplaceOutcome.Conflict => new ServiceMessage { Conflict = true, Error = result.Problem },
                        _ => new ServiceMessage { Error = result.Problem ?? "The settings were not saved." },
                    };
                }

                case ServiceRequest.SetUpsCodeType:
                    return new ServiceMessage { Error = _core.SetUpsCode(request.UpsCode, connection.Rights) };

                default:
                    return new ServiceMessage { Error = $"Unknown request '{request.Type}'." };
            }
        }

        private void OnStateChanged() => _stateTimer.Change(StateDelay, Timeout.InfiniteTimeSpan);

        private void BroadcastState()
        {
            foreach (Connection connection in Subscribers())
            {
                _ = SendQuietlyAsync(connection, () => new ServiceMessage { Type = ServiceMessage.StateType, State = _core.State() });
            }
        }

        private void OnNotification(string title, string text)
        {
            foreach (Connection connection in Subscribers())
            {
                _ = SendQuietlyAsync(connection, () => new ServiceMessage { Type = ServiceMessage.NotificationType, Title = title, Text = text });
            }
        }

        private List<Connection> Subscribers()
        {
            lock (_connections) return _connections.FindAll(c => c.Subscribed);
        }

        private static async Task SendQuietlyAsync(Connection connection, Func<ServiceMessage> message)
        {
            try
            {
                await connection.SendAsync(message).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The client is leaving; its reader cleans up.
            }
        }

        public void Dispose()
        {
            _core.StateChanged -= OnStateChanged;
            _core.Notification -= OnNotification;
            _stop.Cancel();
            _stateTimer.Dispose();
            lock (_connections)
            {
                foreach (Connection connection in _connections) connection.Dispose();
                _connections.Clear();
            }
            _stop.Dispose();
        }

        private sealed class Connection(NamedPipeServerStream pipe, ClientRights rights) : IDisposable
        {
            private readonly SemaphoreSlim _write = new(1, 1);

            public ClientRights Rights { get; } = rights;

            public volatile bool Subscribed;

            /// <summary>Writes one message; <paramref name="build"/> runs once the line is free, so messages go out in the order they were built.</summary>
            public async Task SendAsync(Func<ServiceMessage> build)
            {
                await _write.WaitAsync().ConfigureAwait(false);
                try
                {
                    byte[] line = Encoding.UTF8.GetBytes(ServiceProtocol.Serialize(build()));
                    await pipe.WriteAsync(line).ConfigureAwait(false);
                    await pipe.WriteAsync(NewLine).ConfigureAwait(false);
                    await pipe.FlushAsync().ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }
            }

            public void Dispose()
            {
                pipe.Dispose();
                _write.Dispose();
            }
        }
    }
}
