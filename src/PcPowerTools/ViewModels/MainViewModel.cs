using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcPowerTools.Core;
using PcPowerTools.Services;

namespace PcPowerTools.ViewModels
{
    /// <summary>
    /// The window. Every control saves at once through the service (<see cref="IPowerService"/>),
    /// and every saved change (from here, the tray menu, the other window, a <c>--profile-set</c>,
    /// a power source change) comes back through <see cref="IPowerService.SettingsChanged"/> and
    /// <see cref="Refresh"/>, which shows it. Events from other threads are posted to the UI
    /// thread first.
    ///
    /// What can be changed follows the service's <see cref="ClientRights"/> for this window: the
    /// tray's window, running as the user, shows commands that run as administrator (and the
    /// scripts) but cannot change them; "Edit as administrator" opens the administrator window,
    /// which can.
    /// </summary>
    public sealed class MainViewModel : ObservableObject, IDisposable
    {
        private readonly IPowerService _service;
        private readonly IStartupRegistration _startup;
        private readonly Action<Action> _post;
        private readonly Action _exit;
        private readonly Action<string> _openFolder;
        private readonly Action? _editAsAdministrator;
        private bool _started;

        public MainViewModel(IPowerService service, IUpdater updater, IStartupRegistration startup,
            Action<Action> post, Action exit, Action<string>? openFolder = null, Action? editAsAdministrator = null,
            bool isAdminWindow = false)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _startup = startup ?? throw new ArgumentNullException(nameof(startup));
            _post = post ?? throw new ArgumentNullException(nameof(post));
            _exit = exit ?? throw new ArgumentNullException(nameof(exit));
            _openFolder = openFolder ?? (_ => { });
            _editAsAdministrator = editAsAdministrator;
            IsAdminWindow = isAdminWindow;

            Update = new UpdateViewModel(updater, exit);
            Editor = new ProfileEditorViewModel(service, id => SelectProfileAsync(id));
            Scripts = new ScriptsViewModel(service);
            Ups = new UpsViewModel(service);
            Links = new ReadOnlyCollection<SourceLinkViewModel>(Enum.GetValues<PowerSource>()
                .Select(source => new SourceLinkViewModel(source, LinkChoices, Link))
                .ToList());

            NewProfileCommand = new RelayCommand(NewProfile, () => CanEdit);
            ReapplyCommand = new AsyncRelayCommand(ReapplyAsync, () => _service.Current.ActiveProfileId != null);
            DetectCommand = new AsyncRelayCommand(DetectAsync);
            ExitCommand = new RelayCommand(_exit);
            OpenDataFolderCommand = new RelayCommand(() => _openFolder(_service.DataFolder), () => _service.DataFolder.Length > 0);
            EditAsAdministratorCommand = new RelayCommand(() => _editAsAdministrator?.Invoke(), () => _editAsAdministrator != null);
        }

        public UpdateViewModel Update { get; }

        public ProfileEditorViewModel Editor { get; }

        public ScriptsViewModel Scripts { get; }

        /// <summary>The UPS the AC adapter is plugged into.</summary>
        public UpsViewModel Ups { get; }

        /// <summary>The big buttons, one per profile.</summary>
        public ObservableCollection<ProfileButtonViewModel> Profiles { get; } = [];

        /// <summary>"None" and every profile: what a power source can switch to.</summary>
        public ObservableCollection<ProfileChoice> LinkChoices { get; } = [];

        /// <summary>Every profile: which one the editor shows.</summary>
        public ObservableCollection<ProfileChoice> EditChoices { get; } = [];

        /// <summary>AC, USB-C, battery, UPS.</summary>
        public ReadOnlyCollection<SourceLinkViewModel> Links { get; }

        public IRelayCommand NewProfileCommand { get; }
        public IAsyncRelayCommand ReapplyCommand { get; }
        public IAsyncRelayCommand DetectCommand { get; }
        public IRelayCommand ExitCommand { get; }
        public IRelayCommand OpenDataFolderCommand { get; }
        public IRelayCommand EditAsAdministratorCommand { get; }

        /// <summary>This is the administrator window (elevated, no tray), not the tray's flyout.</summary>
        public bool IsAdminWindow { get; }

        /// <summary>The settings can be changed from here (except what runs as administrator).</summary>
        public bool CanEdit => _service.Rights >= ClientRights.Edit;

        /// <summary>Commands that run as administrator, and the scripts, can be changed from here.</summary>
        public bool CanEditElevated => _service.Rights >= ClientRights.Admin;

        /// <summary>Offers the administrator window: this window may edit, but not what runs as administrator.</summary>
        public bool ShowsEditAsAdministrator => _editAsAdministrator != null && CanEdit && !CanEditElevated;

        public bool HasProfiles => Profiles.Count > 0;

