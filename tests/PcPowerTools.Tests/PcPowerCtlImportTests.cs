using System;
using System.IO;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>What the service's first start takes over from PC Power Ctl.</summary>
    public sealed class PcPowerCtlImportTests : IDisposable
    {
        private readonly TempDataScope _data = new();
        private string OldDir => Path.Combine(_data.Root, "PcPowerCtl");
        private string DataDir => Path.Combine(_data.Root, "PcPowerTools");
        private string OldSettings => Path.Combine(OldDir, "settings.json");
        private string Settings => Path.Combine(DataDir, "settings.json");
        private string OldCode => Path.Combine(OldDir, "ups-code.dat");
        private string Code => Path.Combine(DataDir, "ups-code.dat");

        public PcPowerCtlImportTests()
        {
            Directory.CreateDirectory(OldDir);
            Directory.CreateDirectory(DataDir);
        }

        public void Dispose() => _data.Dispose();

        private PcPowerCtlImport.Result Import(Func<string, string?>? check = null) =>
            PcPowerCtlImport.ImportSettings(OldDir, DataDir, check ?? (_ => null));

        [Fact]
        public void The_first_start_copies_the_settings_and_the_sharing_code_and_leaves_the_old_ones()
        {
            var old = new SettingsStore(OldSettings);
            Assert.True(old.TryUpdate(s =>
            {
                s.Profiles[0].Name = "Quiet";
                s.Profiles[0].Steps.Add(new CommandStep { Command = "powercfg /setactive x", RunElevated = true });
                s.UpsKey = "bluetti:1";
            }));
            new UpsCodeStore(OldCode).Save("7KQ2M9XD4FTBR1WE");
            string before = File.ReadAllText(OldSettings);

            Assert.True(Import().Imported);

            AppSettings taken = new SettingsStore(Settings).Current;
            Assert.Equal("Quiet", taken.Profiles[0].Name);
            Assert.True(Assert.Single(taken.Profiles[0].Steps).RunElevated);
            Assert.Equal("bluetti:1", taken.UpsKey);
            Assert.Equal(old.Current.AcProfileId, taken.AcProfileId);
            Assert.Equal("7KQ2M9XD4FTBR1WE", new UpsCodeStore(Code).Load(out _));
            Assert.Equal(before, File.ReadAllText(OldSettings));
            Assert.True(File.Exists(OldCode));
        }

        [Fact]
        public void Commands_and_scripts_get_the_new_names_of_the_variables_and_the_scripts_folder()
        {
            var old = new SettingsStore(OldSettings);
            Assert.True(old.TryUpdate(s =>
            {
                s.Profiles[0].Steps.Add(new CommandStep { Command = "call \"%PCPOWERCTL_SCRIPTS%\\fan.cmd\" %pcpowerctl_profile_name%" });
                s.Profiles[0].Steps.Add(new CommandStep { Command = @"call C:\ProgramData\PcPowerCtl\scripts\fan.cmd" });
                s.Profiles[0].Steps.Add(new CommandStep { Command = @"call D:\PcPowerCtl\scripts\mine.cmd" });
                s.SourceDetectionCommand = "powershell -File \"%PCPOWERCTL_SCRIPTS%\\charger.ps1\"";
                s.Scripts.Add(new StoredScript { Name = "fan.ps1", Content = "$env:PCPOWERCTL_POWER_SOURCE\n$env:PCPOWERCTL_REASON\n\"$env:ProgramData\\PcPowerCtl\\scripts\"" });
            }));

            Assert.True(Import().Imported);

            AppSettings taken = new SettingsStore(Settings).Current;
            Assert.Equal("call \"%PCPOWERTOOLS_SCRIPTS%\\fan.cmd\" %PCPOWERTOOLS_profile_name%", taken.Profiles[0].Steps[0].Command);
            Assert.Equal(@"call C:\ProgramData\PcPowerTools\scripts\fan.cmd", taken.Profiles[0].Steps[1].Command);
            Assert.Equal(@"call D:\PcPowerCtl\scripts\mine.cmd", taken.Profiles[0].Steps[2].Command);
            Assert.Equal("powershell -File \"%PCPOWERTOOLS_SCRIPTS%\\charger.ps1\"", taken.SourceDetectionCommand);
            Assert.Equal("$env:PCPOWERTOOLS_POWER_SOURCE\n$env:PCPOWERTOOLS_REASON\n\"$env:ProgramData\\PcPowerTools\\scripts\"",
                Assert.Single(taken.Scripts).Content);
        }

        [Fact]
        public void Settings_someone_else_could_have_changed_are_not_taken()
        {
            File.WriteAllText(OldSettings, "{}");

            PcPowerCtlImport.Result result = Import(path => $"{path} is owned by someone");

            Assert.False(result.Imported);
            Assert.Contains("is owned by someone", result.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(DataDir));
        }

        [Fact]
        public void The_check_is_the_one_for_files_elevated_commands_use()
        {
            // The test's own folder is the user's, so the service would not trust it.
            File.WriteAllText(OldSettings, "{}");

            Assert.False(Import(ProtectedPaths.Check).Imported);
            Assert.False(File.Exists(Settings));
        }

        [Fact]
        public void A_sharing_code_that_cannot_be_trusted_is_left_and_the_settings_are_taken()
        {
            File.WriteAllText(OldSettings, "{}");
            File.WriteAllText(OldCode, "code");

            Assert.True(Import(path => path == OldCode ? "no" : null).Imported);

            Assert.True(File.Exists(Settings));
            Assert.False(File.Exists(Code));
        }

        [Fact]
        public void Settings_already_here_are_never_replaced()
        {
            File.WriteAllText(OldSettings, "old");
            File.WriteAllText(OldCode, "old");
            File.WriteAllText(Settings, "own");

            Assert.Equal(default, Import());
            Assert.Equal("own", File.ReadAllText(Settings));
            Assert.False(File.Exists(Code));
        }

        [Fact]
        public void Without_the_old_app_nothing_happens()
        {
            Assert.Equal(default, Import());
            Assert.Empty(Directory.GetFiles(DataDir));
        }

        [Fact]
        public void Settings_that_cannot_be_read_are_reported_and_not_taken()
        {
            File.WriteAllText(OldSettings, "{}");
            using var held = new FileStream(OldSettings, FileMode.Open, FileAccess.Read, FileShare.None);

            PcPowerCtlImport.Result result = Import();

            Assert.False(result.Imported);
            Assert.Contains(OldSettings, result.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Settings));
        }
    }
}
