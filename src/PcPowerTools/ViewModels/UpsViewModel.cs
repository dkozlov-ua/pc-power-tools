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
    /// The UPS under Power source: UPS Tools' sharing code, which is entered here but never shown
    /// again (the service does not send it back), and which of the UPSes it finds to follow.
    /// </summary>
    public sealed class UpsViewModel : ObservableObject
    {
        private readonly IPowerService _service;

        public UpsViewModel(IPowerService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            SaveCodeCommand = new AsyncRelayCommand(() => SetCodeAsync(Code), () => CanEdit && !string.IsNullOrWhiteSpace(Code));
            ForgetCodeCommand = new AsyncRelayCommand(() => SetCodeAsync(null), () => CanEdit && HasCode);
        }

        /// <summary>"None", the UPSes found, and the chosen one even while it is not.</summary>
        public ObservableCollection<ProfileChoice> Choices { get; } = [];

        public IAsyncRelayCommand SaveCodeCommand { get; }

        public IAsyncRelayCommand ForgetCodeCommand { get; }

        public bool CanEdit => _service.Rights >= ClientRights.Edit;

        /// <summary>A UPS can be chosen: there is a code to find them with, or one chosen to let go of.</summary>
        public bool CanChoose => CanEdit && (HasCode || _selectedKey.Length > 0);

        private string _code = string.Empty;
        /// <summary>The code being entered; cleared once it is saved.</summary>
        public string Code
        {
            get => _code;
            set
            {
                if (!SetProperty(ref _code, value ?? string.Empty)) return;
                CodeProblem = string.Empty;
                SaveCodeCommand.NotifyCanExecuteChanged();
            }
        }

        private string _codeProblem = string.Empty;
        /// <summary>Why the code entered was not saved.</summary>
        public string CodeProblem
        {
            get => _codeProblem;
            private set
            {
                if (SetProperty(ref _codeProblem, value)) OnPropertyChanged(nameof(HasCodeProblem));
            }
        }

        public bool HasCodeProblem => CodeProblem.Length > 0;

        private bool _hasCode;
        public bool HasCode
        {
            get => _hasCode;
            private set
            {
                if (!SetProperty(ref _hasCode, value)) return;
                OnPropertyChanged(nameof(CodeLabel));
                ForgetCodeCommand.NotifyCanExecuteChanged();
            }
        }

        public string CodeLabel => HasCode ? "UPS Tools sharing code (saved; enter another to replace it)" : "UPS Tools sharing code";

        private string _selectedKey = ProfileChoice.NoneId;
        /// <summary>The chosen UPS, or "" for none. A null is the combo box letting go of a removed item, and is ignored.</summary>
        public string? SelectedKey
        {
            get => _selectedKey;
            set
            {
                if (value == null || value == _selectedKey) return;
                _selectedKey = value;
                OnPropertyChanged();
                string? title = Choices.FirstOrDefault(c => c.Id == value)?.Name;
                _service.TryUpdate(s =>
                {
                    s.UpsKey = value.Length == 0 ? null : value;
                    s.UpsTitle = value.Length == 0 ? null : title;
                });
            }
        }

        private string _status = string.Empty;
        /// <summary>How the chosen UPS is, or what to do next.</summary>
        public string Status
        {
            get => _status;
            private set
            {
                if (SetProperty(ref _status, value)) OnPropertyChanged(nameof(HasStatus));
            }
        }

        public bool HasStatus => Status.Length > 0;

        private string _problem = string.Empty;
        public string Problem
        {
            get => _problem;
            private set
            {
                if (SetProperty(ref _problem, value)) OnPropertyChanged(nameof(HasProblem));
            }
        }

        public bool HasProblem => Problem.Length > 0;

        private async Task SetCodeAsync(string? code)
        {
            string? problem = await _service.SetUpsCodeAsync(code);
            if (problem == null) Code = string.Empty;
            CodeProblem = problem ?? string.Empty;
        }

        /// <summary>Shows the settings and what the service says about the UPS.</summary>
        internal void Refresh()
        {
            AppSettings settings = _service.Current;
            UpsState ups = _service.Ups;
            HasCode = ups.HasCode;

            string selected = settings.UpsKey ?? ProfileChoice.NoneId;
            var wanted = new List<(string Id, string Name)> { (ProfileChoice.NoneId, "None") };
            wanted.AddRange(ups.Found.Select(u => (u.Key, u.Title)));
            if (settings.UpsKey is { } key && ups.Found.All(u => u.Key != key)) wanted.Add((key, settings.UpsTitle ?? key));
            bool listChanged = !wanted.SequenceEqual(Choices.Select(c => (c.Id, c.Name)));
            if (listChanged) ChoiceList.Sync(Choices, wanted);
            if (listChanged || selected != _selectedKey)
            {
                // Raised even when unchanged: a changed list may leave the combo box with no selection.
                _selectedKey = selected;
                OnPropertyChanged(nameof(SelectedKey));
            }

            Status = Describe(settings, ups);
            Problem = ups.Problem ?? string.Empty;
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanChoose));
            SaveCodeCommand.NotifyCanExecuteChanged();
            ForgetCodeCommand.NotifyCanExecuteChanged();
        }

        private static string Describe(AppSettings settings, UpsState ups)
        {
            if (settings.UpsKey == null)
            {
                if (!ups.HasCode) return string.Empty;
                if (ups.Found.Count > 0) return "Choose the UPS the AC adapter is plugged into.";
                return ups.Problem == null ? "Looking for UPS Tools on the network…" : string.Empty;
            }
            if (!ups.HasCode) return "Enter the sharing code to follow it.";
            if (ups.IsAnswering)
            {
                return (ups.GridPresent == false ? "The grid is lost: running on its battery" : "On the grid") + $". Read through {ups.Via}.";
            }
            if (ups.Problem == null) return "Waiting for its first reading…";
            return ups.GridPresent == false
                ? "Not answering. The grid was lost when it last did, which counts until it answers again."
                : "Not answering. It counts as on the grid until it answers again.";
        }
    }
}
