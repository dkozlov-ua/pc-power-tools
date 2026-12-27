using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using PcPowerTools.Core;

namespace PcPowerTools.ViewModels
{
    /// <summary>One of the big profile buttons: choosing it switches to the profile.</summary>
    public sealed class ProfileButtonViewModel(string id, Action<string> select) : ObservableObject
    {
        public string Id { get; } = id;

        private string _name = string.Empty;
        public string Name
        {
            get => _name;
            internal set => SetProperty(ref _name, value);
        }

        private string _color = ProfileColors.Default;
        /// <summary>#RRGGBB.</summary>
        public string Color
        {
            get => _color;
            internal set => SetProperty(ref _color, value);
        }

        private string _hint = string.Empty;
        /// <summary>The power sources that switch to it, "AC · Battery"; or what it does when none does.</summary>
        public string Hint
        {
            get => _hint;
            internal set => SetProperty(ref _hint, value);
        }

        private bool _isActive;
        /// <summary>Bound to the button. The user checking it switches to the profile; unchecking is the other button's doing.</summary>
        public bool IsActive
        {
            get => _isActive;
            set
            {
                bool choose = value && !_isActive;
                if (SetProperty(ref _isActive, value) && choose) select(Id);
            }
        }

        internal void ShowActive(bool active) => SetProperty(ref _isActive, active, nameof(IsActive));
    }

    /// <summary>An entry of a profile picker: a profile, or "None" (an empty id).</summary>
    public sealed class ProfileChoice(string id, string name) : ObservableObject
    {
        public const string NoneId = "";

        public string Id { get; } = id;

        private string _name = name;
        public string Name
        {
            get => _name;
            internal set => SetProperty(ref _name, value);
        }

        /// <summary>The name: what UI Automation (Narrator, the UI tests) calls a combo box item.</summary>
        public override string ToString() => Name;
    }

    /// <summary>"On AC adapter: [profile]": which profile a power source switches to.</summary>
    public sealed class SourceLinkViewModel(PowerSource source, ObservableCollection<ProfileChoice> choices, Action<PowerSource, string?> link)
        : ObservableObject
    {
        public PowerSource Source { get; } = source;

        public string Label { get; } = "On " + PowerSourceText.Describe(source).ToLowerInvariant()
            .Replace("ac adapter", "AC adapter", StringComparison.Ordinal)
            .Replace("usb-c", "USB-C", StringComparison.Ordinal)
            .Replace("ups", "UPS", StringComparison.Ordinal);

        public ObservableCollection<ProfileChoice> Choices { get; } = choices;

        private string _selectedId = ProfileChoice.NoneId;
        /// <summary>The linked profile's id, or "" for none. A null is the combo box letting go of a removed item, and is ignored.</summary>
        public string? SelectedId
        {
            get => _selectedId;
            set
            {
                if (value == null || value == _selectedId) return;
                _selectedId = value;
                OnPropertyChanged();
                link(Source, value.Length == 0 ? null : value);
            }
        }

        private bool _isEnabled = true;
        public bool IsEnabled
        {
            get => _isEnabled;
            internal set => SetProperty(ref _isEnabled, value);
        }

        private bool _isCurrent;
        /// <summary>The PC runs on this source now.</summary>
        public bool IsCurrent
        {
            get => _isCurrent;
            internal set => SetProperty(ref _isCurrent, value);
        }

        internal void ShowLinked(string? id)
        {
            _selectedId = id ?? ProfileChoice.NoneId;
            // Raised even when unchanged: a refreshed choice list leaves the combo box with no selection.
            OnPropertyChanged(nameof(SelectedId));
        }
    }

    internal static class ChoiceList
    {
        /// <summary>
        /// Makes <paramref name="list"/> hold <paramref name="wanted"/> in order, keeping the
        /// entries that are still wanted (a combo box keeps its selection) and renaming them.
        /// </summary>
        public static void Sync(ObservableCollection<ProfileChoice> list, IReadOnlyList<(string Id, string Name)> wanted)
        {
            var ids = wanted.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (!ids.Contains(list[i].Id)) list.RemoveAt(i);
            }
            for (int i = 0; i < wanted.Count; i++)
            {
                var (id, name) = wanted[i];
                int at = IndexOf(list, id);
                if (at < 0) list.Insert(i, new ProfileChoice(id, name));
                else
                {
                    if (at != i) list.Move(at, i);
                    list[i].Name = name;
                }
            }
        }

        private static int IndexOf(ObservableCollection<ProfileChoice> list, string id)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == id) return i;
            }
            return -1;
        }
    }
}
