using System.Collections.Generic;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>Who may change what: nothing that runs as administrator without administrator rights.</summary>
    public sealed class ElevationPolicyTests
    {
        private static AppSettings Current() => new()
        {
            Profiles =
            [
                new PowerProfile
                {
                    Id = "p",
                    Name = "Performance",
                    Steps =
                    [
                        new CommandStep { Command = "fan.exe -c quiet" },
                        new CommandStep { Command = "ryzenadj --a", RunElevated = true, TimeoutSeconds = 10 },
                        new CommandStep { Command = "ryzenadj --b", RunElevated = true },
                    ],
                },
            ],
            SourceDetectionCommand = "detect.cmd",
            SourceDetectionElevated = true,
            Scripts = [new StoredScript { Id = "s", Name = "silent.ps1", Content = "powercfg" }],
        };

        private static string? Check(System.Action<AppSettings> change, ClientRights rights = ClientRights.Edit)
        {
            AppSettings current = Current();
            AppSettings proposed = SettingsStore.Clone(current);
            change(proposed);
            SettingsStore.Normalize(proposed);
            return ElevationPolicy.Check(current, proposed, rights);
        }

        public static IEnumerable<object[]> Allowed() =>
        [
            ["the name of a profile without elevated commands", (System.Action<AppSettings>)(s =>
            {
                s.Profiles[0].Steps.RemoveAll(x => x.RunElevated);
                s.Profiles[0].Name = "Turbo";
            })],
            ["a colour", (System.Action<AppSettings>)(s => s.Profiles[0].Color = "#000000")],
            ["an unelevated command", (System.Action<AppSettings>)(s => s.Profiles[0].Steps[0].Command = "fan.exe -c loud")],
            ["a new unelevated command", (System.Action<AppSettings>)(s => s.Profiles[0].Steps.Add(new CommandStep { Command = "x" }))],
            ["removing an elevated command", (System.Action<AppSettings>)(s => s.Profiles[0].Steps.RemoveAt(1))],
            ["making an elevated command unelevated", (System.Action<AppSettings>)(s => s.Profiles[0].Steps[2].RunElevated = false)],
            ["moving an unelevated command past elevated ones", (System.Action<AppSettings>)(s =>
            {
                CommandStep first = s.Profiles[0].Steps[0];
                s.Profiles[0].Steps.RemoveAt(0);
                s.Profiles[0].Steps.Add(first);
            })],
            ["deleting the profile", (System.Action<AppSettings>)(s => s.Profiles.Clear())],
            ["deleting a script", (System.Action<AppSettings>)(s => s.Scripts.Clear())],
            ["an unelevated detection command", (System.Action<AppSettings>)(s =>
            {
                s.SourceDetectionElevated = false;
                s.SourceDetectionCommand = "other.cmd";
            })],
            ["links and the active profile", (System.Action<AppSettings>)(s =>
            {
                s.ActiveProfileId = "p";
                s.BatteryProfileId = "p";
            })],
        ];

        [Theory]
        [MemberData(nameof(Allowed))]
        public void Without_administrator_rights_this_may_change(string what, System.Action<AppSettings> change)
        {
            Assert.True(Check(change) == null, what);
        }

        public static IEnumerable<object[]> NeedsAdministrator() =>
        [
            ["a new elevated command", (System.Action<AppSettings>)(s => s.Profiles[0].Steps.Add(new CommandStep { Command = "x", RunElevated = true }))],
            ["an elevated command's line", (System.Action<AppSettings>)(s => s.Profiles[0].Steps[1].Command = "ryzenadj --evil")],
            ["an elevated command's timeout", (System.Action<AppSettings>)(s => s.Profiles[0].Steps[1].TimeoutSeconds = 1)],
            ["making a command elevated", (System.Action<AppSettings>)(s => s.Profiles[0].Steps[0].RunElevated = true)],
            ["reordering elevated commands", (System.Action<AppSettings>)(s =>
                (s.Profiles[0].Steps[1], s.Profiles[0].Steps[2]) = (s.Profiles[0].Steps[2], s.Profiles[0].Steps[1]))],
            ["a new profile with an elevated command", (System.Action<AppSettings>)(s => s.Profiles.Add(new PowerProfile
            {
                Id = "new",
                Steps = [new CommandStep { Command = "ryzenadj --a", RunElevated = true, TimeoutSeconds = 10 }],
            }))],
            ["the elevated detection command", (System.Action<AppSettings>)(s => s.SourceDetectionCommand = "evil.cmd")],
            ["a script's content", (System.Action<AppSettings>)(s => s.Scripts[0].Content = "evil")],
            ["a new script", (System.Action<AppSettings>)(s => s.Scripts.Add(new StoredScript { Name = "fan.cmd", Content = "x" }))],
            ["renaming a script", (System.Action<AppSettings>)(s => s.Scripts[0].Name = "other.ps1")],
            // Elevated commands see the name as %PCPOWERTOOLS_PROFILE_NAME%: '; ~\a.ps1;' would be code to a PowerShell line.
            ["renaming a profile that has elevated commands", (System.Action<AppSettings>)(s => s.Profiles[0].Name = "x';. ~\\a.ps1;'")],
        ];

        [Theory]
        [MemberData(nameof(NeedsAdministrator))]
        public void Without_administrator_rights_this_may_not_change(string what, System.Action<AppSettings> change)
        {
            Assert.True(Check(change) == ElevationPolicy.NeedsAdministrator, what);
            Assert.True(Check(change, ClientRights.Admin) == null, what);
        }

        [Fact]
        public void Turning_the_elevated_detection_command_back_on_needs_administrator_rights()
        {
            AppSettings current = Current();
            current.SourceDetectionElevated = false;
            AppSettings proposed = SettingsStore.Clone(current);
            proposed.SourceDetectionElevated = true;

            Assert.Equal(ElevationPolicy.NeedsAdministrator, ElevationPolicy.Check(current, proposed, ClientRights.Edit));
        }

        [Fact]
        public void Without_an_administrator_account_nothing_may_change()
        {
            Assert.Equal(ElevationPolicy.NeedsAccount, Check(s => s.Profiles[0].Color = "#000000", ClientRights.Use));
        }

        [Fact]
        public void A_profile_name_cannot_carry_cmd_operators()
        {
            // Commands see the name as %PCPOWERTOOLS_PROFILE_NAME%, which cmd expands before parsing.
            var settings = new AppSettings { Profiles = [new PowerProfile { Name = "Fast & calc|\"x\" <y> ^%z%! (2)" }] };

            SettingsStore.Normalize(settings);

            Assert.Equal("Fast  calcx y z (2)", settings.Profiles[0].Name);
            Assert.True(CommandContexts.IsCmdSafe(settings.Profiles[0].DisplayName));
        }
    }
}
