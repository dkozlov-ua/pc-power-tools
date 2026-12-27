using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>Notifications the controller raises, for whoever shows them (the service hands them to its clients).</summary>
    public sealed class NotificationHub : INotifier
    {
        public event Action<string, string>? Shown;

        public void Notify(string title, string text) => Shown?.Invoke(title, text);
    }

    /// <summary>
    /// What the service does for its clients, whatever carries their requests (the pipe, or a
    /// test calling it directly): reads the state, applies profiles, and saves settings a
    /// client proposes when its <see cref="ClientRights"/> allow the change (<see cref="ElevationPolicy"/>).
    /// </summary>
    public sealed class ServiceCore : IDisposable
    {
        private static readonly TimeSpan WarningsLifetime = TimeSpan.FromSeconds(30);

        private readonly SettingsStore _settings;
        private readonly PowerController _controller;
        private readonly NotificationHub _notifications;
        private readonly Func<bool, CommandContext?>? _contexts;
        private readonly IUpsWatcher? _ups;
        private readonly object _warningsSync = new();
        private long _warningsRevision = -1;
        private readonly Stopwatch _warningsAge = new();
        private List<CommandWarning> _warnings = [];

        /// <param name="contexts">Where an elevated command would run, to say in advance which would be refused; null: no warnings.</param>
        /// <param name="ups">Follows the chosen UPS; null: there is none to follow.</param>
        public ServiceCore(SettingsStore settings, PowerController controller, NotificationHub notifications,
            Func<bool, CommandContext?>? contexts, string dataFolder, string scriptsFolder, IUpsWatcher? ups = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _contexts = contexts;
            _ups = ups;
            DataFolder = dataFolder;
            ScriptsFolder = scriptsFolder;
            _settings.Changed += RaiseStateChanged;
            _controller.StateChanged += RaiseStateChanged;
            _notifications.Shown += RaiseNotification;
            if (_ups != null) _ups.Changed += RaiseStateChanged;
        }

        public string DataFolder { get; }

        public string ScriptsFolder { get; }

        public SettingsStore Settings => _settings;

        public PowerController Controller => _controller;

        /// <summary>The settings, the source or the status changed. Raised on any thread.</summary>
        public event Action? StateChanged;

        /// <summary>A notification to show the user: title, text. Raised on any thread.</summary>
        public event Action<string, string>? Notification;

        public UpsState Ups => _ups?.State ?? new UpsState();

        public ServiceState State()
        {
            var (settings, revision) = _settings.Snapshot;
            return new ServiceState
            {
                Revision = revision,
                Settings = settings,
                SettingsProblem = _settings.Problem,
                Source = _controller.Source,
                SourceProblem = _controller.SourceProblem,
                Status = _controller.Status,
                Ups = Ups,
                Warnings = Warnings(settings, revision),
                DataFolder = DataFolder,
                ScriptsFolder = ScriptsFolder,
            };
        }

        /// <summary>Saves <paramref name="proposed"/> if it was built on the latest settings and <paramref name="rights"/> allow the change.</summary>
        public ReplaceResult Update(AppSettings proposed, long baseRevision, ClientRights rights)
        {
            ReplaceResult result = _settings.TryReplace(proposed, baseRevision, (current, next) => ElevationPolicy.Check(current, next, rights));
            if (result.Outcome == ReplaceOutcome.Refused) Log.Info($"ServiceCore: an update was refused ({rights}): {result.Problem}");
            return result;
        }

        /// <summary>
        /// Saves UPS Tools' sharing code, or forgets it when blank. Returns why not; null when it
        /// did. It takes the right to change settings, no more: a false UPS could at most switch
        /// between the AC and UPS profiles, which anyone signed in may do anyway.
        /// </summary>
        public string? SetUpsCode(string? code, ClientRights rights)
        {
            if (rights < ClientRights.Edit) return ElevationPolicy.NeedsAccount;
            return _ups == null ? "The UPS cannot be followed here." : _ups.SetCode(code);
        }

        public Task<ApplyResult> ApplyAsync(string profileId) => _controller.ApplyAsync(profileId, ApplyReason.Manual);

        /// <summary><c>--profile-set</c>: a profile by its name (or id).</summary>
        public Task<ApplyResult> ApplyByNameAsync(string name)
        {
            PowerProfile? profile = _settings.Current.FindByNameOrId(name);
            return profile == null
                ? Task.FromResult(new ApplyResult(ApplyOutcome.UnknownProfile, $"There is no profile named '{name}'."))
                : _controller.ApplyAsync(profile.Id, ApplyReason.CommandLine);
        }

        /// <summary>
        /// <c>--profile-set-for</c>: the profile linked to <paramref name="source"/>, for the time
        /// being. Like <c>--profile-set</c>, it changes no link: the next source change switches
        /// as before. Without a detection command USB-C has no profile, and without a chosen UPS
        /// neither does the UPS, as in the window.
        /// </summary>
        public Task<ApplyResult> ApplyBySourceAsync(PowerSource source)
        {
            AppSettings settings = _settings.Current;
            string described = PowerSourceText.Describe(source);
            if (source == PowerSource.UsbC && !settings.CanDetectUsbC)
            {
                return Task.FromResult(new ApplyResult(ApplyOutcome.UnknownProfile,
                    "USB-C has no profile: without a USB-C detection command, line power is always the AC adapter."));
            }
            if (!settings.CanBeOn(source))
            {
                return Task.FromResult(new ApplyResult(ApplyOutcome.UnknownProfile,
                    $"{described} has no profile: no UPS is chosen in the settings."));
            }
            PowerProfile? profile = settings.Find(settings.LinkedProfileId(source));
            return profile == null
                ? Task.FromResult(new ApplyResult(ApplyOutcome.UnknownProfile, $"No profile is linked to {described}."))
                : _controller.ApplyAsync(profile.Id, ApplyReason.CommandLine);
        }

        public Task<PowerSourceReading> DetectAsync() => _controller.CheckSourceAsync();

        /// <summary>The elevated commands the service would refuse now, kept for a while: checking reads permissions.</summary>
        private List<CommandWarning> Warnings(AppSettings settings, long revision)
        {
            lock (_warningsSync)
            {
                if (revision == _warningsRevision && _warningsAge.Elapsed < WarningsLifetime) return _warnings;
                _warnings = Compute(settings);
                _warningsRevision = revision;
                _warningsAge.Restart();
                return _warnings;
            }
        }

        private List<CommandWarning> Compute(AppSettings settings)
        {
            var warnings = new List<CommandWarning>();
            bool anyElevated = settings.Profiles.Any(p => p.Steps.Any(s => s.RunElevated && !string.IsNullOrWhiteSpace(s.Command))) ||
                               (settings.SourceDetectionElevated && settings.CanDetectUsbC);
            if (!anyElevated || _contexts == null) return warnings;

            CommandContext? context;
            try
            {
                context = _contexts(true);
            }
            catch (Exception ex)
            {
                Log.Error($"ServiceCore: no context to check elevated commands in: {ex.Message}");
                return warnings;
            }
            if (context == null) return warnings;

            foreach (PowerProfile profile in settings.Profiles)
            {
                for (int i = 0; i < profile.Steps.Count; i++)
                {
                    CommandStep step = profile.Steps[i];
                    if (!step.RunElevated || string.IsNullOrWhiteSpace(step.Command)) continue;
                    if (context.ElevatedRefusal(step.Command, null) is { } problem) warnings.Add(new CommandWarning(profile.Id, i, problem));
                }
            }
            if (settings.SourceDetectionElevated && settings.CanDetectUsbC &&
                context.ElevatedRefusal(settings.SourceDetectionCommand, null) is { } detection)
            {
                warnings.Add(new CommandWarning(null, -1, detection));
            }
            return warnings;
        }

        private void RaiseStateChanged()
        {
            try
            {
                StateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error($"ServiceCore: a state listener failed: {ex}");
            }
        }

        private void RaiseNotification(string title, string text)
        {
            try
            {
                Notification?.Invoke(title, text);
            }
            catch (Exception ex)
            {
                Log.Error($"ServiceCore: a notification listener failed: {ex}");
            }
        }

        public void Dispose()
        {
            _settings.Changed -= RaiseStateChanged;
            _controller.StateChanged -= RaiseStateChanged;
            _notifications.Shown -= RaiseNotification;
            if (_ups != null) _ups.Changed -= RaiseStateChanged;
        }
    }
}
