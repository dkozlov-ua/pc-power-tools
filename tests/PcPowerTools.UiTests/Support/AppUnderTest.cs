using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Microsoft.Win32;
using PcPowerTools.Core;
using PcPowerTools.TestSupport;

[assembly: CollectionBehavior(DisableTestParallelization = true)] // one app on the desktop at a time

namespace PcPowerTools.UiTests.Support;

/// <summary>
/// PcPowerTools.Service.exe in console mode and PcPowerTools.exe, started as their own instance
/// (PCPOWERTOOLS_INSTANCE: their own data folder, single-instance names, service pipe and Start with
/// Windows value) on a simulated power line (PCPOWERTOOLS_SIMULATOR: power.json), so neither the
/// user's app and service nor the real charger is involved. The service gives every client the
/// rights a test asks for (admin unless it says otherwise), so the tests behave the same from an
/// elevated shell or not. The seeded profiles' commands only append a line to <see cref="RanFile"/>.
/// Everything is removed afterwards.
/// </summary>
internal sealed class AppUnderTest : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static int _count;

    public static string Exe { get; } = Path.Combine(AppContext.BaseDirectory, "PcPowerTools.exe");
    public static string ServiceExe { get; } = Path.Combine(AppContext.BaseDirectory, "PcPowerTools.Service.exe");

    public string Instance { get; } = $"e2e-{Environment.ProcessId}-{Interlocked.Increment(ref _count)}";
    public string Work { get; }
    public string PowerFile => Path.Combine(Work, "power.json");
    public string RanFile => Path.Combine(Work, "ran.txt");
    public string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcPowerTools-" + Instance);
    public string SettingsFile => Path.Combine(DataFolder, "settings.json");
    public string LogFile => Path.Combine(DataFolder, "app.log");
    public string ServiceLogFile => Path.Combine(DataFolder, "service.log");
    public string ScriptsFolder => Path.Combine(DataFolder, "scripts");
    public string RunValueName => "PcPowerTools-" + Instance;

    public Process? Process { get; private set; }

    /// <summary>The console-mode service, once <see cref="StartService"/> has started it.</summary>
    public Process? Service { get; private set; }

    // Held from setup to teardown: see DesktopLock.
    private readonly DesktopLock _desktop = DesktopLock.Take();

    public AppUnderTest()
    {
        Work = Path.Combine(Path.GetTempPath(), "PcPowerTools.UiTests", Instance);
        Directory.CreateDirectory(Work);
        SetOnline(true);
    }

    /// <summary>
    /// Writes settings.json before the app starts: Silent (battery) and Performance (AC), each
    /// with a command that appends "name reason source" to ran.txt; Performance has a second.
    /// </summary>
    public void SeedProfiles(Action<JsonObject>? change = null)
    {
        var settings = new JsonObject
        {
            ["Profiles"] = new JsonArray
            {
                Profile("silent", "Silent", "#22C55E", Record("silent")),
                Profile("perf", "Performance", "#EF4444", Record("perf"), Record("perf-2")),
            },
            ["AcProfileId"] = "perf",
            ["BatteryProfileId"] = "silent",
        };
        change?.Invoke(settings);
        Directory.CreateDirectory(DataFolder);
        File.WriteAllText(SettingsFile, settings.ToJsonString());
    }

    /// <summary>A command that appends "<paramref name="name"/> reason source" to ran.txt.</summary>
    public string Record(string name) =>
        $"echo {name} %PCPOWERTOOLS_REASON% %PCPOWERTOOLS_POWER_SOURCE%>> \"{RanFile}\"";

    public static JsonObject Profile(string id, string name, string color, params string[] commands)
    {
        var steps = new JsonArray();
        foreach (string command in commands) steps.Add(new JsonObject { ["Command"] = command, ["TimeoutSeconds"] = 20 });
        return new JsonObject { ["Id"] = id, ["Name"] = name, ["Color"] = color, ["Steps"] = steps };
    }

    /// <summary>Plugs the simulated charger in or out.</summary>
    public void SetOnline(bool online) => File.WriteAllText(PowerFile, $"{{\"Online\": {(online ? "true" : "false")}}}");

    /// <summary>The simulated charger, and the simulated UPS: on the grid, off it, or (null) not answering.</summary>
    public void SetPower(bool online, bool? upsGrid) => File.WriteAllText(PowerFile,
        new JsonObject { ["Online"] = online, ["UpsGrid"] = upsGrid }.ToJsonString());

    public ProcessStartInfo StartInfo(params string[] args) => StartInfoFor(Exe, args);

    /// <summary>
    /// Whether the tests run from an elevated shell, where --admin is the real administrator window:
    /// it ignores the instance and the simulator by design, and changes the installed service.
    /// </summary>
    public static bool IsElevated { get; } = ClientIdentity.OfCurrentProcess() == ClientRights.Admin;

    private ProcessStartInfo StartInfoFor(string exe, params string[] args)
    {
        if (IsElevated && args.Contains("--admin"))
            throw new InvalidOperationException("Elevated, --admin would open the real administrator window, on the installed service.");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment[AppInstance.EnvironmentVariable] = Instance;
        psi.Environment[Simulator.EnvironmentVariable] = PowerFile;
        return psi;
    }

    /// <summary>
    /// Starts the service in console mode, giving every client <paramref name="rights"/>
    /// (use, edit or admin), and waits until it listens. Its start applies the startup profile.
    /// </summary>
    public void StartService(string rights = "admin")
    {
        var psi = StartInfoFor(ServiceExe, "--console", "--client-rights", rights);
        psi.RedirectStandardOutput = true; // its console line goes nowhere visible
        psi.CreateNoWindow = true;
        Service = Process.Start(psi)!;
        Service.BeginOutputReadLine();
        Ui.Until(() => ServiceLog().Contains("ServiceRuntime: started.", StringComparison.Ordinal), "the service to start");
    }

    /// <summary>Starts the service (if a test has not) and the app, and waits for its window (unless it starts in the background).</summary>
    public AutomationElement? Start(params string[] args)
    {
        if (Service == null) StartService();
        Process = Process.Start(StartInfo(args))!;
        Ui.Until(() => AppLog().Contains("App.OnStartup: started.", StringComparison.Ordinal), "the app to start");
        Ui.Until(() => AppLog().Contains("RemotePowerService: connected", StringComparison.Ordinal), "the app to reach the service");
        return args.Contains("--background") ? null : Window();
    }

    /// <summary>Starts the app with no service running, and waits for its window.</summary>
    public AutomationElement StartWithoutService()
    {
        Process = Process.Start(StartInfo())!;
        Ui.Until(() => AppLog().Contains("App.OnStartup: started.", StringComparison.Ordinal), "the app to start");
        return Window();
    }

    /// <summary>Runs PcPowerTools.exe with these arguments to the end, e.g. --profile-set; returns its exit code.</summary>
    public int Run(params string[] args)
    {
        using var process = Process.Start(StartInfo(args))!;
        if (!process.WaitForExit(TimeSpan.FromSeconds(60))) throw new TimeoutException($"PcPowerTools.exe {string.Join(' ', args)} didn't end");
        return process.ExitCode;
    }

    /// <summary>The flyout of this instance's running app, whichever process started it.</summary>
    public AutomationElement Window(TimeSpan? timeout = null) =>
        Ui.WaitFor(TryWindow, "the PC power tools window", timeout);

    public AutomationElement? TryWindow()
    {
        foreach (int pid in RunningPids())
        {
            var window = AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "Flyout")));
            if (window != null && !window.Current.IsOffscreen) return window;
        }
        return null;
    }

    /// <summary>Opens the settings flyout with the main flyout's gear and returns it.</summary>
    public static AutomationElement OpenSettings(AutomationElement window)
    {
        window.ById("OpenSettings").Invoke();
        return Ui.WaitFor(() => TryWindow("Settings", window), "the settings flyout");
    }

    /// <summary>
    /// A window of this instance's running app by its automation id: a top-level one, or one owned
    /// by <paramref name="owner"/> (UI Automation shows an owned window under its owner).
    /// </summary>
    public static AutomationElement? TryWindow(string automationId, AutomationElement? owner = null)
    {
        var id = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
        foreach (int pid in RunningPids())
        {
            var window = AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, pid), id));
            if (window != null && !window.Current.IsOffscreen) return window;
        }
        var owned = owner?.FindFirst(TreeScope.Children, id);
        return owned != null && !owned.Current.IsOffscreen ? owned : null;
    }

    /// <summary>
    /// The apps running from this test build's folder (a tray a --profile-set launch started
    /// included). UI tests run one at a time, so they are this test's.
    /// </summary>
    public static IReadOnlyList<int> RunningPids()
    {
        var pids = new List<int>();
        foreach (var process in Process.GetProcessesByName("PcPowerTools"))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, Exe, StringComparison.OrdinalIgnoreCase))
                        pids.Add(process.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // exited, or not ours to inspect
                }
            }
        }
        return pids;
    }

    public JsonNode Settings() => Ui.WaitFor(() =>
    {
        try { return JsonNode.Parse(ReadShared(SettingsFile)); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return null; } // being replaced
    }, "settings.json");

    /// <summary>The window's log and the service's: notifications and what every command did are in the service's.</summary>
    public string Log() => AppLog() + ServiceLog();

    public string AppLog() => File.Exists(LogFile) ? ReadShared(LogFile) : "";

    public string ServiceLog() => File.Exists(ServiceLogFile) ? ReadShared(ServiceLogFile) : "";

    /// <summary>The lines the profiles' commands wrote, in order.</summary>
    public IReadOnlyList<string> Ran() =>
        File.Exists(RanFile)
            ? ReadShared(RanFile).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList()
            : [];

    public void RanExactly(params string[] lines) =>
        Ui.Until(() => Ran().SequenceEqual(lines), $"ran.txt to hold [{string.Join(" | ", lines)}], not [{string.Join(" | ", Ran())}]");

    public string? RunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValueName) as string;
    }

    private static string ReadShared(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new StreamReader(stream).ReadToEnd();
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(50); // cmd.exe holds ran.txt for a moment while it appends
            }
        }
    }

    public void Dispose()
    {
        foreach (int pid in RunningPids())
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }
        }
        Process?.Dispose();
        if (Service is { } service)
        {
            try
            {
                service.Kill();
                service.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            service.Dispose();
        }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        foreach (string dir in new[] { DataFolder, Work })
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        _desktop.Dispose();
    }
}
