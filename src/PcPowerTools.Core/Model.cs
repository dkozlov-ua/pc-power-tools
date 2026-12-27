using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PcPowerTools.Core
{
    /// <summary>
    /// Where the PC gets its power. Windows itself only tells line power from battery; telling a
    /// USB-C charger from the AC adapter takes the user's detection command
    /// (<see cref="PowerSourceReader"/>), since only the manufacturer's firmware knows. And only the
    /// UPS that the AC adapter is plugged into knows that the grid is gone (<see cref="IUpsWatcher"/>).
    /// </summary>
    public enum PowerSource
    {
        Ac,
        UsbC,
        Battery,
        /// <summary>The AC adapter, fed by a UPS that has lost the grid and runs on its battery.</summary>
        Ups,
    }

    public static class PowerSourceText
    {
        /// <summary>What the window and the notifications call a source.</summary>
        public static string Describe(PowerSource source) => source switch
        {
            PowerSource.UsbC => "USB-C",
            PowerSource.Battery => "Battery",
            PowerSource.Ups => "UPS",
            _ => "AC adapter",
        };

        /// <summary>A profile button's hint: the sources linked to it.</summary>
        public static string Abbreviation(PowerSource source) => source switch
        {
            PowerSource.UsbC => "USB-C",
            PowerSource.Battery => "Battery",
            PowerSource.Ups => "UPS",
            _ => "AC",
        };

        /// <summary>The value of PCPOWERTOOLS_POWER_SOURCE for a profile's commands, and what a detection command prints.</summary>
        public static string Token(PowerSource source) => source switch
        {
            PowerSource.UsbC => "usbc",
            PowerSource.Battery => "battery",
            PowerSource.Ups => "ups",
            _ => "ac",
        };

        /// <summary>
        /// A source as <c>--profile-set-for</c> takes it: a <see cref="Token"/>, or USB-C spelt
        /// <c>usb-c</c>, <c>typec</c> or <c>type-c</c>; case and surrounding spaces ignored.
        /// </summary>
        public static bool TryParse(string? text, out PowerSource source)
        {
            switch ((text ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "ac": source = PowerSource.Ac; return true;
                case "usbc" or "usb-c" or "typec" or "type-c": source = PowerSource.UsbC; return true;
                case "battery": source = PowerSource.Battery; return true;
                case "ups": source = PowerSource.Ups; return true;
                default: source = PowerSource.Ac; return false;
            }
        }
    }

    /// <summary>One command of a power profile: a command line run through cmd.exe.</summary>
    public sealed class CommandStep
    {
        public const int DefaultTimeoutSeconds = 60;
        public const int MaxTimeoutSeconds = 3600;

        public string Command { get; set; } = string.Empty;

        /// <summary>How long the command may run; past it, it is stopped and the profile's remaining commands are skipped.</summary>
        public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

        /// <summary>
        /// Runs as administrator: as SYSTEM, in the service's own session, rather than as the
        /// signed-in user (whose registry and folders a program running as them could use to
        /// steer it). It shows no windows and sees none of the user's settings. Only
        /// an elevated client (the administrator window) may add one, change one or turn this on
        /// (<see cref="ElevationPolicy"/>), and the service refuses to run one that uses a file a
        /// non-administrator can change (<see cref="ElevatedCommandCheck"/>).
        /// </summary>
        public bool RunElevated { get; set; }
    }

    /// <summary>
    /// A script kept by the service in its scripts folder (<see cref="ScriptFolder"/>), where only
    /// administrators can change it, so an elevated command can run it safely. Commands find the
    /// folder as %PCPOWERTOOLS_SCRIPTS%; elevated commands also start in it.
    /// </summary>
    public sealed class StoredScript
    {
        public const int MaxContentLength = 64 * 1024;

        public string Id { get; set; } = PowerProfile.NewId();

        /// <summary>Its file name, extension included: <c>silent.ps1</c>. See <see cref="ScriptNames"/>.</summary>
        public string Name { get; set; } = string.Empty;

        public string Content { get; set; } = string.Empty;
    }

    /// <summary>A power profile: a name, a colour for its button and the tray icon, and the commands that switch to it.</summary>
    public sealed class PowerProfile
    {
        public string Id { get; set; } = NewId();

        public string Name { get; set; } = string.Empty;

        /// <summary>#RRGGBB.</summary>
        public string Color { get; set; } = ProfileColors.Default;

        public List<CommandStep> Steps { get; set; } = [];

        public static string NewId() => Guid.NewGuid().ToString("N");

        /// <summary>The name to show: a profile whose name was cleared still needs a label.</summary>
        [JsonIgnore]
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Unnamed" : Name.Trim();
    }

    /// <summary>Everything settings.json holds.</summary>
    public sealed class AppSettings
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public List<PowerProfile> Profiles { get; set; } = [];

        /// <summary>The profile switched to last, by hand or automatically; it stays until the next switch.</summary>
        public string? ActiveProfileId { get; set; }

        /// <summary>The profile each power source switches to; null: none, the active profile stays.</summary>
        public string? AcProfileId { get; set; }

        public string? UsbCProfileId { get; set; }

        public string? BatteryProfileId { get; set; }

        public string? UpsProfileId { get; set; }

        /// <summary>
        /// The UPS the AC adapter is plugged into, as UPS Tools names it on the network
        /// (<see cref="UpsListener"/>); null: none is followed, and the UPS source never comes up.
        /// </summary>
        public string? UpsKey { get; set; }

        /// <summary>What to call that UPS while it is not heard.</summary>
        public string? UpsTitle { get; set; }

        /// <summary>
        /// Optional. Run when Windows reports line power; prints <c>ac</c> or <c>usbc</c>. Without
        /// it, line power is always the AC adapter and USB-C cannot be linked.
        /// </summary>
        public string SourceDetectionCommand { get; set; } = string.Empty;

        /// <summary>Runs the detection command with administrator rights, like an elevated <see cref="CommandStep"/>.</summary>
        public bool SourceDetectionElevated { get; set; }

        public bool NotifyOnSourceChange { get; set; } = true;

        public List<StoredScript> Scripts { get; set; } = [];

        public StoredScript? FindScript(string? id) =>
            id == null ? null : Scripts.Find(p => string.Equals(p.Id, id, StringComparison.Ordinal));

        public PowerProfile? Find(string? id) =>
            id == null ? null : Profiles.Find(p => string.Equals(p.Id, id, StringComparison.Ordinal));

        /// <summary>A profile by its name (case and surrounding spaces ignored), or else by its id: what --profile-set takes.</summary>
        public PowerProfile? FindByNameOrId(string text)
        {
            string wanted = (text ?? string.Empty).Trim();
            return Profiles.Find(p => string.Equals(p.Name.Trim(), wanted, StringComparison.OrdinalIgnoreCase)) ?? Find(wanted);
        }

        public string? LinkedProfileId(PowerSource source) => source switch
        {
            PowerSource.UsbC => UsbCProfileId,
            PowerSource.Battery => BatteryProfileId,
            PowerSource.Ups => UpsProfileId,
            _ => AcProfileId,
        };

        public void SetLinkedProfileId(PowerSource source, string? id)
        {
            switch (source)
            {
                case PowerSource.UsbC: UsbCProfileId = id; break;
                case PowerSource.Battery: BatteryProfileId = id; break;
                case PowerSource.Ups: UpsProfileId = id; break;
                default: AcProfileId = id; break;
            }
        }

        /// <summary>True when line power can be told apart into AC and USB-C.</summary>
        [JsonIgnore]
        public bool CanDetectUsbC => !string.IsNullOrWhiteSpace(SourceDetectionCommand);

        /// <summary>True when the PC can be on this source at all: USB-C takes a detection command, the UPS one that is chosen.</summary>
        public bool CanBeOn(PowerSource source) => source switch
        {
            PowerSource.UsbC => CanDetectUsbC,
            PowerSource.Ups => UpsKey != null,
            _ => true,
        };
    }
}
