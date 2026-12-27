using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>Hears the announcements of the devices running UPS Tools.</summary>
    internal interface IUpsDiscovery : IDisposable
    {
        /// <summary>A datagram and where it came from. Raised on a background thread.</summary>
        event Action<byte[], IPAddress>? Received;

        /// <summary>Starts hearing. Throws <see cref="SocketException"/> when it cannot.</summary>
        void Start();

        /// <summary>Hears networks that came up since, too.</summary>
        void Refresh();
    }

    /// <summary>
    /// UPS Tools' multicast group, on every network the PC is on. It only receives. The port is
    /// shared (ReuseAddress): UPS Tools on this PC listens on it as well, and each gets a copy.
    /// </summary>
    internal sealed class MulticastUpsDiscovery : IUpsDiscovery
    {
        /// <summary>The setup's firewall rule opens this port for the service: InstallerScriptTests pins it.</summary>
        internal const int Port = 47870;
        private static readonly IPAddress Group = IPAddress.Parse("239.255.47.70");

        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<IPAddress> _joined = [];

        public event Action<byte[], IPAddress>? Received;

        public void Start()
        {
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.Bind(new IPEndPoint(IPAddress.Any, Port));
            Refresh();
            _ = ReceiveAsync();
        }

        public void Refresh()
        {
            HashSet<IPAddress> present;
            try
            {
                present = [.. NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Select(a => a.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))];
            }
            catch (NetworkInformationException)
            {
                return; // the networks are changing: next time
            }
            lock (_joined)
            {
                _joined.IntersectWith(present); // one that went away has to be joined again when it is back
                foreach (IPAddress address in present.Except(_joined).ToList())
                {
                    try
                    {
                        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, address));
                        _joined.Add(address);
                    }
                    catch (SocketException)
                    {
                        // Not ready yet: next time.
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
        }

        private async Task ReceiveAsync()
        {
            var buffer = new byte[64 * 1024];
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token).ConfigureAwait(false);
                    Received?.Invoke(buffer[..result.ReceivedBytes], ((IPEndPoint)result.RemoteEndPoint).Address);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    // A network that went away, say. Not in a tight loop, should it keep failing.
                    try { await Task.Delay(200, _stop.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _socket.Dispose();
            _stop.Dispose();
        }
    }

    /// <summary>
    /// Follows the chosen UPS through UPS Tools' network sharing, as a listener: it hears which
    /// device (this PC, another one, a phone) is connected to the UPS, and asks that device for
    /// each new reading. It never announces itself, so it takes no part in choosing the device
    /// that connects, never connects to the UPS and needs nothing of UPS Tools but its sharing code.
    ///
    /// Without a sharing code it opens no socket at all.
    ///
    /// When the readings stop (UPS Tools exits, the UPS is out of its reach), the last known grid
    /// state holds until one comes again: dropping back to "on the grid" would switch profiles in
    /// the middle of an outage. A PC waking from sleep holds it too, for the moment UPS Tools
    /// takes to connect again.
    /// </summary>
    public sealed class UpsListener : IUpsWatcher
    {
        /// <param name="Tick">How often what was heard is looked over.</param>
        /// <param name="Expiry">A device not heard for this long is gone: it announces itself every 5 s.</param>
        /// <param name="Reopen">Nothing heard for this long: the socket is opened anew, in case it went deaf (sleep, a network change).</param>
        /// <param name="Grace">Just started: too soon to say that nobody is there.</param>
        /// <param name="Retry">After a link failed, how long until the next.</param>
        /// <param name="Wait">How long one request waits for a newer reading (UPS Tools allows 30 s).</param>
        internal sealed record Timings(TimeSpan Tick, TimeSpan Expiry, TimeSpan Reopen, TimeSpan Grace, TimeSpan Retry, TimeSpan Wait)
        {
            public static readonly Timings Default = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(25));
        }

        private static readonly TimeSpan AnswerMargin = TimeSpan.FromSeconds(15);
        /// <summary>On top of the device's own reading period: past that without a reading, it has stopped reading the UPS.</summary>
        private static readonly TimeSpan OverdueMargin = TimeSpan.FromSeconds(90);
        private const int MaxFound = 50;
        private const int MaxTitleLength = 80;

        private sealed class Peer
        {
            public required string Pc { get; set; }
            public required IPAddress Address { get; set; }
            public required int Port { get; set; }
            public required IReadOnlyList<AnnouncedUps> Upses { get; set; }
            public long LastSeen { get; set; }

            public AnnouncedUps? Holds(string? key) => Upses.FirstOrDefault(u => u.Key == key && u.Role == UpsRole.Holding);
        }

        /// <summary>One device being asked for one UPS's readings.</summary>
        private sealed class Reader : IDisposable
        {
            private readonly CancellationTokenSource _stop = new();

            public Reader(string instance, string key) => (Instance, Key, Stopped) = (instance, key, _stop.Token);

            public string Instance { get; }
            public string Key { get; }
            public CancellationToken Stopped { get; }

            /// <summary>Stops it.</summary>
            public void Dispose()
            {
                _stop.Cancel();
                _stop.Dispose();
            }
        }

        private readonly SettingsStore _settings;
        private readonly UpsCodeStore _codes;
        private readonly Func<IUpsDiscovery> _discoveries;
        private readonly Timings _timings;
        private readonly Timer _timer;
        private readonly object _sync = new();
        private readonly Dictionary<string, Peer> _peers = new(StringComparer.Ordinal);
        private bool _started;
        private bool _disposed;
        private string? _code;
        private string? _codeProblem;
        private UpsSharingKeys? _keys;
        private string? _key;
        private IUpsDiscovery? _discovery;
        private string? _discoveryProblem;
        private long _listeningSince;
        private long _openedAt;
        private long _heardAt;
        private long? _otherCodeAt;
        private Reader? _reader;
        private bool? _grid;
        private bool _answering;
        private string? _readProblem;
        private UpsState _state = new();
        private string? _loggedProblem;

        public UpsListener(SettingsStore settings, string codeFile)
            : this(settings, codeFile, () => new MulticastUpsDiscovery(), Timings.Default)
        {
        }

        internal UpsListener(SettingsStore settings, string codeFile, Func<IUpsDiscovery> discoveries, Timings timings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _codes = new UpsCodeStore(codeFile);
            _discoveries = discoveries;
            _timings = timings;
            _code = _codes.Load(out _codeProblem);
            _keys = _code == null ? null : new UpsSharingKeys(_code);
            _key = settings.Current.UpsKey;
            _state = new UpsState { HasCode = _code != null, Problem = _codeProblem };
            _timer = new Timer(_ => Guarded(Evaluate), null, Timeout.Infinite, Timeout.Infinite);
        }

        public event Action? Changed;
        public event Action? GridChanged;

        public UpsState State
        {
            get { lock (_sync) return _state; }
        }

        public bool IsGridLost
        {
            get { lock (_sync) return _state.GridPresent == false; }
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_started || _disposed) return;
                _started = true;
            }
            _settings.Changed += OnSettingsChanged;
            Guarded(Evaluate);
        }

        public string? SetCode(string? code)
        {
            lock (_sync)
            {
                if (UpsCodes.TrySave(_codes, code, out string? saved) is { } problem) return problem;
                _codeProblem = null;
                if (saved != _code)
                {
                    _code = saved;
                    _keys = saved == null ? null : new UpsSharingKeys(saved);
                    Log.Info(saved == null ? "UpsListener: the sharing code was forgotten." : "UpsListener: a new sharing code was saved.");
                    // What was heard with the old code says nothing about what this one opens.
                    CloseDiscovery();
                    ForgetReadings();
                }
            }
            Guarded(Evaluate);
            return null;
        }

        private void OnSettingsChanged() => Guarded(Evaluate);

        /// <summary>Nothing here may take the service down.</summary>
        private static void Guarded(Action work)
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                Log.Error($"UpsListener: {ex}");
            }
        }

        private void OnReceived(IUpsDiscovery from, byte[] datagram, IPAddress address)
        {
            lock (_sync)
            {
                if (_disposed || _keys == null || !ReferenceEquals(from, _discovery)) return;
                UpsAnnouncement? said = UpsAnnouncement.Open(datagram, _keys, DateTimeOffset.Now, out bool otherCode);
                long now = Environment.TickCount64;
                if (otherCode) _otherCodeAt = now;
                if (said == null) return;
                _heardAt = now;
                if (said.Bye)
                {
                    _peers.Remove(said.Instance);
                }
                else
                {
                    // A device on two networks is heard from both its addresses in turn: the reader
                    // keeps the link it has, and only a new link takes the latest address.
                    if (!_peers.TryGetValue(said.Instance, out Peer? peer))
                    {
                        _peers[said.Instance] = peer = new Peer { Pc = said.Pc, Address = address, Port = said.Port, Upses = said.Upses };
                        Log.Info($"UpsListener: found UPS Tools on {said.Pc} ({address}).");
                    }
                    (peer.Pc, peer.Address, peer.Port, peer.Upses, peer.LastSeen) = (said.Pc, address, said.Port, said.Upses, now);
                }
            }
            Evaluate();
        }

        /// <summary>Opens or closes the socket, drops devices that went quiet, picks whom to ask, and publishes the state.</summary>
        private void Evaluate()
        {
            lock (_sync)
            {
                if (!_started || _disposed) return;
                long now = Environment.TickCount64;

                string? key = _settings.Current.UpsKey;
                if (key != _key)
                {
                    _key = key;
                    ForgetReadings();
                }

                if (_keys == null)
                {
                    CloseDiscovery();
                }
                else
                {
                    if (_listeningSince == 0) _listeningSince = now;
                    Listen(now);
                    foreach (string gone in _peers.Where(p => Passed(now, p.Value.LastSeen, _timings.Expiry)).Select(p => p.Key).ToList())
                    {
                        Log.Info($"UpsListener: UPS Tools on {_peers[gone].Pc} went quiet.");
                        _peers.Remove(gone);
                    }
                    ChooseReader();
                    _timer.Change(_timings.Tick, Timeout.InfiniteTimeSpan);
                }
            }
            Publish();
        }

        private static bool Passed(long now, long since, TimeSpan time) => now - since > (long)time.TotalMilliseconds;

        /// <summary>Call under the lock.</summary>
        private void Listen(long now)
        {
            if (_discovery != null && !(Passed(now, _heardAt, _timings.Reopen) && Passed(now, _openedAt, _timings.Reopen)))
            {
                if (Passed(now, _openedAt, _timings.Reopen))
                {
                    _openedAt = now;
                    _discovery.Refresh();
                }
                return;
            }
            if (_discovery == null && _discoveryProblem != null && !Passed(now, _openedAt, _timings.Retry)) return;

            _discovery?.Dispose();
            _discovery = null;
            _openedAt = now;
            IUpsDiscovery discovery = _discoveries();
            try
            {
                discovery.Received += (datagram, from) => Guarded(() => OnReceived(discovery, datagram, from));
                _discovery = discovery;
                discovery.Start();
                _discoveryProblem = null;
            }
            catch (SocketException ex)
            {
                _discovery = null;
                discovery.Dispose();
                _discoveryProblem = $"UPS Tools cannot be heard: UDP port {MulticastUpsDiscovery.Port} did not open ({ex.SocketErrorCode}).";
            }
        }

        /// <summary>Call under the lock.</summary>
        private void CloseDiscovery()
        {
            _discovery?.Dispose();
            _discovery = null;
            _discoveryProblem = null;
            _peers.Clear();
            _otherCodeAt = null;
            _listeningSince = 0;
            StopReader();
        }

        /// <summary>Another UPS or another code: what the last one said does not count any more. Call under the lock.</summary>
        private void ForgetReadings()
        {
            StopReader();
            _grid = null;
        }

        private void StopReader()
        {
            _reader?.Dispose();
            _reader = null;
            _answering = false;
            _readProblem = null;
        }

        /// <summary>Asks the device connected to the UPS; the one asked already stays while it is. Call under the lock.</summary>
        private void ChooseReader()
        {
            var holders = _peers.Where(p => p.Value.Holds(_key) != null).ToList();
            if (_reader != null && holders.Any(h => h.Key == _reader.Instance)) return;

            StopReader();
            if (_key == null || holders.Count == 0) return;
            string instance = holders.OrderByDescending(h => h.Value.Holds(_key)!.Online).ThenBy(h => h.Key, StringComparer.Ordinal).First().Key;
            _reader = new Reader(instance, _key);
            _ = ReadAsync(_reader, _keys!);
        }

        private async Task ReadAsync(Reader reader, UpsSharingKeys keys)
        {
            CancellationToken stop = reader.Stopped;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    IPAddress address;
                    int port;
                    lock (_sync)
                    {
                        if (!ReferenceEquals(reader, _reader) || !_peers.TryGetValue(reader.Instance, out Peer? peer)) return;
                        (address, port) = (peer.Address, peer.Port);
                    }
                    using UpsLink link = await UpsLink.ConnectAsync(address, port, keys, stop).ConfigureAwait(false);
                    await FollowAsync(link, reader, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (UpsLinkException ex)
                {
                    Took(reader, null, ex.Message);
                }
                catch (Exception ex)
                {
                    Log.Error($"UpsListener: reading the UPS failed: {ex}");
                    Took(reader, null, "reading it failed");
                }
                try { await Task.Delay(_timings.Retry, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Takes one reading after another until the link fails.</summary>
        private async Task FollowAsync(UpsLink link, Reader reader, CancellationToken stop)
        {
            string? run = null;
            long seq = 0;
            long readAt = Environment.TickCount64;
            while (true)
            {
                UpsReadingResponse answer = await link.AskAsync(new UpsReadingRequest
                {
                    From = $"PC power tools on {Environment.MachineName}",
                    Ups = reader.Key,
                    Run = run,
                    Seq = seq,
                    WaitSeconds = (int)_timings.Wait.TotalSeconds,
                }, _timings.Wait + AnswerMargin, stop).ConfigureAwait(false);

                if (answer.Missing) throw new UpsLinkException("it isn't connected to the UPS any more");
                if (answer.Seq == 0)
                {
                    TimeSpan overdue = TimeSpan.FromSeconds(Math.Clamp(answer.PeriodSeconds, 0, 3600)) + OverdueMargin;
                    if (Passed(Environment.TickCount64, readAt, overdue)) throw new UpsLinkException("it has had no reading of the UPS for a while");
                    continue;
                }
                (run, seq, readAt) = (answer.Run, answer.Seq, Environment.TickCount64);
                if (answer.Status == null) Took(reader, null, "it can't read the UPS");
                else if (answer.Status.GridPresent is { } grid) Took(reader, grid, null);
                else Took(reader, null, "the UPS doesn't say whether it has mains power");
            }
        }

        /// <summary>A reading, or why there is none; ignored from a reader that was replaced meanwhile.</summary>
        private void Took(Reader reader, bool? grid, string? problem)
        {
            lock (_sync)
            {
                if (_disposed || !ReferenceEquals(reader, _reader)) return;
                _answering = grid != null;
                _readProblem = problem;
                if (grid != null) _grid = grid;
            }
            Publish();
        }

        /// <summary>Makes the state from what is known, and says so if it changed.</summary>
        private void Publish()
        {
            bool gridChanged;
            lock (_sync)
            {
                if (_disposed) return;
                UpsState next = Describe();
                if (next.SameAs(_state)) return;
                bool wasLost = _state.GridPresent == false;
                gridChanged = wasLost != (next.GridPresent == false);
                if (next.GridPresent != _state.GridPresent && next.GridPresent is { } grid)
                    Log.Info($"UpsListener: {_settings.Current.UpsTitle} {(grid ? "is on the grid" : "lost the grid")}, says {next.Via}.");
                if (next.Problem != _loggedProblem)
                {
                    if (next.Problem != null) Log.Info($"UpsListener: {next.Problem}");
                    else if (next.IsAnswering) Log.Info($"UpsListener: read through {next.Via}.");
                    _loggedProblem = next.Problem;
                }
                _state = next;
            }
            Changed?.Invoke();
            if (gridChanged) GridChanged?.Invoke();
        }

        /// <summary>Call under the lock.</summary>
        private UpsState Describe()
        {
            Peer? through = _reader != null && _peers.TryGetValue(_reader.Instance, out Peer? peer) ? peer : null;
            var state = new UpsState
            {
                HasCode = _code != null,
                GridPresent = _key == null ? null : _grid,
                IsAnswering = _answering,
                Via = through == null ? null : Bound(through.Pc),
                Found = _peers.OrderBy(p => p.Key, StringComparer.Ordinal).SelectMany(p => p.Value.Upses)
                    .GroupBy(u => u.Key, StringComparer.Ordinal)
                    .Select(g => new UpsChoice(g.Key, Bound(g.First().Title)))
                    .OrderBy(u => u.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(u => u.Key, StringComparer.Ordinal)
                    .Take(MaxFound).ToList(),
            };
            state.Problem = Problem(through);
            return state;
        }

        private string? Problem(Peer? through)
        {
            if (_code == null) return _codeProblem;
            if (_discoveryProblem != null) return _discoveryProblem;
            if (_answering) return null;
            if (through != null) return _readProblem == null ? null : $"Read through {Bound(through.Pc)}: {_readProblem}.";
            long now = Environment.TickCount64;
            if (_listeningSince == 0 || !Passed(now, _listeningSince, _timings.Grace)) return null;
            if (_peers.Count == 0)
            {
                return _otherCodeAt is { } at && !Passed(now, at, _timings.Expiry)
                    ? "UPS Tools on this network has another sharing code."
                    : "UPS Tools is not heard on the network. Is it running, with sharing turned on?";
            }
            return _key == null ? null : "No device running UPS Tools is connected to this UPS now.";
        }

        private static string Bound(string? text) =>
            text == null ? string.Empty : text.Length > MaxTitleLength ? text[..MaxTitleLength] : text;

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                CloseDiscovery();
            }
            _settings.Changed -= OnSettingsChanged;
            _timer.Dispose();
        }
    }
}