        private string? _editedProfileId;
        /// <summary>The profile the editor shows. A null is the combo box letting go of a deleted profile, and is ignored.</summary>
        public string? EditedProfileId
        {
            get => _editedProfileId;
            set
            {
                if (value == null || value == _editedProfileId) return;
                _editedProfileId = value;
                OnPropertyChanged();
                Editor.Show(_service.Current.Find(value));
            }
        }

        private string _sourceText = "…";
        /// <summary>The power source now: "AC adapter", "USB-C", "Battery", "UPS".</summary>
        public string SourceText
        {
            get => _sourceText;
            private set => SetProperty(ref _sourceText, value);
        }

        private string _sourceProblem = string.Empty;
        public string SourceProblem
        {
            get => _sourceProblem;
            private set
            {
                if (SetProperty(ref _sourceProblem, value)) OnPropertyChanged(nameof(HasSourceProblem));
            }
        }

        public bool HasSourceProblem => SourceProblem.Length > 0;

        private string _status = string.Empty;
        /// <summary>What the last switch did, or what the running one is doing.</summary>
        public string Status
        {
            get => _status;
            private set
            {
                if (SetProperty(ref _status, value)) OnPropertyChanged(nameof(HasStatus));
            }
        }

        public bool HasStatus => Status.Length > 0;

        private bool _isStatusError;
        public bool IsStatusError
        {
            get => _isStatusError;
            private set => SetProperty(ref _isStatusError, value);
        }

        /// <summary>Why the settings cannot be trusted or saved: the service is not running, a change was refused...; empty when all is well.</summary>
        public string SettingsProblem => _service.Problem ?? string.Empty;

        public bool HasSettingsProblem => SettingsProblem.Length > 0;

        private string _detectionCommand = string.Empty;
        public string DetectionCommand
        {
            get => _detectionCommand;
            set
            {
                if (SetProperty(ref _detectionCommand, value ?? string.Empty))
                    _service.TryUpdate(s => s.SourceDetectionCommand = _detectionCommand);
            }
        }

        private bool _detectionElevated;
        /// <summary>The detection command runs as administrator.</summary>
        public bool DetectionElevated
        {
            get => _detectionElevated;
            set
            {
                if (SetProperty(ref _detectionElevated, value))
                {
                    _service.TryUpdate(s => s.SourceDetectionElevated = value);
                    OnPropertyChanged(nameof(IsDetectionLocked));
                }
            }
        }

        /// <summary>The detection command runs as administrator and this window cannot change it.</summary>
        public bool IsDetectionLocked => !CanEdit || (DetectionElevated && !CanEditElevated);

        private string _detectionWarning = string.Empty;
        /// <summary>Why the service would refuse to run the elevated detection command; empty when it would not.</summary>
        public string DetectionWarning
        {
            get => _detectionWarning;
            private set
            {
                if (SetProperty(ref _detectionWarning, value)) OnPropertyChanged(nameof(HasDetectionWarning));
            }
        }

        public bool HasDetectionWarning => DetectionWarning.Length > 0;

        private bool _notifyOnSourceChange = true;
        public bool NotifyOnSourceChange
        {
            get => _notifyOnSourceChange;
            set
            {
                if (SetProperty(ref _notifyOnSourceChange, value))
                    _service.TryUpdate(s => s.NotifyOnSourceChange = value);
            }
        }

        public bool StartWithWindows
        {
            get => _startup.IsEnabled;
            set
            {
                if (!_startup.TrySetEnabled(value)) Status = "Start with Windows could not be changed; see the log.";
                OnPropertyChanged();
            }
        }

        public void Start()
        {
            if (_started) return;
            _started = true;
            _service.SettingsChanged += OnSettingsChanged;
            _service.StateChanged += OnServiceStateChanged;
            Refresh();
            ShowControllerState();
        }

        /// <summary>Switches to a profile: from a button, the tray menu or the editor's Run now.</summary>
        public Task SelectProfileAsync(string id) => _service.ApplyAsync(id);

        private Task ReapplyAsync() =>
            _service.Current.ActiveProfileId is { } id ? SelectProfileAsync(id) : Task.CompletedTask;

        private async Task DetectAsync()
        {
            PowerSourceReading reading = await _service.CheckSourceAsync();
            _post(() =>
            {
                ShowControllerState();
                if (reading.Problem == null)
                {
                    IsStatusError = false;
                    Status = $"Detected: {PowerSourceText.Describe(reading.Source)}.";
                }
                else
                {
                    SourceProblem = reading.Problem;
                }
            });
        }

        private void Link(PowerSource source, string? profileId) =>
            _service.TryUpdate(s => s.SetLinkedProfileId(source, profileId));

