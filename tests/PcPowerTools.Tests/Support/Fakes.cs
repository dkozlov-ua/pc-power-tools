using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PcPowerTools.Core;
using PcPowerTools.Services;

namespace PcPowerTools.Tests
{
    /// <summary>A fresh data folder for one test, removed afterwards.</summary>
    internal sealed class TempDataScope : IDisposable
    {
        private readonly string _previous = AppPaths.DataDir;

        public TempDataScope()
        {
            Root = Path.Combine(Path.GetTempPath(), "PcPowerToolsTestData", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            AppPaths.UseDataDirectoryForCurrentProcess(Root);
        }

        public string Root { get; }

        public string SettingsFile => Path.Combine(Root, "settings.json");

        public void Dispose()
        {
            AppPaths.UseDataDirectoryForCurrentProcess(_previous);
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static class Eventually
    {
        /// <summary>Waits until <paramref name="condition"/> holds; fails with <paramref name="what"/> after a timeout.</summary>
        public static void True(Func<bool> condition, string what, int timeoutMs = 5000)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.ElapsedMilliseconds > timeoutMs)
                    throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}.");
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>Runs nothing: records each command and answers with what <see cref="Answer"/> says (exit 0 by default).</summary>
    internal sealed class FakeRunner : ICommandRunner
    {
        public ConcurrentQueue<(string Command, TimeSpan Timeout, IReadOnlyDictionary<string, string>? Environment, bool Elevated)> Ran { get; } = new();

        public Func<string, Task<CommandResult>> Answer { get; set; } = _ => Task.FromResult(Ok());

        public List<string> Commands => [.. System.Linq.Enumerable.Select(Ran, r => r.Command)];

        public Task<CommandResult> RunAsync(string command, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null,
            bool elevated = false)
        {
            Ran.Enqueue((command, timeout, environment, elevated));
            return Answer(command);
        }

        public static CommandResult Ok(string output = "") => new(0, false, output, null, TimeSpan.FromMilliseconds(5));

        public static CommandResult Exit(int code, string output = "") => new(code, false, output, null, TimeSpan.FromMilliseconds(5));

        public static CommandResult Timeout() => new(null, true, string.Empty, null, TimeSpan.FromSeconds(3));
    }

    internal sealed class FakePowerLine : IPowerLine
    {
        public bool IsOnline { get; set; } = true;
    }

    internal sealed class FakeNotifier : INotifier
    {
        public ConcurrentQueue<(string Title, string Text)> Shown { get; } = new();

        public void Notify(string title, string text) => Shown.Enqueue((title, text));
    }

    internal sealed class FakeUpdater : IUpdater
    {
        public Version? CurrentVersion { get; set; } = new(1, 2, 3);
        public bool IsInstallation { get; set; } = true;
        public Func<UpdateCheckResult> Check { get; set; } = () => new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, "v1.2.3");
        public Func<UpdateRelease, string> Download { get; set; } = release => @"C:\setup.exe";
        public List<(string Path, string Sha256)> Installed { get; } = [];
        public Exception? InstallFailure { get; set; }

        public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(Check());

        public Task<string> DownloadAsync(UpdateRelease release, CancellationToken cancellationToken = default) =>
            Task.FromResult(Download(release));

        public void StartInstaller(string setupPath, string sha256)
        {
            if (InstallFailure != null) throw InstallFailure;
            Installed.Add((setupPath, sha256));
        }

        public static UpdateRelease Release(string version = "1.3.0", string notes = "Better things.") =>
            new(Version.Parse(version), "v" + version, notes,
                $"https://github.com/dkozlov-ua/pc-power-tools/releases/download/v{version}/PcPowerTools-{version}-setup.exe",
                new string('a', 64), 1000);
    }

    internal sealed class FakeStartupRegistration : IStartupRegistration
    {
        public bool IsEnabled { get; set; }
        public bool Fails { get; set; }

        public bool TrySetEnabled(bool enabled)
        {
            if (Fails) return false;
            IsEnabled = enabled;
            return true;
        }
    }

    /// <summary>
    /// A controller over fakes, with settings of its own, and the service's core over it, for the
    /// controller's, the service's and the view models' tests. <see cref="Service"/> is the core
    /// as a window with <paramref name="rights"/> sees it.
    /// </summary>
    internal sealed class Rig : IDisposable
    {
        private readonly TempDataScope _data = new();

        public Rig(Action<AppSettings>? seed = null, ClientRights rights = ClientRights.Admin)
        {
            Settings = new SettingsStore(_data.SettingsFile);
            Settings.TryUpdate(s =>
            {
                s.Profiles.Clear();
                s.Profiles.Add(new PowerProfile { Id = "silent", Name = "Silent", Color = "#22C55E", Steps = [new() { Command = "silent-1" }] });
                s.Profiles.Add(new PowerProfile
                {
                    Id = "perf",
                    Name = "Performance",
                    Color = "#EF4444",
                    Steps = [new() { Command = "perf-1", TimeoutSeconds = 30 }, new() { Command = "  " }, new() { Command = "perf-2" }],
                });
                s.ActiveProfileId = null;
                s.AcProfileId = "perf";
                s.UsbCProfileId = null;
                s.BatteryProfileId = "silent";
                seed?.Invoke(s);
            });
            Reader = new PowerSourceReader(Line, Runner, () =>
            {
                AppSettings current = Settings.Current;
                return (current.SourceDetectionCommand, current.SourceDetectionElevated);
            }, () => Ups.IsGridLost);
            Hub.Shown += Notifier.Notify;
            Controller = new PowerController(Settings, Reader, Runner, Hub, TimeSpan.FromMilliseconds(50));
            Core = new ServiceCore(Settings, Controller, Hub, elevated => Contexts?.Invoke(elevated),
                Path.Combine(_data.Root), Path.Combine(_data.Root, "scripts"), Ups);
            Ups.GridChanged += Controller.PowerStatusChanged;
            Service = new LocalPowerService(Core, rights);
        }

        public string DataRoot => _data.Root;
        public SettingsStore Settings { get; }
        public FakeRunner Runner { get; } = new();
        public FakePowerLine Line { get; } = new();
        public FakeUps Ups { get; } = new();
        public FakeNotifier Notifier { get; } = new();
        public NotificationHub Hub { get; } = new();
        public PowerSourceReader Reader { get; }
        public PowerController Controller { get; }
        public ServiceCore Core { get; }
        public LocalPowerService Service { get; }

        /// <summary>Where elevated commands would run, for the core's warnings; none by default.</summary>
        public Func<bool, CommandContext?>? Contexts { get; set; }

        /// <summary>The same core, as a window with other rights sees it.</summary>
        public LocalPowerService ServiceWith(ClientRights rights) => new(Core, rights);

        public void Dispose()
        {
            Service.Dispose();
            Core.Dispose();
            Controller.Dispose();
            _data.Dispose();
        }
    }
}
