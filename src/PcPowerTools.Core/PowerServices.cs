using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>
    /// The service as the window sees it: the settings, what the service is doing, and the
    /// requests the window makes. <see cref="RemotePowerService"/> is the real one, over the
    /// pipe; <see cref="LocalPowerService"/> calls a <see cref="ServiceCore"/> in the same
    /// process, for the view models' tests.
    /// </summary>
    public interface IPowerService
    {
        /// <summary>The saved settings. Never modify it: change settings through <see cref="TryUpdate"/>.</summary>
        AppSettings Current { get; }

        /// <summary>What this client may change.</summary>
        ClientRights Rights { get; }

        /// <summary>
        /// Why the window cannot be trusted to show or save the settings, or why the last change
        /// was not saved: the service is not running, a change needs the administrator window,
        /// settings.json could not be read. Null when all is well.
        /// </summary>
        string? Problem { get; }

        PowerSource? Source { get; }

        string? SourceProblem { get; }

        ApplyStatus Status { get; }

        /// <summary>The UPS: what was found and how the chosen one is.</summary>
        UpsState Ups { get; }

        /// <summary>Elevated commands the service would refuse to run.</summary>
        IReadOnlyList<CommandWarning> Warnings { get; }

        /// <summary>The service's data folder (settings.json, its log); empty while it is not known.</summary>
        string DataFolder { get; }

        /// <summary>The scripts folder, %PCPOWERTOOLS_SCRIPTS%; empty while it is not known.</summary>
        string ScriptsFolder { get; }

        /// <summary>The settings, the rights, the warnings or <see cref="Problem"/> changed. Raised on any thread.</summary>
        event Action? SettingsChanged;

        /// <summary>The source, the status or the UPS changed. Raised on any thread.</summary>
        event Action? StateChanged;

        /// <summary>A notification to show: title, text. Raised on any thread.</summary>
        event Action<string, string>? Notified;

        /// <summary>
        /// Applies <paramref name="change"/> to a copy of the settings and asks the service to
        /// save it; if the settings changed meanwhile, it is applied again to the new ones.
        /// False, changing nothing, when the service refused or could not save it.
        /// </summary>
        bool TryUpdate(Action<AppSettings> change);

        /// <summary>Switches to a profile (a button, the tray menu, Run now) and waits for its commands.</summary>
        Task<ApplyResult> ApplyAsync(string profileId);

        /// <summary>Reads the power source now (Detect).</summary>
        Task<PowerSourceReading> CheckSourceAsync();

        /// <summary>Saves UPS Tools' sharing code, or forgets it when blank. Returns why it could not; null when it did.</summary>
        Task<string?> SetUpsCodeAsync(string? code);
    }

    /// <summary>A <see cref="ServiceCore"/> in this process, used with the rights given.</summary>
    public sealed class LocalPowerService : IPowerService, IDisposable
    {
        private readonly ServiceCore _core;
        private string? _refusal;

        public LocalPowerService(ServiceCore core, ClientRights rights)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            Rights = rights;
            _core.Settings.Changed += OnSettingsChanged;
            _core.StateChanged += OnStateChanged;
            _core.Notification += OnNotification;
        }

        public AppSettings Current => _core.Settings.Current;
        public ClientRights Rights { get; }
        public string? Problem => _refusal ?? _core.Settings.Problem;
        public PowerSource? Source => _core.Controller.Source;
        public string? SourceProblem => _core.Controller.SourceProblem;
        public ApplyStatus Status => _core.Controller.Status;
        public UpsState Ups => _core.Ups;
        public IReadOnlyList<CommandWarning> Warnings => _core.State().Warnings;
        public string DataFolder => _core.DataFolder;
        public string ScriptsFolder => _core.ScriptsFolder;

        public event Action? SettingsChanged;
        public event Action? StateChanged;
        public event Action<string, string>? Notified;

        public bool TryUpdate(Action<AppSettings> change)
        {
            ArgumentNullException.ThrowIfNull(change);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var (settings, revision) = _core.Settings.Snapshot;
                AppSettings next = SettingsStore.Clone(settings);
                change(next);
                ReplaceResult result = _core.Update(next, revision, Rights);
                if (result.Outcome == ReplaceOutcome.Conflict) continue;
                return Settle(result);
            }
            return false;
        }

        private bool Settle(ReplaceResult result)
        {
            string? refusal = result.Outcome == ReplaceOutcome.Refused ? result.Problem : null;
            // A refusal always tells the window, which then shows the saved settings again.
            bool changed = refusal != null || _refusal != null;
            _refusal = refusal;
            if (changed) SettingsChanged?.Invoke();
            return result.Outcome == ReplaceOutcome.Saved;
        }

        public Task<ApplyResult> ApplyAsync(string profileId) => _core.ApplyAsync(profileId);

        public Task<PowerSourceReading> CheckSourceAsync() => _core.DetectAsync();

        public Task<string?> SetUpsCodeAsync(string? code) => Task.FromResult(_core.SetUpsCode(code, Rights));

        private void OnSettingsChanged() => SettingsChanged?.Invoke();

        private void OnStateChanged() => StateChanged?.Invoke();

        private void OnNotification(string title, string text) => Notified?.Invoke(title, text);

        public void Dispose()
        {
            _core.Settings.Changed -= OnSettingsChanged;
            _core.StateChanged -= OnStateChanged;
            _core.Notification -= OnNotification;
        }
    }

    /// <summary>
    /// The service over its pipe. It connects in the background and keeps trying while the
    /// service is not running (an update restarts it), and shows the settings it last had,
    /// read-only, until it is back.
    /// </summary>
    public sealed class RemotePowerService : IPowerService, IDisposable
    {
        public const string NotRunning = "The PC power tools service is not running, so nothing can be changed or switched.";

        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        private readonly string _pipeName;
        private readonly bool _verifyServer;
        private readonly CancellationTokenSource _stop = new();
        private readonly object _sync = new();
        private ServiceClient? _client;
        private ServiceState _state = new();
        private ClientRights _rights = ClientRights.Use;
        private bool _connected;
        private bool _everConnected;
        private string? _refusal;

        public RemotePowerService(string pipeName, bool verifyServer)
        {
            _pipeName = pipeName;
            _verifyServer = verifyServer;
        }

        public AppSettings Current { get { lock (_sync) return _state.Settings; } }
        public ClientRights Rights { get { lock (_sync) return _connected ? _rights : ClientRights.Use; } }
        public bool IsConnected { get { lock (_sync) return _connected; } }

        public string? Problem
        {
            get
            {
                lock (_sync)
                {
                    if (!_connected) return _everConnected ? NotRunning : "Connecting to the PC power tools service…";
                    return _refusal ?? _state.SettingsProblem;
                }
            }
        }

        public PowerSource? Source { get { lock (_sync) return _state.Source; } }
        public string? SourceProblem { get { lock (_sync) return _state.SourceProblem; } }
        public ApplyStatus Status { get { lock (_sync) return _state.Status; } }
        public UpsState Ups { get { lock (_sync) return _state.Ups; } }
        public IReadOnlyList<CommandWarning> Warnings { get { lock (_sync) return _state.Warnings; } }
        public string DataFolder { get { lock (_sync) return _state.DataFolder; } }
        public string ScriptsFolder { get { lock (_sync) return _state.ScriptsFolder; } }

        public event Action? SettingsChanged;
        public event Action? StateChanged;
        public event Action<string, string>? Notified;

        /// <summary>Starts connecting, and reconnecting whenever the connection is lost.</summary>
        public void Start() => _ = KeepConnectedAsync();

        private async Task KeepConnectedAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                ServiceClient? client = null;
                try
                {
                    client = await ServiceClient.ConnectAsync(_pipeName, TimeSpan.FromSeconds(2), _verifyServer,
                        cancellationToken: _stop.Token).ConfigureAwait(false);
                    if (client == null)
                    {
                        await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    client.Received += OnReceived;
                    client.Disconnected += () => lost.TrySetResult();
                    client.Start();

                    ServiceMessage? hello = await client.RequestAsync(new ServiceRequest { Type = ServiceRequest.HelloType }, RequestTimeout)
                        .ConfigureAwait(false);
                    lock (_sync)
                    {
                        _client = client;
                        _rights = hello?.Rights ?? ClientRights.Use;
                    }
                    ServiceMessage? subscribed = await client.RequestAsync(new ServiceRequest { Type = ServiceRequest.SubscribeType }, RequestTimeout)
                        .ConfigureAwait(false);
                    if (hello == null || subscribed?.State == null)
                    {
                        client.Dispose();
                        await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    Log.Info($"RemotePowerService: connected to the service {hello.Version} as {_rights}.");
                    lock (_sync)
                    {
                        _connected = true;
                        _everConnected = true;
                        _refusal = null;
                    }
                    Show(subscribed.State, forceSettings: true);

                    await lost.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
                    Log.Info("RemotePowerService: the service went away; reconnecting.");
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error($"RemotePowerService: {ex}");
                    try { await Task.Delay(1000, _stop.Token).ConfigureAwait(false); }
                    catch (Exception delayEx) when (delayEx is OperationCanceledException or ObjectDisposedException) { return; }
                }
                finally
                {
                    bool was;
                    lock (_sync)
                    {
                        was = _connected;
                        _connected = false;
                        if (ReferenceEquals(_client, client)) _client = null;
                    }
                    client?.Dispose();
                    if (was)
                    {
                        SettingsChanged?.Invoke();
                        StateChanged?.Invoke();
                    }
                }
            }
        }

        private void OnReceived(ServiceMessage message)
        {
            if (message.Type == ServiceMessage.StateType && message.State != null) Show(message.State, forceSettings: false);
            else if (message.Type == ServiceMessage.NotificationType) Notified?.Invoke(message.Title ?? string.Empty, message.Text ?? string.Empty);
        }

        /// <summary>Takes a state from the service: settings only if they are no older than the ones shown.</summary>
        private void Show(ServiceState state, bool forceSettings)
        {
            bool settingsChanged;
            lock (_sync)
            {
                if (state.Revision < _state.Revision && !forceSettings)
                {
                    state.Settings = _state.Settings;
                    state.Revision = _state.Revision;
                    state.Warnings = _state.Warnings;
                }
                settingsChanged = forceSettings || state.Revision != _state.Revision ||
                                  !state.Warnings.SequenceEqual(_state.Warnings) || state.SettingsProblem != _state.SettingsProblem;
                _state = state;
            }
            if (settingsChanged) SettingsChanged?.Invoke();
            StateChanged?.Invoke();
        }

        public bool TryUpdate(Action<AppSettings> change)
        {
            ArgumentNullException.ThrowIfNull(change);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                ServiceClient? client;
                ServiceState state;
                lock (_sync)
                {
                    client = _connected ? _client : null;
                    state = _state;
                }
                if (client == null) return false;

                AppSettings next = SettingsStore.Clone(state.Settings);
                change(next);
                if (JsonSerializer.Serialize(next) == JsonSerializer.Serialize(state.Settings)) return true;

                // Blocks the caller (the UI thread) for the moment the service takes to save:
                // the window's controls save as they change and expect the result at once.
                ServiceMessage? reply = Task.Run(() => client.RequestAsync(
                    new ServiceRequest { Type = ServiceRequest.UpdateType, Settings = next, BaseRevision = state.Revision },
                    RequestTimeout)).GetAwaiter().GetResult();
                if (reply == null) return false;
                if (reply.State != null) Show(reply.State, forceSettings: false);
                if (reply.Conflict) continue;
                SetRefusal(reply.Error);
                return reply.Error == null;
            }
            return false;
        }

        private void SetRefusal(string? refusal)
        {
            bool changed;
            lock (_sync)
            {
                // A refusal always tells the window, which then shows the saved settings again.
                changed = refusal != null || _refusal != null;
                _refusal = refusal;
            }
            if (changed) SettingsChanged?.Invoke();
        }

        public async Task<ApplyResult> ApplyAsync(string profileId)
        {
            ServiceClient? client;
            lock (_sync) client = _connected ? _client : null;
            ServiceMessage? reply = client == null ? null : await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.ApplyType, Profile = profileId }, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            return reply?.Outcome is { } outcome
                ? new ApplyResult(outcome, reply.Message)
                : new ApplyResult(ApplyOutcome.Failed, reply?.Error ?? NotRunning);
        }

        public async Task<PowerSourceReading> CheckSourceAsync()
        {
            ServiceClient? client;
            lock (_sync) client = _connected ? _client : null;
            ServiceMessage? reply = client == null ? null : await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.DetectType }, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            return reply?.Source is { } source
                ? new PowerSourceReading(source, reply.SourceProblem)
                : new PowerSourceReading(Source ?? PowerSource.Ac, reply?.Error ?? NotRunning);
        }

        public async Task<string?> SetUpsCodeAsync(string? code)
        {
            ServiceClient? client;
            lock (_sync) client = _connected ? _client : null;
            ServiceMessage? reply = client == null ? null : await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.SetUpsCodeType, UpsCode = code }, RequestTimeout).ConfigureAwait(false);
            return reply == null ? NotRunning : reply.Error;
        }

        public void Dispose()
        {
            _stop.Cancel();
            ServiceClient? client;
            lock (_sync) client = _client;
            client?.Dispose();
            _stop.Dispose();
        }
    }
}