        private void NewProfile()
        {
            AppSettings current = _service.Current;
            if (current.Profiles.Count >= SettingsStore.MaxProfiles) return;
            var profile = new PowerProfile
            {
                Name = NewName(current),
                Color = ProfileColors.NextUnused(current.Profiles.Select(p => p.Color)),
            };
            if (_service.TryUpdate(s => s.Profiles.Add(profile))) EditedProfileId = profile.Id;
        }

        private static string NewName(AppSettings settings)
        {
            for (int n = settings.Profiles.Count + 1; ; n++)
            {
                string name = $"Profile {n}";
                if (settings.FindByNameOrId(name) == null) return name;
            }
        }

        private void OnSettingsChanged() => _post(Refresh);

        private void OnServiceStateChanged() => _post(ShowControllerState);

        /// <summary>Shows the saved settings and what this window may change.</summary>
        internal void Refresh()
        {
            AppSettings s = _service.Current;
            var sources = Enum.GetValues<PowerSource>();

            // Profile buttons, in order, kept where they still exist.
            for (int i = Profiles.Count - 1; i >= 0; i--)
            {
                if (s.Find(Profiles[i].Id) == null) Profiles.RemoveAt(i);
            }
            for (int i = 0; i < s.Profiles.Count; i++)
            {
                PowerProfile profile = s.Profiles[i];
                int at = Profiles.ToList().FindIndex(b => b.Id == profile.Id);
                ProfileButtonViewModel button;
                if (at < 0)
                {
                    button = new ProfileButtonViewModel(profile.Id, id => _ = SelectProfileAsync(id));
                    Profiles.Insert(i, button);
                }
                else
                {
                    if (at != i) Profiles.Move(at, i);
                    button = Profiles[i];
                }
                button.Name = profile.DisplayName;
                button.Color = profile.Color;
                var linked = sources.Where(src => s.LinkedProfileId(src) == profile.Id && s.CanBeOn(src));
                button.Hint = string.Join(" · ", linked.Select(PowerSourceText.Abbreviation));
                button.ShowActive(profile.Id == s.ActiveProfileId);
            }
            OnPropertyChanged(nameof(HasProfiles));
            ReapplyCommand.NotifyCanExecuteChanged();

            var named = s.Profiles.Select(p => (p.Id, p.DisplayName)).ToList();
            ChoiceList.Sync(LinkChoices, [(ProfileChoice.NoneId, "None"), .. named]);
            ChoiceList.Sync(EditChoices, named);
            foreach (SourceLinkViewModel link in Links)
            {
                link.IsEnabled = CanEdit && s.CanBeOn(link.Source);
                link.ShowLinked(s.LinkedProfileId(link.Source));
            }

            // The editor keeps its profile while it exists; otherwise the active one, or the first.
            string? edited = s.Find(_editedProfileId)?.Id ?? s.ActiveProfileId ?? s.Profiles.FirstOrDefault()?.Id;
            _editedProfileId = edited;
            OnPropertyChanged(nameof(EditedProfileId));
            Editor.Show(s.Find(edited));
            Scripts.Refresh();
            Ups.Refresh();

            SetProperty(ref _detectionCommand, s.SourceDetectionCommand, nameof(DetectionCommand));
            SetProperty(ref _detectionElevated, s.SourceDetectionElevated, nameof(DetectionElevated));
            SetProperty(ref _notifyOnSourceChange, s.NotifyOnSourceChange, nameof(NotifyOnSourceChange));
            DetectionWarning = _service.Warnings.FirstOrDefault(w => w.ProfileId == null)?.Message ?? string.Empty;

            foreach (string name in new[]
                     {
                         nameof(SettingsProblem), nameof(HasSettingsProblem), nameof(CanEdit), nameof(CanEditElevated),
                         nameof(ShowsEditAsAdministrator), nameof(IsDetectionLocked),
                     })
            {
                OnPropertyChanged(name);
            }
            NewProfileCommand.NotifyCanExecuteChanged();
            OpenDataFolderCommand.NotifyCanExecuteChanged();
        }

        /// <summary>Shows the power source and what the last switch did.</summary>
        internal void ShowControllerState()
        {
            PowerSource? source = _service.Source;
            SourceText = source is { } now ? PowerSourceText.Describe(now) : "…";
            SourceProblem = _service.SourceProblem ?? string.Empty;
            foreach (SourceLinkViewModel link in Links) link.IsCurrent = link.Source == source;

            ApplyStatus status = _service.Status;
            Status = status.Message;
            IsStatusError = status.IsError;
            Ups.Refresh();
        }

        /// <summary>The window hid: forget what was half-done in it.</summary>
        public void OnHidden()
        {
            Editor.CancelDelete();
            Scripts.CancelDelete();
        }

        public void Dispose()
        {
            _service.SettingsChanged -= OnSettingsChanged;
            _service.StateChanged -= OnServiceStateChanged;
        }
    }
}
