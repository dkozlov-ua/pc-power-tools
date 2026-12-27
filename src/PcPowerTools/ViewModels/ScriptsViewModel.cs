using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcPowerTools.Core;

namespace PcPowerTools.ViewModels
{
    /// <summary>
    /// The stored scripts (<see cref="StoredScript"/>): files the service keeps in its scripts
    /// folder, where only administrators can change them, so elevated commands can run them
    /// safely. Any command may run one, so only the administrator window can add or change them;
    /// elsewhere they are shown read-only. Every change is saved at once, like the rest.
    /// </summary>
    public sealed class ScriptsViewModel : ObservableObject
    {
        public const string NameHint = "A script needs a file name such as silent.ps1 or fan.cmd; until it has one it is not written.";

        private readonly IPowerService _service;
        private string? _id;

        public ScriptsViewModel(IPowerService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            NewScriptCommand = new RelayCommand(NewScript, () => CanEdit && _service.Current.Scripts.Count < 50);
            DeleteCommand = new RelayCommand(Delete, () => CanEdit && _id != null);
        }

        /// <summary>Every script: which one the editor shows.</summary>
        public ObservableCollection<ProfileChoice> Choices { get; } = [];

        public IRelayCommand NewScriptCommand { get; }

        /// <summary>Asks first: the first click turns the button into "Delete?", the second deletes.</summary>
        public IRelayCommand DeleteCommand { get; }

        /// <summary>Scripts can be added and changed here: the administrator window.</summary>
        public bool CanEdit => _service.Rights >= ClientRights.Admin;

        public bool IsReadOnly => !CanEdit;

        public bool HasScripts => Choices.Count > 0;

        /// <summary>Where the scripts are, for the commands that run them.</summary>
        public string FolderText => _service.ScriptsFolder.Length == 0
            ? "Commands find these files in %PCPOWERTOOLS_SCRIPTS%."
            : $"Commands find these files in %PCPOWERTOOLS_SCRIPTS% ({_service.ScriptsFolder}). Elevated commands start in that folder.";

        /// <summary>The script the editor shows. A null is the combo box letting go of a deleted script, and is ignored.</summary>
        public string? EditedScriptId
        {
            get => _id;
            set
            {
                if (value == null || value == _id) return;
                _id = value;
                OnPropertyChanged();
                Show(_service.Current.FindScript(value), other: true);
            }
        }

        private string _name = string.Empty;
        public string Name
        {
            get => _name;
            set
            {
                if (!SetProperty(ref _name, value ?? string.Empty)) return;
                Save(s => s.Name = _name);
                OnPropertyChanged(nameof(NameProblem));
                OnPropertyChanged(nameof(HasNameProblem));
            }
        }

        public string NameProblem => _id != null && !ScriptNames.IsValid(Name) ? NameHint : string.Empty;

        public bool HasNameProblem => NameProblem.Length > 0;

        private string _content = string.Empty;
        public string Content
        {
            get => _content;
            set
            {
                if (SetProperty(ref _content, value ?? string.Empty)) Save(s => s.Content = _content);
            }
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

        /// <summary>Shows the saved scripts: the editor keeps its script while it exists, otherwise the first.</summary>
        internal void Refresh()
        {
            AppSettings settings = _service.Current;
            ChoiceList.Sync(Choices, settings.Scripts.Select(s => (s.Id, s.Name.Length > 0 ? s.Name : "(no name)")).ToList());
            StoredScript? shown = settings.FindScript(_id) ?? settings.Scripts.FirstOrDefault();
            bool other = shown?.Id != _id;
            _id = shown?.Id;
            OnPropertyChanged(nameof(EditedScriptId));
            Show(shown, other);

            foreach (string name in new[] { nameof(HasScripts), nameof(CanEdit), nameof(IsReadOnly), nameof(FolderText) })
                OnPropertyChanged(name);
            NewScriptCommand.NotifyCanExecuteChanged();
            DeleteCommand.NotifyCanExecuteChanged();
        }

        private void Show(StoredScript? script, bool other)
        {
            if (other) IsConfirmingDelete = false;
            SetProperty(ref _name, script?.Name ?? string.Empty, nameof(Name));
            SetProperty(ref _content, script?.Content ?? string.Empty, nameof(Content));
            OnPropertyChanged(nameof(NameProblem));
            OnPropertyChanged(nameof(HasNameProblem));
            DeleteCommand.NotifyCanExecuteChanged();
        }

        private void NewScript()
        {
            AppSettings current = _service.Current;
            string name = Enumerable.Range(1, 1000).Select(n => $"script{n}.ps1")
                .First(n => !current.Scripts.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)));
            var script = new StoredScript
            {
                Name = name,
                Content = $"# Run it from a command: powershell -NoProfile -ExecutionPolicy Bypass -File \"%PCPOWERTOOLS_SCRIPTS%\\{name}\"\n",
            };
            if (_service.TryUpdate(s => s.Scripts.Add(script))) EditedScriptId = script.Id;
        }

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
            _service.TryUpdate(s => s.Scripts.RemoveAll(x => x.Id == id));
        }

        /// <summary>Called when the window hides: a half-asked delete does not survive it.</summary>
        internal void CancelDelete() => IsConfirmingDelete = false;

        private void Save(Action<StoredScript> change)
        {
            string? id = _id;
            if (id == null) return;
            _service.TryUpdate(s =>
            {
                if (s.FindScript(id) is { } script) change(script);
            });
        }
    }
}
