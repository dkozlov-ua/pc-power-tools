using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PcPowerCtl.Core
{
    /// <summary>
    /// A simulated power line for the UI tests, chosen by <c>PCPOWERCTL_SIMULATOR=&lt;power.json&gt;</c>.
    /// The file is <c>{"Online": true}</c>; the console-mode service reads it instead of Windows,
    /// and a change to it arrives as a power status change. Under it the window also shows no
    /// Windows notifications (the service logs them) and opens no Explorer window. Commands
    /// still run for real: the tests give the profiles harmless ones. The installed service
    /// never reads it.
    /// </summary>
    public sealed class Simulator : IPowerLine, IDisposable
    {
        public const string EnvironmentVariable = "PCPOWERCTL_SIMULATOR";

        private readonly FileSystemWatcher _watcher;

        private Simulator(string file)
        {
            PowerFile = Path.GetFullPath(file);
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(PowerFile)!, Path.GetFileName(PowerFile))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            _watcher.Changed += (_, _) => PowerStatusChanged?.Invoke();
            _watcher.Created += (_, _) => PowerStatusChanged?.Invoke();
            _watcher.Renamed += (_, _) => PowerStatusChanged?.Invoke();
            _watcher.EnableRaisingEvents = true;
        }

        public string PowerFile { get; }

        /// <summary>The file changed: what Windows' power status change is to the real app.</summary>
        public event Action? PowerStatusChanged;

        /// <summary>True when this process runs under the simulator (the window then opens no Explorer and shows no balloons).</summary>
        public static bool IsRequested => !_ignored && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable));

        private static bool _ignored;

        /// <summary>See <see cref="AppInstance.IgnoreEnvironment"/>.</summary>
        internal static void IgnoreEnvironment() => _ignored = true;

        public static Simulator? FromEnvironment()
        {
            string? file = _ignored ? null : Environment.GetEnvironmentVariable(EnvironmentVariable);
            return string.IsNullOrWhiteSpace(file) ? null : new Simulator(file);
        }

        public bool IsOnline
        {
            get
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        using var stream = new FileStream(PowerFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        return JsonNode.Parse(stream)?["Online"]?.GetValue<bool>() ?? true;
                    }
                    catch (Exception ex) when (attempt < 10 && ex is IOException or JsonException)
                    {
                        System.Threading.Thread.Sleep(50); // being written
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
                    {
                        Log.Error($"Simulator: cannot read {PowerFile}: {ex.Message}");
                        return true;
                    }
                }
            }
        }

        public void Dispose() => _watcher.Dispose();
    }
}
