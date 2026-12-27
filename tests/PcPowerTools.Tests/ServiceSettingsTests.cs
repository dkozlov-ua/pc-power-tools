using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>The service's side of the settings: revisions and guarded replacement, stored scripts and their folder, elevated steps.</summary>
    public sealed class ServiceSettingsTests : IDisposable
    {
        private readonly Rig _rig = new();

        public void Dispose() => _rig.Dispose();

        [Fact]
        public void Every_saved_change_raises_the_revision_and_an_unchanged_one_does_not()
        {
            long start = _rig.Settings.Revision;

            _rig.Settings.TryUpdate(s => s.Profiles[0].Name = "Quiet");
            _rig.Settings.TryUpdate(s => s.Profiles[0].Name = "Quiet");

            Assert.Equal(start + 1, _rig.Settings.Revision);
        }

        [Fact]
        public void A_replacement_is_saved_only_on_the_latest_revision_and_when_allowed()
        {
            var (settings, revision) = _rig.Settings.Snapshot;
            AppSettings proposed = SettingsStore.Clone(settings);
            proposed.Profiles[0].Name = "Quiet";

            Assert.Equal(ReplaceOutcome.Refused, _rig.Settings.TryReplace(proposed, revision, (_, _) => "no").Outcome);
            Assert.Equal(ReplaceOutcome.Conflict, _rig.Settings.TryReplace(proposed, revision - 1).Outcome);
            Assert.Equal("Silent", _rig.Settings.Current.Profiles[0].Name);

            ReplaceResult saved = _rig.Settings.TryReplace(proposed, revision, (current, next) =>
            {
                Assert.Equal("Silent", current.Profiles[0].Name);
                Assert.Equal("Quiet", next.Profiles[0].Name);
                return null;
            });
            Assert.Equal(ReplaceOutcome.Saved, saved.Outcome);
            Assert.Equal("Quiet", new SettingsStore(_rig.Settings.FilePath).Current.Profiles[0].Name);
        }

        [Fact]
        public void A_replacement_is_normalized_before_it_is_judged()
        {
            var (settings, revision) = _rig.Settings.Snapshot;
            AppSettings proposed = SettingsStore.Clone(settings);
            proposed.Profiles[0].Name = "A&B";
            proposed.Profiles[0].Steps[0].TimeoutSeconds = 0;

            string? judged = null;
            _rig.Settings.TryReplace(proposed, revision, (_, next) =>
            {
                judged = $"{next.Profiles[0].Name} {next.Profiles[0].Steps[0].TimeoutSeconds}";
                return null;
            });

            Assert.Equal("AB 1", judged);
        }

        [Fact]
        public void Scripts_are_kept_with_unique_ids_and_usable_names()
        {
            _rig.Settings.TryUpdate(s =>
            {
                s.Scripts.Add(new StoredScript { Id = "same", Name = "fan/../..\\evil?.ps1", Content = new string('x', StoredScript.MaxContentLength + 10) });
                s.Scripts.Add(new StoredScript { Id = "same", Name = "silent.ps1" });
            });

            AppSettings saved = new SettingsStore(_rig.Settings.FilePath).Current;
            Assert.Equal(2, saved.Scripts.Select(s => s.Id).Distinct().Count());
            Assert.Equal("fan....evil.ps1", saved.Scripts[0].Name);
            Assert.Equal(StoredScript.MaxContentLength, saved.Scripts[0].Content.Length);
        }

        [Theory]
        [InlineData("silent.ps1", true)]
        [InlineData("fan control.cmd", true)]
        [InlineData("_x.bat", true)]
        [InlineData("silent", false)]
        [InlineData("silent.", false)]
        [InlineData(".ps1", false)]
        [InlineData("NUL.ps1", false)]
        [InlineData("com1.cmd", false)]
        [InlineData("", false)]
        public void A_script_name_is_a_usable_file_name(string name, bool valid)
        {
            Assert.Equal(valid, ScriptNames.IsValid(name));
        }

        [Fact]
        public void The_scripts_folder_holds_exactly_the_stored_scripts()
        {
            string folder = Path.Combine(_rig.DataRoot, "scripts");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "stale.cmd"), "old");
            var settings = new AppSettings
            {
                Scripts =
                [
                    new StoredScript { Name = "silent.ps1", Content = "line 1\nline 2" },
                    new StoredScript { Name = "fan.cmd", Content = "@echo off\r\nexit /b 0" },
                    new StoredScript { Name = "SILENT.ps1", Content = "a second of the same name" },
                    new StoredScript { Name = "no extension", Content = "x" },
                ],
            };

            new ScriptFolder(folder).Sync(settings);

            Assert.Equal(["fan.cmd", "silent.ps1"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
            byte[] ps1 = File.ReadAllBytes(Path.Combine(folder, "silent.ps1"));
            Assert.Equal(Encoding.UTF8.GetPreamble(), ps1[..3]);
            Assert.Equal("line 1\r\nline 2", Encoding.UTF8.GetString(ps1[3..]));
            Assert.Equal("@echo off\r\nexit /b 0", File.ReadAllText(Path.Combine(folder, "fan.cmd")));
            Assert.NotEqual(0xEF, File.ReadAllBytes(Path.Combine(folder, "fan.cmd"))[0]);
        }

        [Fact]
        public async Task An_elevated_step_is_run_elevated_and_the_rest_not()
        {
            _rig.Settings.TryUpdate(s => s.Profiles[1].Steps[2].RunElevated = true);

            await _rig.Controller.ApplyAsync("perf", ApplyReason.Manual);

            Assert.Equal([("perf-1", false), ("perf-2", true)], _rig.Runner.Ran.Select(r => (r.Command, r.Elevated)));
        }

        [Fact]
        public async Task A_refused_elevated_step_stops_the_profile_and_says_why()
        {
            _rig.Settings.TryUpdate(s => s.Profiles[1].Steps[0].RunElevated = true);
            _rig.Runner.Answer = c => Task.FromResult(c == "perf-1" ? CommandResult.Refused(@"C:\Users\me\x.exe can be changed by ME\me") : FakeRunner.Ok());

            ApplyResult result = await _rig.Controller.ApplyAsync("perf", ApplyReason.Manual);

            Assert.Equal(ApplyOutcome.Failed, result.Outcome);
            Assert.Contains(@"was not run as administrator: C:\Users\me\x.exe can be changed by ME\me", result.Message, StringComparison.Ordinal);
            Assert.Equal(["perf-1"], _rig.Runner.Commands);
        }

        [Fact]
        public async Task The_detection_command_runs_elevated_when_set_to()
        {
            _rig.Settings.TryUpdate(s =>
            {
                s.SourceDetectionCommand = "detect";
                s.SourceDetectionElevated = true;
            });
            _rig.Runner.Answer = c => Task.FromResult(FakeRunner.Ok("usbc"));

            PowerSourceReading reading = await _rig.Reader.ReadAsync();

            Assert.Equal(PowerSource.UsbC, reading.Source);
            Assert.True(_rig.Runner.Ran.Single().Elevated);
        }

        [Fact]
        public void The_service_warns_of_elevated_commands_it_would_refuse()
        {
            string tool = Path.Combine(_rig.DataRoot, "tool.exe");
            File.WriteAllText(tool, "x");
            _rig.Contexts = elevated => new CommandContext(Environment.SystemDirectory,
                new System.Collections.Generic.Dictionary<string, string> { ["PATH"] = Environment.SystemDirectory });
            _rig.Settings.TryUpdate(s =>
            {
                s.Profiles[1].Steps[2] = new CommandStep { Command = $"\"{tool}\" --fast", RunElevated = true };
                s.Profiles[1].Steps[0].Command = $"\"{tool}\" --unelevated";
                s.SourceDetectionCommand = $"\"{tool}\" --detect";
                s.SourceDetectionElevated = true;
            });

            ServiceState state = _rig.Core.State();

            CommandWarning step = Assert.Single(state.Warnings, w => w.ProfileId == "perf");
            Assert.Equal(2, step.Step);
            Assert.Contains(tool, step.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(tool, Assert.Single(state.Warnings, w => w.ProfileId == null).Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
