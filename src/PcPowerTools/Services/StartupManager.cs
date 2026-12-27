using System;
using System.Diagnostics;
using PcPowerTools.Core;
using Microsoft.Win32;

namespace PcPowerTools.Services
{
    /// <summary>The Start with Windows switch, as the window uses it.</summary>
    public interface IStartupRegistration
    {
        bool IsEnabled { get; }
        bool TrySetEnabled(bool enabled);
    }

    /// <summary>
    /// Start with Windows: an HKCU Run value that starts PcPowerTools.exe in the tray
    /// (<see cref="BackgroundArgument"/>), without opening its window.
    /// </summary>
    public sealed class StartupManager : IStartupRegistration
    {
        // installer\PcPowerTools.iss deletes this value on uninstall: InstallerScriptTests pins the two.
        internal const string AppName = "PcPowerTools";
        internal const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>Starts the app in the tray only: what logon and an update's relaunch use.</summary>
        public const string BackgroundArgument = "--background";

        /// <summary>The Run value's name: <see cref="AppName"/>, per <see cref="AppInstance"/>.</summary>
        internal static string RunValueName => AppName + AppInstance.Suffix;

        public static StartupManager Instance { get; } = new();

        public bool IsEnabled
        {
            get
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, false);
                    return key?.GetValue(RunValueName) != null;
                }
                catch (Exception ex)
                {
                    Log.Info($"StartupManager: could not read the Run value: {ex.Message}");
                    return false;
                }
            }
        }

        public bool TrySetEnabled(bool enabled)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, true);
                if (key == null) return false;

                if (enabled)
                {
                    string value = RunValue(GetExePath());
                    key.SetValue(RunValueName, value);
                    Log.Info($"StartupManager: Enabled startup: {value}");
                }
                else
                {
                    key.DeleteValue(RunValueName, false);
                    Log.Info("StartupManager: Disabled startup");
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Info($"StartupManager: Error: {ex.Message}");
                return false;
            }
        }

        /// <summary>The Run value for <paramref name="exePath"/>.</summary>
        internal static string RunValue(string exePath) => $"\"{exePath}\" {BackgroundArgument}";

        /// <summary>
        /// Marks, in the user's data folder, that Start with Windows was turned on for them once,
        /// so it is never forced again. (Per user: the settings are the machine's now.)
        /// </summary>
        internal static string StartupDefaultMarker => System.IO.Path.Combine(AppPaths.DataDir, "startup-default-applied");

        /// <summary>
        /// Turns Start with Windows on the first time an installation starts for this user, and
        /// never again, so a user who turned it off is never overruled.
        /// </summary>
        public static void EnableByDefaultForFreshInstall(bool isInstalled)
        {
            if (!isInstalled) return;
            if (System.IO.File.Exists(StartupDefaultMarker)) return;

            if (Instance.TrySetEnabled(true))
            {
                try
                {
                    System.IO.Directory.CreateDirectory(AppPaths.DataDir);
                    System.IO.File.WriteAllText(StartupDefaultMarker, DateTime.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Error($"StartupManager: could not record the fresh-install default: {ex.Message}");
                }
                Log.Info("StartupManager: Applied fresh-install default startup registration.");
            }
        }

        /// <summary>
        /// Self-heal for a stale Run value: if the registered startup command is not the one
        /// this executable would write (another path, or an older command line that opened the
        /// window at logon), rewrite it. Only an INSTALLATION may do this — a dev run must never
        /// steal the startup registration from the real install.
        /// </summary>
        public static void RepairIfStale(bool isInstalled)
        {
            if (!isInstalled) return;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, true);
                if (key == null) return;

                var registered = key.GetValue(RunValueName) as string;
                if (registered == null) return; // startup not enabled; nothing to repair

                string exePath = GetExePath();
                if (!NeedsRepair(registered, exePath)) return;

                string current = RunValue(exePath);
                key.SetValue(RunValueName, current);
                Log.Info($"StartupManager: Repaired stale startup registration {registered} -> {current}");
            }
            catch (Exception ex)
            {
                Log.Info($"StartupManager: Startup repair error: {ex.Message}");
            }
        }

        /// <summary>
        /// True when a registered Run value is not what <see cref="TrySetEnabled"/> would write
        /// for <paramref name="exePath"/>: another executable, or an older command line (before
        /// <see cref="BackgroundArgument"/>, logon opened the window). Case-insensitive.
        /// </summary>
        internal static bool NeedsRepair(string? registeredValue, string exePath) =>
            registeredValue != null &&
            !string.Equals(registeredValue.Trim(), RunValue(exePath), StringComparison.OrdinalIgnoreCase);

        private static string GetExePath()
        {
            return Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("The executable path is unknown.");
        }
    }
}
