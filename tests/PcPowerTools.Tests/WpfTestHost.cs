using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace PcPowerTools.Tests;

/// <summary>Shared STA and dispatcher harness for WPF structure/layout regression tests.</summary>
internal static class WpfTestHost
{
    // One STA thread for every WPF test, kept alive for the whole run. The first test to need
    // the App creates it on this thread, and its theme resources (brushes that cannot be frozen)
    // belong to it; a test on a thread of its own would then fail with "cannot access Freezable
    // across threads" as soon as an element picked up an implicit style, depending on test order.
    private static readonly Lazy<Dispatcher> Host = new(StartDispatcher);

    internal static void Run(Action body)
    {
        ExceptionDispatchInfo? failure = null;
        Host.Value.Invoke(() =>
        {
            try
            {
                EnsureApp();
                body();
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        failure?.Throw();
    }

    /// <summary>
    /// The app's resources, for the windows a test builds. Before anything else, as in the app: the
    /// first control a process makes settles the default font size, 14 with the app's theme and 12
    /// without, and the tests run in any order.
    /// Never set <see cref="App.IsStartedByMain"/> here: the next pump would start the real app in the
    /// test process, which talks to the installed service, puts an icon in the tray, and opens a
    /// flyout that takes the focus from the test's.
    /// </summary>
    private static void EnsureApp()
    {
        if (Application.Current == null) new App().InitializeComponent();
    }

    internal static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = duration,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static Dispatcher StartDispatcher()
    {
        Dispatcher? dispatcher = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "WPF tests",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }
}
