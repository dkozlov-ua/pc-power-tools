using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcPowerTools.Core;

namespace PcPowerTools.ViewModels
{
    /// <summary>
    /// The profile being edited: its name, colour and commands. Every change is saved at once
    /// (text as it is typed, a moment after the last key), like every other control in the window.
    /// Commands are saved by their position, which only the buttons here change. A command that
    /// runs as administrator is shown locked unless this is the administrator window, and with
    /// the reason the service would refuse to run it, if any.
    /// </summary>
    public sealed class ProfileEditorViewModel : ObservableObject
    {
        private readonly IPowerService _service;
        private readonly Func<string, Task> _apply;
        private string? _id;

        public ProfileEditorViewModel(IPowerService service, Func<string, Task> apply)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _apply = apply ?? throw new ArgumentNullException(nameof(apply));
            Swatches = new ReadOnlyCollection<ColorSwatchViewModel>(
                ProfileColors.Palette.Select(hex => new ColorSwatchViewModel(hex, chosen => Color = chosen)).ToList());
            AddStepCommand = new RelayCommand(AddStep, () => _id != null && CanEdit);
            ApplyCommand = new AsyncRelayCommand(() => _id != null ? _apply(_id) : Task.CompletedTask, () => _id != null);
            DeleteCommand = new RelayCommand(Delete, () => _id != null && CanEdit);
        }

        /// <summary>The name, the colour and the unelevated commands can be changed from here.</summary>
        public bool CanEdit => _service.Rights >= ClientRights.Edit;

        private bool _hasElevatedSteps;
        /// <summary>
        /// The name can be changed from here: commands that run as administrator see it
        /// (%PCPOWERTOOLS_PROFILE_NAME%), so a profile with any is renamed in the administrator window.
        /// </summary>
        public bool CanEditName => CanEdit && (!_hasElevatedSteps || _service.Rights >= ClientRights.Admin);

        public string? Id => _id;

        public ReadOnlyCollection<ColorSwatchViewModel> Swatches { get; }

        public ObservableCollection<StepViewModel> Steps { get; } = [];

        public IRelayCommand AddStepCommand { get; }

        /// <summary>Runs the profile's commands now (and makes it the active profile).</summary>
        public IAsyncRelayCommand ApplyCommand { get; }

        /// <summary>Asks first: the first click turns the button into "Delete?", the second deletes.</summary>
        public IRelayCommand DeleteCommand { get; }

