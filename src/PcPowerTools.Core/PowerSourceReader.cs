using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PcPowerTools.Core
{
    /// <summary>Whether the PC runs on line power: what Windows itself knows.</summary>
    public interface IPowerLine
    {
        bool IsOnline { get; }
    }

    /// <summary>GetSystemPowerStatus. A PC with no battery, or one Windows cannot read, counts as on line power.</summary>
    public sealed partial class WindowsPowerLine : IPowerLine
    {
        public bool IsOnline => !GetSystemPowerStatus(out SystemPowerStatus status) || status.ACLineStatus != 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus; // 0 offline, 1 online, 255 unknown
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);
    }

    /// <summary>A power source, and why it may not be the whole truth.</summary>
    public sealed record PowerSourceReading(PowerSource Source, string? Problem);

    /// <summary>
    /// Which source powers the PC. On battery, that is all. On line power, Windows cannot say
    /// which charger: without a detection command it is the AC adapter; with one, the command
    /// says, by printing <c>ac</c> or <c>usbc</c> (or <c>battery</c>). A command that fails or
    /// prints something else counts as AC, with the reason in <see cref="PowerSourceReading.Problem"/>.
    ///
    /// The AC adapter is the UPS source while the chosen UPS has lost the grid. Only then: on
    /// battery or a USB-C charger the PC is not running off that UPS, whatever its state.
    /// </summary>
    /// <param name="upsGridLost">Whether the chosen UPS runs on its battery (<see cref="IUpsWatcher.IsGridLost"/>).</param>
    public sealed class PowerSourceReader(IPowerLine line, ICommandRunner runner, Func<(string Command, bool Elevated)> detection,
        Func<bool>? upsGridLost = null)
    {
        /// <summary>A reader whose detection command never runs elevated.</summary>
        public PowerSourceReader(IPowerLine line, ICommandRunner runner, Func<string> detectionCommand)
            : this(line, runner, () => (detectionCommand(), false))
        {
        }

        internal static readonly TimeSpan DetectionTimeout = TimeSpan.FromSeconds(15);

        // The last problem logged: the controller looks again every 30 s on line power, and a
        // command that keeps failing the same way is logged once, not twice a minute.
        private string? _loggedProblem;

        public async Task<PowerSourceReading> ReadAsync()
        {
            PowerSourceReading charger = await ReadChargerAsync().ConfigureAwait(false);
            // Asked after the detection command, which may take a while: the UPS's latest state counts.
            return charger.Source == PowerSource.Ac && upsGridLost?.Invoke() == true
                ? charger with { Source = PowerSource.Ups }
                : charger;
        }

        private async Task<PowerSourceReading> ReadChargerAsync()
        {
            if (!line.IsOnline) return new PowerSourceReading(PowerSource.Battery, null);

            // The command and whether it runs elevated, from one look at the settings.
            var (command, elevated) = detection();
            if (string.IsNullOrWhiteSpace(command)) return new PowerSourceReading(PowerSource.Ac, null);

            CommandResult result = await runner.RunAsync(command, DetectionTimeout,
                new Dictionary<string, string> { ["PCPOWERTOOLS_REASON"] = "detect" }, elevated).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                string problem = $"The detection command {result.Describe()}; counted as AC.";
                LogOnce(problem, $"PowerSourceReader: the detection command {result.Describe()}. Output: {result.Output}");
                return new PowerSourceReading(PowerSource.Ac, problem);
            }

            PowerSource? parsed = ParseDetectionOutput(result.Output);
            if (parsed == null)
            {
                string first = FirstLine(result.Output);
                string problem = $"The detection command printed '{Shorten(first)}', not ac or usbc; counted as AC.";
                LogOnce(problem, $"PowerSourceReader: the detection command printed '{first}', not ac, usbc or battery.");
                return new PowerSourceReading(PowerSource.Ac, problem);
            }
            if (Interlocked.Exchange(ref _loggedProblem, null) != null) Log.Info("PowerSourceReader: the detection command works again.");
            return new PowerSourceReading(parsed.Value, null);
        }

        private void LogOnce(string problem, string message)
        {
            if (Interlocked.Exchange(ref _loggedProblem, problem) != problem) Log.Error(message);
        }

        /// <summary>The source a detection command's first non-empty line names, case and spaces ignored; null for anything else.</summary>
        internal static PowerSource? ParseDetectionOutput(string output) =>
            FirstLine(output).ToLowerInvariant() switch
            {
                "ac" => PowerSource.Ac,
                "usbc" or "usb-c" => PowerSource.UsbC,
                "battery" => PowerSource.Battery,
                _ => null,
            };

        private static string FirstLine(string output) =>
            output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;

        private static string Shorten(string text) => text.Length > 40 ? text[..40] + "…" : text;
    }
}
