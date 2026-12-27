using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PcPowerTools.Core
{
    /// <summary>
    /// A simulated power line for the UI tests, chosen by <c>PCPOWERTOOLS_SIMULATOR=&lt;power.json&gt;</c>.
    /// The file is <c>{"Online": true}</c>, and <c>"UpsGrid": false</c> in it takes the grid from the
    /// simulated UPS (<see cref="SimulatedUps"/>); the console-mode service reads it instead of Windows,
    /// and a change to it arrives as a power status change. Under it the window also shows no
    /// Windows notifications (the service logs them) and opens no Explorer window. Commands
    /// still run for real: the tests give the profiles harmless ones. The installed service
    /// never reads it.
    /// </summary>
    public sealed class Simulator : IPowerLine, IDisposable
    {
        public const string EnvironmentVariable = "PCPOWERTOOLS_SIMULATOR";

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

        public bool IsOnline => Read("Online") ?? true;

        /// <summary>The simulated UPS has mains power; null: it does not answer.</summary>
        public bool? UpsGrid => Read("UpsGrid");

        private bool? Read(string name)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(PowerFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return JsonNode.Parse(stream)?[name]?.GetValue<bool>();
                }
                catch (Exception ex) when (attempt < 10 && ex is IOException or JsonException)
                {
                    System.Threading.Thread.Sleep(50); // being written
                }
                catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
                {
                    Log.Error($"Simulator: cannot read {PowerFile}: {ex.Message}");
                    return null;
                }
            }
        }

        public void Dispose() => _watcher.Dispose();
    }

    /// <summary>
    /// The UPS of the simulated power line, "Test UPS": found once a sharing code is saved, on the
    /// grid as power.json's <c>UpsGrid</c> says, and not answering while that is absent.
    /// </summary>
    internal sealed class SimulatedUps : IUpsWatcher
    {
        internal const string Key = "simulator/1";

        private readonly Simulator _simulator;
        private readonly SettingsStore _settings;
        private readonly UpsCodeStore _codes;
        private readonly object _sync = new();
        private bool _hasCode;
        private UpsState _state = new();

        public SimulatedUps(Simulator simulator, SettingsStore settings, string codeFile)
        {
            _simulator = simulator;
            _settings = settings;
            _codes = new UpsCodeStore(codeFile);
            _hasCode = _codes.Load(out _) != null;
        }

        public event Action? Changed;
        public event Action? GridChanged;

        public UpsState State
        {
            get { lock (_sync) return _state; }
        }

        public bool IsGridLost => State.GridPresent == false;

        public void Start()
        {
            _simulator.PowerStatusChanged += Update;
            _settings.Changed += Update;
            Update();
        }

        public string? SetCode(string? code)
        {
            if (UpsCodes.TrySave(_codes, code, out string? saved) is { } problem) return problem;
            lock (_sync) _hasCode = saved != null;
            Update();
            return null;
        }

        private void Update()
        {
            bool gridChanged;
            lock (_sync)
            {
                bool followed = _hasCode && _settings.Current.UpsKey == Key;
                bool? read = followed ? _simulator.UpsGrid : null;
                var next = new UpsState
                {
                    HasCode = _hasCode,
                    Found = _hasCode ? [new UpsChoice(Key, "Test UPS")] : [],
                    IsAnswering = read != null,
                    GridPresent = followed ? read ?? _state.GridPresent : null,
                    Via = followed ? "the simulator" : null,
                    Problem = followed && read == null ? "The simulated UPS does not answer." : null,
                };
                if (next.SameAs(_state)) return;
                gridChanged = (_state.GridPresent == false) != (next.GridPresent == false);
                _state = next;
            }
            Changed?.Invoke();
            if (gridChanged) GridChanged?.Invoke();
        }

        public void Dispose()
        {
            _simulator.PowerStatusChanged -= Update;
            _settings.Changed -= Update;
        }
    }
}