        private string _name = string.Empty;
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value ?? string.Empty)) Save(p => p.Name = _name);
            }
        }

        private string _color = ProfileColors.Default;
        /// <summary>The colour as typed; saved once it is a colour (#RRGGBB or RRGGBB).</summary>
        public string Color
        {
            get => _color;
            set
            {
                if (!SetProperty(ref _color, value ?? string.Empty)) return;
                string? normalized = ProfileColors.Normalize(_color);
                IsColorValid = normalized != null;
                if (normalized != null) Save(p => p.Color = normalized);
                ShowSwatch(normalized);
            }
        }

        private bool _isColorValid = true;
        public bool IsColorValid
        {
            get => _isColorValid;
            private set => SetProperty(ref _isColorValid, value);
        }

        private bool _isConfirmingDelete;
        public bool IsConfirmingDelete
        {
            get => _isConfirmingDelete;
            private set
            {
                if (SetProperty(ref _isConfirmingDelete, value)) OnPropertyChanged(nameof(DeleteText));
            }
        }

        public string DeleteText => IsConfirmingDelete ? "Delete?" : "Delete";

        public bool HasSteps => Steps.Count > 0;

        /// <summary>Shows <paramref name="profile"/> (null: none to edit), keeping what is typed when it is the same profile.</summary>
        internal void Show(PowerProfile? profile)
        {
            bool other = profile?.Id != _id;
            _id = profile?.Id;
            if (other) IsConfirmingDelete = false;
            _hasElevatedSteps = profile?.Steps.Any(s => s.RunElevated && !string.IsNullOrWhiteSpace(s.Command)) == true;
            OnPropertyChanged(nameof(Id));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanEditName));
            AddStepCommand.NotifyCanExecuteChanged();
            ApplyCommand.NotifyCanExecuteChanged();
            DeleteCommand.NotifyCanExecuteChanged();
            if (profile == null)
            {
                Steps.Clear();
                OnPropertyChanged(nameof(HasSteps));
                return;
            }

            SetProperty(ref _name, profile.Name, nameof(Name));
            // The colour box keeps an unfinished colour being typed; any other change shows the saved one.
            if (other || ProfileColors.Normalize(_color) is { } typed && typed != profile.Color)
            {
                SetProperty(ref _color, profile.Color, nameof(Color));
                IsColorValid = true;
            }
            ShowSwatch(ProfileColors.Normalize(_color) ?? profile.Color);

            ClientRights rights = _service.Rights;
            IReadOnlyList<CommandWarning> warnings = _service.Warnings;
            string? Warning(int index) => warnings.FirstOrDefault(w => w.ProfileId == profile.Id && w.Step == index)?.Message;
            if (other || Steps.Count != profile.Steps.Count)
            {
                Steps.Clear();
                for (int i = 0; i < profile.Steps.Count; i++) Steps.Add(NewStep(i, profile.Steps.Count, profile.Steps[i], rights, Warning(i)));
            }
            else
            {
                for (int i = 0; i < profile.Steps.Count; i++) Steps[i].Show(i, profile.Steps.Count, profile.Steps[i], rights, Warning(i));
            }
            OnPropertyChanged(nameof(HasSteps));
        }

        private StepViewModel NewStep(int index, int count, CommandStep step, ClientRights rights, string? warning)
        {
            var vm = new StepViewModel(
                (i, command) => Save(p => { if (i < p.Steps.Count) p.Steps[i].Command = command; }),
                (i, timeout) => Save(p => { if (i < p.Steps.Count) p.Steps[i].TimeoutSeconds = timeout; }),
                (i, elevated) => Save(p => { if (i < p.Steps.Count) p.Steps[i].RunElevated = elevated; }),
                (i, offset) => Save(p => Move(p, i, offset)),
                i => Save(p => { if (i < p.Steps.Count) p.Steps.RemoveAt(i); }));
            vm.Show(index, count, step, rights, warning);
            return vm;
        }

        private static void Move(PowerProfile profile, int index, int offset)
        {
            int to = index + offset;
            if (index < 0 || index >= profile.Steps.Count || to < 0 || to >= profile.Steps.Count) return;
            (profile.Steps[index], profile.Steps[to]) = (profile.Steps[to], profile.Steps[index]);
        }

        private void AddStep() => Save(p => p.Steps.Add(new CommandStep()));

        private void Delete()
        {
            if (!IsConfirmingDelete)
            {
                IsConfirmingDelete = true;
                return;
            }
            IsConfirmingDelete = false;
            string? id = _id;
            if (id == null) return;
            _service.TryUpdate(s => s.Profiles.RemoveAll(p => p.Id == id));
        }

        /// <summary>Called when the window hides: a half-asked delete does not survive it.</summary>
        internal void CancelDelete() => IsConfirmingDelete = false;

        private void ShowSwatch(string? color)
        {
            foreach (ColorSwatchViewModel swatch in Swatches) swatch.ShowSelected(swatch.Hex == color);
        }

        private void Save(Action<PowerProfile> change)
        {
            string? id = _id;
            if (id == null) return;
            _service.TryUpdate(s =>
            {
                if (s.Find(id) is { } profile) change(profile);
            });
        }
    }

    /// <summary>
    /// One command of the profile being edited. One that runs as administrator is locked (shown,
    /// not editable) unless this window has the rights to change it; only such a window can
    /// turn <see cref="RunElevated"/> on or off.
    /// </summary>
    public sealed class StepViewModel : ObservableObject
    {
        private readonly Action<int, string> _saveCommand;
        private readonly Action<int, int> _saveTimeout;
        private readonly Action<int, bool> _saveElevated;
        private readonly Action<int, int> _move;
        private readonly Action<int> _remove;
        private int _index;
        private int _count;
        private ClientRights _rights;

        internal StepViewModel(Action<int, string> saveCommand, Action<int, int> saveTimeout, Action<int, bool> saveElevated,
            Action<int, int> move, Action<int> remove)
        {
            _saveCommand = saveCommand;
            _saveTimeout = saveTimeout;
            _saveElevated = saveElevated;
            _move = move;
            _remove = remove;
            MoveUpCommand = new RelayCommand(() => _move(_index, -1), () => IsEditable && _index > 0);
            MoveDownCommand = new RelayCommand(() => _move(_index, 1), () => IsEditable && _index < _count - 1);
            RemoveCommand = new RelayCommand(() => _remove(_index), () => IsEditable);
        }

        /// <summary>This window may change the command (and move or remove it).</summary>
        public bool IsEditable => _rights >= (RunElevated ? ClientRights.Admin : ClientRights.Edit);

        public bool IsLocked => !IsEditable;

        /// <summary>Only the administrator window can turn running as administrator on or off.</summary>
        public bool CanChangeElevation => _rights >= ClientRights.Admin;

        private bool _runElevated;
        /// <summary>The command runs as administrator (as SYSTEM, in the service).</summary>
        public bool RunElevated
        {
            get => _runElevated;
            set
            {
                if (!SetProperty(ref _runElevated, value)) return;
                _saveElevated(_index, value);
                RaiseEditability();
            }
        }

        private string _warning = string.Empty;
        /// <summary>Why the service would refuse to run this command as administrator; empty when it would not.</summary>
        public string Warning
        {
            get => _warning;
            private set
            {
                if (SetProperty(ref _warning, value)) OnPropertyChanged(nameof(HasWarning));
            }
        }

        public bool HasWarning => Warning.Length > 0;

        public IRelayCommand MoveUpCommand { get; }
        public IRelayCommand MoveDownCommand { get; }
        public IRelayCommand RemoveCommand { get; }

        /// <summary>"1", "2": the order the commands run in.</summary>
        public string Number => (_index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

        private string _command = string.Empty;
        public string Command
        {
            get => _command;
            set
            {
                if (SetProperty(ref _command, value ?? string.Empty)) _saveCommand(_index, _command);
            }
        }

        private int _timeoutSeconds = CommandStep.DefaultTimeoutSeconds;
        public int TimeoutSeconds
        {
            get => _timeoutSeconds;
            set
            {
                int clamped = Math.Clamp(value, 1, CommandStep.MaxTimeoutSeconds);
                if (SetProperty(ref _timeoutSeconds, clamped)) _saveTimeout(_index, clamped);
                else if (clamped != value) OnPropertyChanged(); // the box shows the clamped value
            }
        }

        internal void Show(int index, int count, CommandStep step, ClientRights rights, string? warning)
        {
            bool moved = index != _index || count != _count;
            _index = index;
            _count = count;
            if (moved) OnPropertyChanged(nameof(Number));
            _rights = rights;
            SetProperty(ref _command, step.Command, nameof(Command));
            SetProperty(ref _timeoutSeconds, step.TimeoutSeconds, nameof(TimeoutSeconds));
            SetProperty(ref _runElevated, step.RunElevated, nameof(RunElevated));
            Warning = step.RunElevated ? warning ?? string.Empty : string.Empty;
            RaiseEditability();
        }

        private void RaiseEditability()
        {
            OnPropertyChanged(nameof(IsEditable));
            OnPropertyChanged(nameof(IsLocked));
            OnPropertyChanged(nameof(CanChangeElevation));
            MoveUpCommand.NotifyCanExecuteChanged();
            MoveDownCommand.NotifyCanExecuteChanged();
            RemoveCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>A colour to pick for the profile.</summary>
    public sealed class ColorSwatchViewModel(string hex, Action<string> choose) : ObservableObject
    {
        public string Hex { get; } = hex;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                bool chosen = value && !_isSelected;
                if (SetProperty(ref _isSelected, value) && chosen) choose(Hex);
            }
        }

        internal void ShowSelected(bool selected) => SetProperty(ref _isSelected, selected, nameof(IsSelected));
    }
}
