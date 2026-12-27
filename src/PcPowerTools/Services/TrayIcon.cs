using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using Hardcodet.Wpf.TaskbarNotification;
using PcPowerTools.Core;

namespace PcPowerTools.Services
{
    /// <summary>
    /// The notification-area icon, in the active profile's colour (grey while none is). A left
    /// click opens or closes the window; the right-click menu switches the profile and exits.
    /// Its balloon is how the app notifies: Windows 10 and 11 show it as a toast that stays in
    /// the notification center, as G-Helper does.
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        private readonly TaskbarIcon _icon;
        private readonly ContextMenu _menu;
        private readonly MenuItem _open;
        private readonly MenuItem _exit;
        private readonly Action<string> _selectProfile;
        private string? _shownColor;
        private System.Drawing.Icon? _drawn;

        public TrayIcon(Action toggleWindow, Action showWindow, Action<string> selectProfile, Action exit)
        {
            _selectProfile = selectProfile;
            _open = new MenuItem { Header = "Open PC power tools", FontWeight = FontWeights.SemiBold };
            _open.Click += (_, _) => showWindow();
            _exit = new MenuItem { Header = "Exit" };
            _exit.Click += (_, _) => exit();
            _menu = new ContextMenu();

            _icon = new TaskbarIcon
            {
                ToolTipText = "PC power tools",
                ContextMenu = _menu,
                MenuActivation = PopupActivationMode.RightClick,
                // A single click acts at once instead of waiting out the double-click time.
                NoLeftClickDelay = true,
                LeftClickCommand = new RelayCommand(toggleWindow),
            };
            // No hover tooltip. Hardcodet does not let the shell draw one: it opens a WPF ToolTip
            // at the mouse each time Explorer sends NIN_POPUPOPEN, and Explorer sends those
            // spuriously after a wake or an unlock (Display tools found that). ToolTipText still goes to the
            // shell, as the icon's name for Narrator and the taskbar settings.
            _icon.PreviewTrayToolTipOpen += (_, e) => e.Handled = true;
            Update(new AppSettings());
        }

        internal TaskbarIcon Icon => _icon;

        /// <summary>The colour the icon shows now.</summary>
        internal string? ShownColor => _shownColor;

        /// <summary>Shows the active profile: the icon's colour, its name for the shell, the menu.</summary>
        public void Update(AppSettings settings)
        {
            PowerProfile? active = settings.Find(settings.ActiveProfileId);
            _icon.ToolTipText = active != null ? $"PC power tools · {active.DisplayName}" : "PC power tools";

            string color = active?.Color ?? ProfileColors.NoProfile;
            // Only on a change: a new icon makes the shell redraw it.
            if (!string.Equals(color, _shownColor, StringComparison.Ordinal))
            {
                System.Drawing.Icon drawn = TrayIconRenderer.CreateIcon(color, NativeMethods.SmallIconSize);
                _icon.Icon = drawn;
                _drawn?.Dispose();
                _drawn = drawn;
                _shownColor = color;
            }

            var items = new List<object> { _open, new Separator() };
            foreach (PowerProfile profile in settings.Profiles)
            {
                string id = profile.Id;
                // Not IsCheckable: a click would flip the mark itself. Clicking the active
                // profile runs its commands again.
                var item = new MenuItem
                {
                    Header = profile.DisplayName,
                    IsChecked = id == settings.ActiveProfileId,
                };
                item.Click += (_, _) => _selectProfile(id);
                items.Add(item);
            }
            if (settings.Profiles.Count > 0) items.Add(new Separator());
            items.Add(_exit);

            _menu.Items.Clear();
            foreach (object item in items) _menu.Items.Add(item);
        }

        public void Notify(string title, string text)
        {
            if (_drawn != null) _icon.ShowBalloonTip(title, text, _drawn, largeIcon: false);
            else _icon.ShowBalloonTip(title, text, BalloonIcon.None);
        }

        public void Dispose()
        {
            _icon.Dispose();
            _drawn?.Dispose();
        }
    }
}
