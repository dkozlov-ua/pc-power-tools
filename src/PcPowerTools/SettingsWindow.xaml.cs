using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using PcPowerTools.Services;
using PcPowerTools.ViewModels;

namespace PcPowerTools
{
    /// <summary>
    /// The settings: the power source, the profiles' commands and the scripts, and the app's own
    /// (Start with Windows, updates, the data folder, Exit) in the footer. In the tray app
    /// it is a second flyout, owned by the main one (<see cref="MainWindow"/>) and opened beside
    /// it by its gear; Esc or its close button hides only it, and the main flyout hides both.
    ///
    /// The administrator window is this window alone, without the footer, in a process of its own, elevated: it
    /// opens by the notification area, stays open when it loses focus, has a taskbar button,
    /// and closing it (or Esc) ends that process.
    /// </summary>
    public partial class SettingsWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly bool _isAdminWindow;
        private bool _placed;
        private bool _closing;

        public SettingsWindow(MainViewModel viewModel, bool isAdminWindow = false)
        {
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            _isAdminWindow = isAdminWindow;
            InitializeComponent();
            DataContext = viewModel;

            SourceInitialized += (_, _) => NativeMethods.TryRoundCorners(new WindowInteropHelper(this).Handle);

            // An explanation behind an (i), a command or a script makes it taller while it is open:
            // downwards, by itself, and off the screen.
            SizeChanged += (_, _) =>
            {
                if (_placed) MoveIntoPlace();
            };
            if (isAdminWindow)
            {
                Title = "PC power tools (administrator)";
                ShowInTaskbar = true;
                Topmost = false;
            }
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) Dismiss();
            };
        }

        /// <summary>Opens beside <paramref name="main"/>, as G-Helper opens its extra settings.</summary>
        public void ShowBeside(Window main)
        {
            ArgumentNullException.ThrowIfNull(main);
            // Owned by the main flyout: always above it. Set only now: WPF takes as owner only a window that has been shown.
            if (Owner == null) Owner = main;
            ShowInPlace();
        }

        /// <summary>The administrator window: opens by the notification area, like the tray's flyout would.</summary>
        public void ShowAlone() => ShowInPlace();

        private void ShowInPlace()
        {
            if (!IsVisible)
            {
                // Off-screen first: the size it lays out to decides where it goes.
                Left = -32000;
                Top = -32000;
                Show();
                if (FlyoutPlacement.TryGetAreas(this, out Rect workArea, out _))
                {
                    MaxHeight = FlyoutPlacement.MaxHeight(workArea);
                    UpdateLayout();
                    MoveIntoPlace();
                    _placed = true;
                }
            }
            Activate();
        }

        /// <summary>Beside the main flyout, or, without one (the administrator window), by the notification area.</summary>
        private void MoveIntoPlace()
        {
            if (!FlyoutPlacement.TryGetAreas(this, out Rect workArea, out Rect bounds)) return;
            var size = new Size(ActualWidth, ActualHeight);
            Point position = Owner is { } main
                ? FlyoutPlacement.Beside(workArea, new Rect(main.Left, main.Top, main.ActualWidth, main.ActualHeight), size)
                : FlyoutPlacement.Place(workArea, size, FlyoutPlacement.TrayCorner(bounds, workArea));
            Left = position.X;
            Top = position.Y;
        }

        /// <summary>Hides the settings flyout (never the administrator window: that closes).</summary>
        public void HideFlyout()
        {
            if (_isAdminWindow || !IsVisible) return;
            _placed = false;
            Hide();
            _viewModel.OnHidden();
        }

        /// <summary>Esc or the close button: the settings flyout hides, back to the main one; the administrator window closes.</summary>
        private void Dismiss()
        {
            if (_isAdminWindow)
            {
                CloseForExit();
                return;
            }
            HideFlyout();
            Owner?.Activate();
        }

        /// <summary>Lets the window close: when the app exits, or the administrator window is closed.</summary>
        public void CloseForExit()
        {
            _closing = true;
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            // Alt+F4 hides the settings flyout like any other way of dismissing it.
            if (!_closing && !_isAdminWindow)
            {
                e.Cancel = true;
                HideFlyout();
            }
            base.OnClosing(e);
        }

        private void Hide_Click(object sender, RoutedEventArgs e) => Dismiss();
    }
}
