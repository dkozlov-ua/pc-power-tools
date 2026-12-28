using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcPowerTools.Core;
using PcPowerTools.Services;
using PcPowerTools.TestSupport;
using PcPowerTools.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace PcPowerTools.Tests
{
    /// <summary>
    /// The real flyout and the settings flyout, built from their XAML under the app's Fluent
    /// resources and bound to a view model over fakes. They render every section (a binding or
    /// resource error shows as a missing control or a blank window) and are saved as
    /// %TEMP%\PcPowerToolsFlyout.png and %TEMP%\PcPowerToolsSettings.png for review.
    /// </summary>
    /// <remarks>Needs an interactive desktop session, like the other WPF tests.</remarks>
    public sealed class FlyoutWindowTests(ITestOutputHelper output)
    {
        [Fact]
        public void Flyout_renders_every_section_with_its_controls()
        {
            // The window takes the foreground; the UI tests' app must not be on screen then.
            using var desktop = DesktopLock.Take();
            WpfTestHost.Run(() =>
            {
                using var rig = new Rig(s =>
                {
                    s.Profiles.Add(new PowerProfile { Id = "bal", Name = "Balanced", Color = "#3B82F6" });
                    s.ActiveProfileId = "perf";
                    s.SourceDetectionCommand = "powershell -NoProfile -File C:\\Tools\\charger.ps1";
                    s.UsbCProfileId = "bal";
                    s.UpsKey = "ups/1";
                    s.UpsTitle = "Desk UPS";
                    s.UpsProfileId = "silent";
                    s.Profiles[1].Steps[1] = new CommandStep { Command = "ryzenadj --stapm-limit=25000", RunElevated = true };
                    s.Scripts.Add(new StoredScript { Name = "silent.ps1", Content = "powercfg /setactive SCHEME_MAX\n" });
                });
                using var vm = new MainViewModel(rig.Service, new FakeUpdater(), new FakeStartupRegistration(),
                    post: action => action(), exit: () => { });
                vm.Start();
                vm.EditedProfileId = "perf";
                rig.Settings.TryUpdate(s => s.Profiles[1].Steps[0].Command = "\"C:\\Program Files\\FanControl\\FanControl.exe\" -c Quiet.json");

                rig.Ups.Set(grid: false);
                var window = new MainWindow(vm) { Left = -20000, Top = -20000 };
                window.Show();
                var settings = new SettingsWindow(vm) { Left = -20000, Top = -20000 };
                settings.Show();
                WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
                try
                {
                    AssertHas(window, "Profile_Silent", "Profile_Performance", "Profile_Balanced", "Reapply", "PowerSource", "Status",
                        "OpenSettings", "Close", "Version");
                    AssertHas(settings,
                        "Link_Ac", "Link_UsbC", "Link_Battery", "Link_Ups", "UpsChoice", "UpsCode", "SaveUpsCode", "UpsInfo", "NotifyOnSourceChange", "DetectionCommand", "Detect", "DetectionElevated",
                        "DetectionInfo", "NewProfile", "EditedProfile", "ProfileName", "ProfileColor", "Swatch_#22C55E", "CommandsInfo",
                        "StepCommand_1", "StepTimeout_1", "StepUp_1", "StepDown_1", "StepRemove_1", "StepCommand_3",
                        "StepElevated_1", "StepElevated_2", "AddStep", "ApplyProfile", "DeleteProfile",
                        "ScriptsInfo", "NewScript", "EditedScript", "ScriptName", "ScriptContent", "DeleteScript",
                        "StartWithWindows", "Update", "OpenDataFolder", "Exit");
                    // The settings live in their own flyout, not the main one.
                    foreach (string id in new[] { "EditedProfile", "StartWithWindows", "Update", "OpenDataFolder", "Exit" })
                        Assert.DoesNotContain(id, Ids(window));

                    // Explanations wait behind their (i) until asked for.
                    var help = Find<FrameworkElement>(settings, "DetectionHelp");
                    Assert.False(help.IsVisible);
                    Find<System.Windows.Controls.Primitives.ToggleButton>(settings, "DetectionInfo").IsChecked = true;
                    settings.UpdateLayout();
                    Assert.True(help.IsVisible);
                    Find<System.Windows.Controls.Primitives.ToggleButton>(settings, "CommandsInfo").IsChecked = true;
                    Find<System.Windows.Controls.Primitives.ToggleButton>(settings, "ScriptsInfo").IsChecked = true;
                    settings.UpdateLayout();

                    SaveAndCheck(window, "PcPowerToolsFlyout.png");
                    SaveAndCheck(settings, "PcPowerToolsSettings.png");
                }
                finally
                {
                    window.CloseForExit();
                    settings.CloseForExit();
                }
            });
        }

        [Fact]
        public void The_flyouts_stay_in_place_on_the_screen_when_their_size_changes()
        {
            using var desktop = DesktopLock.Take();
            WpfTestHost.Run(() =>
            {
                using var rig = new Rig();
                using var vm = new MainViewModel(rig.Service, new FakeUpdater(), new FakeStartupRegistration(),
                    post: action => action(), exit: () => { });
                vm.Start();

                var window = new MainWindow(vm);
                SettingsWindow settings = window.Settings;
                try
                {
                    window.ShowFlyout();
                    window.ToggleSettings();
                    WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
                    AssertInPlace(window);
                    AssertBeside(settings, window);

                    double before = window.ActualHeight;
                    Assert.True(rig.Settings.TryUpdate(s =>
                    {
                        for (int i = 1; i <= 9; i++) s.Profiles.Add(new PowerProfile { Id = $"more-{i}", Name = $"More {i}" });
                    }));
                    OpenExplanations(settings);
                    WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
                    Assert.True(window.ActualHeight > before + 50, "the flyout did not grow");
                    AssertInPlace(window);
                    AssertBeside(settings, window);

                    // On a small screen the settings are as tall as they may be from the start, and
                    // cannot grow: they are made smaller, then let go, whatever the screen.
                    ResizeAndCheck(settings, () => AssertBeside(settings, window));
                }
                finally
                {
                    window.CloseForExit();
                }
            });
        }

        [Fact]
        public void The_administrator_window_stays_in_place_on_the_screen_when_its_size_changes()
        {
            using var desktop = DesktopLock.Take();
            WpfTestHost.Run(() =>
            {
                using var rig = new Rig();
                using var vm = new MainViewModel(rig.Service, new FakeUpdater(), new FakeStartupRegistration(),
                    post: action => action(), exit: () => { }, isAdminWindow: true);
                vm.Start();

                var window = new SettingsWindow(vm, isAdminWindow: true);
                try
                {
                    window.ShowAlone();
                    WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
                    AssertInPlace(window);

                    OpenExplanations(window);
                    WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
                    AssertInPlace(window);

                    ResizeAndCheck(window, () => AssertInPlace(window));
                }
                finally
                {
                    window.CloseForExit();
                }
            });
        }

        [Fact]
        public void The_tests_never_start_the_real_app()
        {
            using var desktop = DesktopLock.Take();
            WpfTestHost.Run(() =>
            {
                WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));

                // Every test closes its own windows: one that is left was opened by App.OnStartup.
                Assert.Empty(Application.Current.Windows.OfType<MainWindow>());
            });
        }

        private static void OpenExplanations(Window settings)
        {
            foreach (string id in new[] { "DetectionInfo", "UpsInfo", "CommandsInfo", "ScriptsInfo" })
                Find<System.Windows.Controls.Primitives.ToggleButton>(settings, id).IsChecked = true;
        }

        private static void ResizeAndCheck(Window window, Action check)
        {
            double tallest = window.MaxHeight, before = window.ActualHeight;
            window.MaxHeight = before - 150;
            WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
            Assert.True(window.ActualHeight < before - 100, $"{window.Title} did not shrink");
            check();

            window.MaxHeight = tallest;
            WpfTestHost.Pump(TimeSpan.FromMilliseconds(300));
            Assert.True(window.ActualHeight > before - 50, $"{window.Title} did not grow back");
            check();
        }

        /// <summary>In the notification area's corner of the screen, and whole.</summary>
        private static void AssertInPlace(Window window)
        {
            Assert.True(FlyoutPlacement.TryGetAreas(window, out Rect workArea, out Rect bounds));
            AssertAt(window, workArea, FlyoutPlacement.Place(workArea, new Size(window.ActualWidth, window.ActualHeight),
                FlyoutPlacement.TrayCorner(bounds, workArea)));
        }

        /// <summary>Beside the main flyout, and whole.</summary>
        private static void AssertBeside(Window settings, Window main)
        {
            Assert.True(FlyoutPlacement.TryGetAreas(settings, out Rect workArea, out _));
            AssertAt(settings, workArea, FlyoutPlacement.Beside(workArea,
                new Rect(main.Left, main.Top, main.ActualWidth, main.ActualHeight), new Size(settings.ActualWidth, settings.ActualHeight)));
        }

        private static void AssertAt(Window window, Rect workArea, Point expected)
        {
            Assert.True(window.IsVisible, $"{window.Title} is hidden.");
            var at = new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight);
            // Windows are placed on whole pixels.
            Assert.True(Math.Abs(at.Left - expected.X) <= 1.5 && Math.Abs(at.Top - expected.Y) <= 1.5, $"{window.Title} at {at} is not at {expected}.");
            workArea.Inflate(1.5, 1.5);
            Assert.True(workArea.Contains(at), $"{window.Title} at {at} is outside {workArea}.");
        }

        private static HashSet<string> Ids(Window window) =>
            Descendants(window).Select(AutomationProperties.GetAutomationId).Where(id => !string.IsNullOrEmpty(id)).ToHashSet();

        private static void AssertHas(Window window, params string[] ids)
        {
            HashSet<string> present = Ids(window);
            foreach (string id in ids) Assert.Contains(id, present);
        }

        private static T Find<T>(Window window, string id) where T : DependencyObject =>
            Descendants(window).OfType<T>().First(e => AutomationProperties.GetAutomationId(e) == id);

        private void SaveAndCheck(Window window, string name)
        {
            if (!window.IsVisible) window.Show();
            window.UpdateLayout();
            var bitmap = Render(window);
            string path = Path.Combine(Path.GetTempPath(), name);
            using (var file = File.Create(path))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(file);
            }
            output.WriteLine($"{window.Title} rendered to {path}");

            // Text and controls were drawn: plenty of pixels differ from the background.
            Assert.True(DistinctFromCorner(bitmap) > 0.03, $"{name} rendered (almost) blank.");
        }

        private static RenderTargetBitmap Render(Window window)
        {
            var root = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap(
                (int)(root.ActualWidth * 2), (int)(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                context.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            bitmap.Render(visual);
            return bitmap;
        }

        private static double DistinctFromCorner(BitmapSource bitmap)
        {
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            uint corner = BitConverter.ToUInt32(pixels, 0);
            int differing = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (BitConverter.ToUInt32(pixels, i) != corner) differing++;
            }
            return differing / (double)(pixels.Length / 4);
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                yield return child;
                foreach (DependencyObject grandchild in Descendants(child))
                    yield return grandchild;
            }
        }
    }
}
