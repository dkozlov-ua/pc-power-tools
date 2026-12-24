using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerCtl.Core
{
    /// <summary>Why a profile is being applied; its commands see it as PCPOWERCTL_REASON.</summary>
    public enum ApplyReason
    {
        Startup,
        Manual,
        PowerSource,
        CommandLine,
    }

    public enum ApplyOutcome
    {
        Succeeded,
        /// <summary>A command failed or timed out; the commands after it were skipped.</summary>
        Failed,
        /// <summary>Another profile was chosen before this one's commands were all run; the rest were skipped.</summary>
        Superseded,
        UnknownProfile,
    }

    public sealed record ApplyResult(ApplyOutcome Outcome, string? Message);

    /// <summary>What the window shows under the profile buttons.</summary>
    public sealed record ApplyStatus(string? RunningProfileId, string Message, bool IsError)
    {
        public static readonly ApplyStatus None = new(null, string.Empty, false);
    }

    /// <summary>Shows the user a Windows notification.</summary>
    public interface INotifier
    {
        void Notify(string title, string text);
    }

    /// <summary>
    /// The core loop: switching profiles and following the power source.
    ///
    /// Applying a profile runs its commands in order and stops at the first that fails or times
    /// out (and says so in a notification). One profile is applied at a time: a newer request
    /// waits for the command that is running, then the older profile's remaining commands are
    /// skipped and the newer one runs. The chosen profile is saved as active at once, whatever
    /// its commands then do, so the tray icon and the buttons follow the choice.
    ///
    /// A power status change from Windows is acted on once it has settled (a charger plugged in
    /// sends several), like G-Helper does. If the source then differs from the last one seen, the
    /// user is told, and the profile linked to the new source, if any, is applied. A choice by
    /// hand (the window, the tray menu) also becomes the profile linked to the current source, as
    /// in G-Helper; one from <c>--profile-set</c> only holds until the source next changes. A
    /// wake from sleep is a status change like any other: it applies nothing unless the source
    /// changed meanwhile.
    ///
    /// Swapping one charger for another while the PC stays on line power (a barrel adapter
    /// plugged in beside a USB-C monitor, say) changes nothing Windows reports, so no status
    /// change comes. While on line power with a detection command, the source is therefore also
    /// looked at again every <see cref="DefaultRecheckInterval"/>, and a change is acted on the same way.
    ///
    /// A UPS losing the grid or getting it back is a status change too (<see cref="PowerStatusChanged"/>):
    /// on the AC adapter it changes the source, on any other it changes nothing.
    /// </summary>
    public sealed class PowerController : IDisposable
    {
        internal static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan DefaultRecheckInterval = TimeSpan.FromSeconds(30);

        private readonly SettingsStore _settings;
        private readonly PowerSourceReader _reader;
        private readonly ICommandRunner _runner;
        private readonly INotifier _notifier;
        private readonly TimeSpan _settleDelay;
        private readonly Timer _settleTimer;
        private readonly TimeSpan _recheckInterval;
        private readonly Timer _recheckTimer;
        private int _disposed;
        private readonly SemaphoreSlim _applyGate = new(1, 1);
        private readonly SemaphoreSlim _sourceGate = new(1, 1);
        private CancellationTokenSource? _latestApply;
        private ApplyStatus _status = ApplyStatus.None;
        private readonly object _sourceSync = new();
        private PowerSource? _source;
        private string? _sourceProblem;

        public PowerController(SettingsStore settings, PowerSourceReader reader, ICommandRunner runner, INotifier notifier,
            TimeSpan? settleDelay = null, TimeSpan? recheckInterval = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
            _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
            _settleDelay = settleDelay ?? DefaultSettleDelay;
            _settleTimer = new Timer(_ => OnSettled(), null, Timeout.Infinite, Timeout.Infinite);
            _recheckInterval = recheckInterval ?? DefaultRecheckInterval;
            _recheckTimer = new Timer(_ => OnRecheck(), null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>The source, the status or the problem changed. Raised on any thread.</summary>
        public event Action? StateChanged;

        /// <summary>The power source last seen; null before the first look.</summary>
        public PowerSource? Source
        {
            get { lock (_sourceSync) return _source; }
        }

        /// <summary>Why <see cref="Source"/> may be wrong (the detection command failed); null when it is not.</summary>
        public string? SourceProblem
        {
            get { lock (_sourceSync) return _sourceProblem; }
        }

        public ApplyStatus Status => Volatile.Read(ref _status);

        /// <summary>
        /// Reads the power source and, when <paramref name="applyProfile"/>, applies the profile
        /// linked to it, or else the active one. Startup passes false when a <c>--profile-set</c>
        /// launch is about to choose the profile itself.
        /// </summary>
        public async Task StartAsync(bool applyProfile)
        {
            PowerSourceReading reading = (await ReadSourceAsync().ConfigureAwait(false)).Reading;
            Log.Info($"PowerController: started on {PowerSourceText.Describe(reading.Source)}.");
            ScheduleRecheck();
            if (!applyProfile) return;

            AppSettings settings = _settings.Current;
            string? id = settings.LinkedProfileId(reading.Source) ?? settings.ActiveProfileId;
            if (id != null) await ApplyAsync(id, ApplyReason.Startup).ConfigureAwait(false);
        }

        /// <summary>Windows reported a power status change (or a wake), or the UPS lost the grid or got it back: look again once it settles.</summary>
        public void PowerStatusChanged() => _settleTimer.Change(_settleDelay, Timeout.InfiniteTimeSpan);

        private async void OnSettled()
        {
            try
            {
                await CheckSourceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error($"PowerController: checking the power source failed: {ex}");
            }
        }

        /// <summary>
        /// One-shot, rescheduled once each look is done: a slow detection command or a long
        /// apply never makes looks pile up.
        /// </summary>
        private void ScheduleRecheck()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _recheckTimer.Change(_recheckInterval, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async void OnRecheck()
        {
            try
            {
                // On battery Windows reports the next plug-in itself; without a detection command
                // line power is always AC. Only a charger swap on line power goes unreported.
                if (Source is not (null or PowerSource.Battery) && _settings.Current.CanDetectUsbC)
                    await CheckSourceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error($"PowerController: looking at the power source again failed: {ex}");
            }
            finally
            {
                ScheduleRecheck();
            }
        }

        /// <summary>
        /// Reads the power source; if it changed, tells the user and applies the profile linked
        /// to the new one. Returns what was read.
        /// </summary>
        public async Task<PowerSourceReading> CheckSourceAsync()
        {
            // The source before and after come from one read, so two looks at once (a re-check,
            // a status change, Detect) never both see the same change and apply it twice.
            var (previous, reading) = await ReadSourceAsync().ConfigureAwait(false);
            if (previous == null || previous == reading.Source) return reading;

            AppSettings settings = _settings.Current;
            PowerProfile? linked = settings.Find(settings.LinkedProfileId(reading.Source));
            PowerProfile? active = settings.Find(settings.ActiveProfileId);
            Log.Info($"PowerController: power source {PowerSourceText.Describe(previous.Value)} -> " +
                     $"{PowerSourceText.Describe(reading.Source)}; linked profile: {linked?.DisplayName ?? "none"}.");

            if (settings.NotifyOnSourceChange)
            {
                string text = linked != null ? $"Switching to {linked.DisplayName}."
                    : active != null ? $"No profile is linked to it; {active.DisplayName} stays on."
                    : "No profile is linked to it.";
                Notify($"Power source: {PowerSourceText.Describe(reading.Source)}", text);
            }

            if (linked != null) await ApplyAsync(linked.Id, ApplyReason.PowerSource).ConfigureAwait(false);
            return reading;
        }

        /// <summary>Reads the source; returns it with the one seen before this read.</summary>
        private async Task<(PowerSource? Previous, PowerSourceReading Reading)> ReadSourceAsync()
        {
            await _sourceGate.WaitAsync().ConfigureAwait(false);
            PowerSource? previous;
            PowerSourceReading reading;
            bool changed;
            try
            {
                reading = await _reader.ReadAsync().ConfigureAwait(false);
                lock (_sourceSync)
                {
                    previous = _source;
                    changed = _source != reading.Source || _sourceProblem != reading.Problem;
                    _source = reading.Source;
                    _sourceProblem = reading.Problem;
                }
            }
            finally
            {
                _sourceGate.Release();
            }
            // A re-check that finds nothing new raises nothing: the windows needn't redraw every 30 s.
            if (changed || previous == null) RaiseStateChanged();
            return (previous, reading);
        }

        /// <summary>Makes <paramref name="profileId"/> the active profile and runs its commands.</summary>
        public async Task<ApplyResult> ApplyAsync(string profileId, ApplyReason reason)
        {
            PowerProfile? chosen = _settings.Current.Find(profileId);
            if (chosen == null) return new ApplyResult(ApplyOutcome.UnknownProfile, "There is no such profile.");

            // The choice sticks at once, whatever its commands then do. A choice by hand also
            // becomes the profile of the power source the PC is on, as in G-Helper, so the next
            // return to this source brings it back. Not when the source is unknown or uncertain
            // (no reading yet, or the detection command failed and it only counts as AC).
            AppSettings current = _settings.Current;
            PowerSource? relink = reason == ApplyReason.Manual && SourceProblem == null && Source is { } on &&
                                  current.LinkedProfileId(on) != profileId ? on : null;
            if (current.ActiveProfileId != profileId || relink != null)
            {
                _settings.TryUpdate(s =>
                {
                    s.ActiveProfileId = profileId;
                    if (relink is { } source) s.SetLinkedProfileId(source, profileId);
                });
                if (relink is { } linked) Log.Info($"PowerController: {chosen.DisplayName} is now the profile for {PowerSourceText.Describe(linked)}.");
            }

            // A newer request makes an older one that is still running stop after its current command.
            var mine = new CancellationTokenSource();
            using (CancellationTokenSource? older = Interlocked.Exchange(ref _latestApply, mine))
                older?.Cancel();

            await _applyGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (mine.IsCancellationRequested) return Superseded(chosen);

                // The profile as it is now: it may have been edited while this waited.
                PowerProfile profile = _settings.Current.Find(profileId) ?? chosen;
                string name = profile.DisplayName;
                List<CommandStep> steps = profile.Steps.Where(s => !string.IsNullOrWhiteSpace(s.Command)).ToList();
                Log.Info($"PowerController: applying {name} ({reason}): {steps.Count} command(s).");
                var environment = CommandEnvironment(profile, reason);

                for (int i = 0; i < steps.Count; i++)
                {
                    if (mine.IsCancellationRequested) return Superseded(profile);
                    SetStatus(new ApplyStatus(profile.Id, $"Applying {name}: command {i + 1} of {steps.Count}…", false));

                    CommandStep step = steps[i];
                    CommandResult result = await _runner.RunAsync(step.Command, TimeSpan.FromSeconds(step.TimeoutSeconds), environment,
                        step.RunElevated).ConfigureAwait(false);
                    Log.Info($"PowerController: {name} command {i + 1}{(step.RunElevated ? " (elevated)" : string.Empty)} " +
                             $"{result.Describe()} in {result.Duration.TotalSeconds:0.0} s: {step.Command}" +
                             (result.Output.Length > 0 ? $"\n{result.Output}" : string.Empty));
                    if (!result.Succeeded)
                    {
                        string skipped = i + 1 < steps.Count ? " The commands after it were skipped." : string.Empty;
                        string message = $"{name}: command {i + 1} of {steps.Count} {result.Describe()}.{skipped}";
                        SetStatus(new ApplyStatus(null, message, true));
                        Notify($"{name}: a command failed", $"Command {i + 1} of {steps.Count} {result.Describe()}.{skipped}");
                        return new ApplyResult(ApplyOutcome.Failed, message);
                    }
                }

                string done = steps.Count == 0
                    ? $"{name} is on. It has no commands to run yet."
                    : $"{name} applied at {DateTime.Now:HH:mm}.";
                SetStatus(new ApplyStatus(null, done, false));
                return new ApplyResult(ApplyOutcome.Succeeded, done);
            }
            finally
            {
                _applyGate.Release();
            }
        }

        private static ApplyResult Superseded(PowerProfile profile)
        {
            Log.Info($"PowerController: {profile.DisplayName} superseded by a newer choice; its remaining commands were skipped.");
            return new ApplyResult(ApplyOutcome.Superseded, $"Another profile was chosen before {profile.DisplayName} finished.");
        }

        private Dictionary<string, string> CommandEnvironment(PowerProfile profile, ApplyReason reason) => new()
        {
            ["PCPOWERCTL_PROFILE_NAME"] = profile.DisplayName,
            ["PCPOWERCTL_POWER_SOURCE"] = Source is { } source ? PowerSourceText.Token(source) : string.Empty,
            ["PCPOWERCTL_REASON"] = reason switch
            {
                ApplyReason.Startup => "startup",
                ApplyReason.PowerSource => "power-source",
                ApplyReason.CommandLine => "command-line",
                _ => "manual",
            },
        };

        private void SetStatus(ApplyStatus status)
        {
            Volatile.Write(ref _status, status);
            RaiseStateChanged();
        }

        private void Notify(string title, string text)
        {
            Log.Info($"Notification: {title} | {text}");
            try
            {
                _notifier.Notify(title, text);
            }
            catch (Exception ex)
            {
                Log.Error($"PowerController: the notification failed: {ex.Message}");
            }
        }

        private void RaiseStateChanged()
        {
            try
            {
                StateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error($"PowerController: a state listener failed: {ex}");
            }
        }

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            _recheckTimer.Dispose();
            _settleTimer.Dispose();
            _applyGate.Dispose();
            _sourceGate.Dispose();
            Interlocked.Exchange(ref _latestApply, null)?.Dispose();
        }
    }
}
