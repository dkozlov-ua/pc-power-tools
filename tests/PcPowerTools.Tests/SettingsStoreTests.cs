using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    public sealed class SettingsStoreTests : IDisposable
    {
        private readonly TempDataScope _data = new();

        public void Dispose() => _data.Dispose();

        [Fact]
        public void A_first_start_has_three_empty_profiles_linked_to_ac_and_battery()
        {
            var store = new SettingsStore(_data.SettingsFile);

            Assert.False(store.LoadedExistingFile);
            Assert.Null(store.Problem);
            AppSettings s = store.Current;
            Assert.Equal(["Silent", "Balanced", "Performance"], s.Profiles.Select(p => p.Name));
            Assert.All(s.Profiles, p => Assert.Empty(p.Steps));
            Assert.Equal(s.Profiles[1].Id, s.AcProfileId);
            Assert.Equal(s.Profiles[0].Id, s.BatteryProfileId);
            Assert.Null(s.UsbCProfileId);
            Assert.Equal(s.Profiles[1].Id, s.ActiveProfileId);
            Assert.True(s.NotifyOnSourceChange);
            Assert.False(File.Exists(_data.SettingsFile)); // nothing is written until something changes
        }

        [Fact]
        public void Changes_are_saved_and_read_back()
        {
            var store = new SettingsStore(_data.SettingsFile);
            int changed = 0;
            store.Changed += () => changed++;

            Assert.True(store.TryUpdate(s =>
            {
                s.Profiles[0].Steps.Add(new CommandStep { Command = "\"C:\\Tools\\llt.exe\" quiet", TimeoutSeconds = 15 });
                s.SourceDetectionCommand = "powershell -File detect.ps1";
                s.UsbCProfileId = s.Profiles[2].Id;
                s.UpsProfileId = s.Profiles[0].Id;
                s.UpsKey = "bluetti-ble/00:11:22:33:44:55";
                s.UpsTitle = "Desk UPS";
            }));
            Assert.Equal(1, changed);

            var reread = new SettingsStore(_data.SettingsFile);
            Assert.True(reread.LoadedExistingFile);
            Assert.Equal("\"C:\\Tools\\llt.exe\" quiet", reread.Current.Profiles[0].Steps.Single().Command);
            Assert.Equal(15, reread.Current.Profiles[0].Steps.Single().TimeoutSeconds);
            Assert.Equal("powershell -File detect.ps1", reread.Current.SourceDetectionCommand);
            Assert.Equal(reread.Current.Profiles[2].Id, reread.Current.UsbCProfileId);
            Assert.Equal((reread.Current.Profiles[0].Id, "bluetti-ble/00:11:22:33:44:55", "Desk UPS"),
                (reread.Current.UpsProfileId, reread.Current.UpsKey, reread.Current.UpsTitle));
        }

        [Fact]
        public void An_update_that_changes_nothing_writes_nothing()
        {
            var store = new SettingsStore(_data.SettingsFile);
            int changed = 0;
            store.Changed += () => changed++;

            Assert.True(store.TryUpdate(_ => { }));
            Assert.Equal(0, changed);
            Assert.False(File.Exists(_data.SettingsFile));
        }

        [Fact]
        public void Current_is_a_snapshot_that_updates_never_touch()
        {
            var store = new SettingsStore(_data.SettingsFile);
            AppSettings before = store.Current;

            store.TryUpdate(s => s.Profiles[0].Name = "Quiet");

            Assert.Equal("Silent", before.Profiles[0].Name);
            Assert.Equal("Quiet", store.Current.Profiles[0].Name);
        }

        [Fact]
        public void Computed_properties_are_not_written()
        {
            var store = new SettingsStore(_data.SettingsFile);
            store.TryUpdate(s => s.Profiles[0].Name = "Quiet");

            string json = File.ReadAllText(_data.SettingsFile);
            Assert.DoesNotContain("DisplayName", json, StringComparison.Ordinal);
            Assert.DoesNotContain("CanDetectUsbC", json, StringComparison.Ordinal);
        }

        [Fact]
        public void Deleting_a_profile_unlinks_it_everywhere()
        {
            var store = new SettingsStore(_data.SettingsFile);
            string balanced = store.Current.Profiles[1].Id;

            store.TryUpdate(s => s.Profiles.RemoveAll(p => p.Id == balanced));

            Assert.Null(store.Current.AcProfileId);
            Assert.Null(store.Current.ActiveProfileId);
            Assert.NotNull(store.Current.BatteryProfileId);
        }

        [Fact]
        public void A_hand_edited_file_is_made_consistent()
        {
            File.WriteAllText(_data.SettingsFile, """
                {
                  // comments and trailing commas are fine
                  "profiles": [
                    { "id": "a", "name": "A", "color": "ff0000", "steps": [ { "command": "x", "timeoutSeconds": 0 }, null ] },
                    { "id": "a", "name": "Duplicate id", "color": "not a colour", "steps": [ { "command": "y", "timeoutSeconds": 999999 } ] },
                    null,
                  ],
                  "activeProfileId": "gone",
                  "acProfileId": "a",
                  "batteryProfileId": "missing",
                }
                """);

            var store = new SettingsStore(_data.SettingsFile);

            Assert.Null(store.Problem);
            AppSettings s = store.Current;
            Assert.Equal(2, s.Profiles.Count);
            Assert.Equal("#FF0000", s.Profiles[0].Color);
            Assert.Equal(1, s.Profiles[0].Steps.Single().TimeoutSeconds);
            Assert.NotEqual("a", s.Profiles[1].Id);
            Assert.Equal(ProfileColors.Default, s.Profiles[1].Color);
            Assert.Equal(CommandStep.MaxTimeoutSeconds, s.Profiles[1].Steps.Single().TimeoutSeconds);
            Assert.Null(s.ActiveProfileId);
            Assert.Equal("a", s.AcProfileId);
            Assert.Null(s.BatteryProfileId);
        }

        [Fact]
        public void An_unreadable_file_is_kept_aside_and_the_defaults_are_used()
        {
            File.WriteAllText(_data.SettingsFile, "{ this is not json");

            var store = new SettingsStore(_data.SettingsFile);

            Assert.NotNull(store.Problem);
            Assert.False(store.IsReadOnly);
            Assert.Equal(3, store.Current.Profiles.Count);
            string backup = Assert.Single(Directory.GetFiles(_data.Root, "settings.json.bak-*"));
            Assert.Equal("{ this is not json", File.ReadAllText(backup));
            Assert.True(store.TryUpdate(s => s.Profiles[0].Name = "Fresh"));
        }

        [Fact]
        public void A_file_from_a_newer_version_is_never_written_over()
        {
            const string newer = """{ "SchemaVersion": 99, "Profiles": [ { "Id": "x", "Name": "Future", "Color": "#123456" } ] }""";
            File.WriteAllText(_data.SettingsFile, newer);

            var store = new SettingsStore(_data.SettingsFile);

            Assert.True(store.IsReadOnly);
            Assert.NotNull(store.Problem);
            Assert.Equal("Future", store.Current.Profiles.Single().Name);
            Assert.False(store.TryUpdate(s => s.Profiles[0].Name = "Changed"));
            Assert.Equal(newer, File.ReadAllText(_data.SettingsFile));
        }

        [Fact]
        public void Long_names_and_commands_are_bounded()
        {
            var store = new SettingsStore(_data.SettingsFile);

            store.TryUpdate(s =>
            {
                s.Profiles[0].Name = new string('n', 100);
                s.Profiles[0].Steps.Add(new CommandStep { Command = new string('c', 10_000) });
            });

            Assert.Equal(SettingsStore.MaxNameLength, store.Current.Profiles[0].Name.Length);
            Assert.Equal(SettingsStore.MaxCommandLength, store.Current.Profiles[0].Steps[0].Command.Length);
        }

        [Fact]
        public void Find_by_name_ignores_case_and_spaces_and_falls_back_to_the_id()
        {
            var store = new SettingsStore(_data.SettingsFile);
            AppSettings s = store.Current;

            Assert.Equal("Performance", s.FindByNameOrId("  performance ")?.Name);
            Assert.Equal("Silent", s.FindByNameOrId(s.Profiles[0].Id)?.Name);
            Assert.Null(s.FindByNameOrId("Turbo"));
        }

        [Fact]
        public void The_file_is_written_whole()
        {
            var store = new SettingsStore(_data.SettingsFile);
            store.TryUpdate(s => s.NotifyOnSourceChange = false);

            var json = JsonNode.Parse(File.ReadAllText(_data.SettingsFile))!;
            Assert.Equal(AppSettings.CurrentSchemaVersion, json["SchemaVersion"]!.GetValue<int>());
            Assert.False(json["NotifyOnSourceChange"]!.GetValue<bool>());
            Assert.Empty(Directory.GetFiles(_data.Root, "*.tmp"));
        }
    }
}
