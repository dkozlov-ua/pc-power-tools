using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using PcPowerTools.Services;
using PcPowerTools.ViewModels;

namespace PcPowerTools
{
    /// <summary>
    /// The flyout: opens by the notification area, hides when it loses focus (or on Esc), and
    /// is never closed while the app runs. Display tools', which is G-Helper's in WPF. Its gear opens
    /// the settings flyout (<see cref="SettingsWindow"/>) beside it; the two count as one: they
    /// hide together once neither has the focus.
    /// </summary>
    public partial class MainWindow : Window
    {
        // A tray click first deactivates (and so hides) an open flyout, then arrives as a
        // click. Within this long after hiding, a click means "close it", not "open it again".
        private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(300);

        private readonly MainViewModel _viewModel;
        private readonly SettingsWindow _settings;
        private DateTime _hiddenAtUtc = DateTime.MinValue;
        private bool _placed;
        private bool _closing;

        public MainWindow(MainViewModel viewModel)
        {
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            InitializeComponent();
            DataContext = viewModel;
            _settings = new SettingsWindow(viewModel);

            SourceInitialized += (_, _) => NativeMethods.TryRoundCorners(new WindowInteropHelper(this).Handle);

            // It grows while it is open (a new profile, a problem): downwards, by itself, and off the screen.
            SizeChanged += (_, _) =>
            {
                if (_placed) MoveIntoPlace();
            };
            Deactivated += (_, _) => HideIfNeitherActive();
            _settings.Deactivated += (_, _) => HideIfNeitherActive();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) HideFlyout();
            };
        }

        /// <summary>The settings flyout beside this one.</summary>
        public SettingsWindow Settings => _settings;

        /// <summary>Opens the flyout, or closes it if it is open (a tray click).</summary>
        public void Toggle()
        {
            if (IsVisible)
            {
                HideFlyout();
                return;
            }
            if (DateTime.UtcNow - _hiddenAtUtc < ReopenGuard) return;
            ShowFlyout();
        }

        public void ShowFlyout()
        {
            if (!IsVisible)
            {
                // Shown off-screen first: the size it lays out to decides where it goes, and it
                // must not flash where it was last.
                Left = -32000;
                Top = -32000;
                Show();
                Place();
            }
            Activate();
        }

        /// <summary>Hides this flyout and the settings beside it.</summary>
        public void HideFlyout()
        {
            _settings.HideFlyout();
            if (!IsVisible) return;
            _hiddenAtUtc = DateTime.UtcNow;
            _placed = false;
            Hide();
            _viewModel.OnHidden();
        }

        /// <summary>Opens the settings beside this flyout, or closes them if they are open.</summary>
        public void ToggleSettings()
        {
            if (_settings.IsVisible) _settings.HideFlyout();
            else _settings.ShowBeside(this);
        }

        /// <summary>
        /// Focus moving from one flyout to the other deactivates the first before it activates the
        /// second: look once both have had their say.
        /// </summary>
        private void HideIfNeitherActive() =>
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!IsActive && !_settings.IsActive) HideFlyout();
            });

        /// <summary>Lets the windows close: only when the app exits.</summary>
        public void CloseForExit()
        {
            _closing = true;
            _settings.CloseForExit();
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            // Alt+F4 hides the flyout like any other way of dismissing it.
            if (!_closing)
            {
                e.Cancel = true;
                HideFlyout();
            }
            base.OnClosing(e);
        }

        private void Hide_Click(object sender, RoutedEventArgs e) => HideFlyout();

        private void Settings_Click(object sender, RoutedEventArgs e) => ToggleSettings();

        private void Place()
        {
            if (!FlyoutPlacement.TryGetAreas(this, out Rect workArea, out _)) return;
            MaxHeight = FlyoutPlacement.MaxHeight(workArea);
            UpdateLayout();
            MoveIntoPlace();
            _placed = true;
        }

        private void MoveIntoPlace()
        {
            if (!FlyoutPlacement.TryGetAreas(this, out Rect workArea, out Rect bounds)) return;
            Point position = FlyoutPlacement.Place(workArea, new Size(ActualWidth, ActualHeight), FlyoutPlacement.TrayCorner(bounds, workArea));
            Left = position.X;
            Top = position.Y;
        }
    }
}
