using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PcPowerTools.Core;
using PcPowerTools.ViewModels;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>What the window lets each kind of client change: the tray's, the administrator window, someone without an administrator account.</summary>
    public sealed class ViewModelRightsTests : IDisposable
    {
        private readonly Rig _rig = new(s =>
        {
            s.Profiles[1].Steps[2].RunElevated = true; // perf: perf-1, blank, perf-2 (elevated)
            s.Scripts.Add(new StoredScript { Id = "script", Name = "silent.ps1", Content = "powercfg" });
        });
        private readonly List<MainViewModel> _vms = [];
        private int _adminWindowsOpened;

        public void Dispose()
        {
            foreach (MainViewModel vm in _vms) vm.Dispose();
            _rig.Dispose();
        }

        private MainViewModel Window(ClientRights rights)
        {
            var vm = new MainViewModel(_rig.ServiceWith(rights), new FakeUpdater(), new FakeStartupRegistration(), post: a => a(), exit: () => { },
                editAsAdministrator: () => _adminWindowsOpened++);
            vm.Start();
            vm.EditedProfileId = "perf";
            _vms.Add(vm);
            return vm;
        }

        [Fact]
        public void The_trays_window_shows_elevated_commands_locked_and_offers_the_administrator_window()
        {
            MainViewModel vm = Window(ClientRights.Edit);
            StepViewModel unelevated = vm.Editor.Steps[0], elevated = vm.Editor.Steps[2];

            Assert.True(vm.CanEdit);
            Assert.False(vm.CanEditElevated);
            Assert.True(unelevated.IsEditable);
            Assert.False(unelevated.CanChangeElevation);
            Assert.True(elevated.RunElevated);
            Assert.True(elevated.IsLocked);
            Assert.False(elevated.RemoveCommand.CanExecute(null));
            Assert.False(elevated.MoveUpCommand.CanExecute(null));
            Assert.False(vm.Editor.CanEditName); // Performance has a command that runs as administrator
            Assert.True(vm.Scripts.IsReadOnly);
            Assert.False(vm.Scripts.NewScriptCommand.CanExecute(null));

            Assert.True(vm.ShowsEditAsAdministrator);
            vm.EditAsAdministratorCommand.Execute(null);
            Assert.Equal(1, _adminWindowsOpened);
        }

        [Fact]
        public void Without_the_rights_an_elevated_command_is_not_changed_and_the_window_says_why()
        {
            MainViewModel vm = Window(ClientRights.Edit);

            vm.Editor.Steps[2].Command = "evil";
            vm.Editor.Steps[0].RunElevated = true;

            Assert.Equal("perf-2", _rig.Settings.Current.Profiles[1].Steps[2].Command);
            Assert.False(_rig.Settings.Current.Profiles[1].Steps[0].RunElevated);
            Assert.Equal(ElevationPolicy.NeedsAdministrator, vm.SettingsProblem);
            // The window goes back to what is saved.
            Assert.Equal("perf-2", vm.Editor.Steps[2].Command);
            Assert.False(vm.Editor.Steps[0].RunElevated);

            // An allowed change clears the message.
            vm.Editor.Steps[0].Command = "perf-1b";
            Assert.Equal("perf-1b", _rig.Settings.Current.Profiles[1].Steps[0].Command);
            Assert.False(vm.HasSettingsProblem);
        }

        [Fact]
        public void The_administrator_window_changes_what_runs_as_administrator()
        {
            MainViewModel vm = Window(ClientRights.Admin);
            Assert.False(vm.ShowsEditAsAdministrator);
            Assert.True(vm.Editor.CanEditName);

            vm.Editor.Steps[0].RunElevated = true;
            vm.Editor.Steps[2].Command = "ryzenadj --fast";
            vm.DetectionCommand = "detect.cmd";
            vm.DetectionElevated = true;

            PowerProfile perf = _rig.Settings.Current.Profiles[1];
            Assert.True(perf.Steps[0].RunElevated);
            Assert.Equal("ryzenadj --fast", perf.Steps[2].Command);
            Assert.True(_rig.Settings.Current.SourceDetectionElevated);
            Assert.False(vm.IsDetectionLocked);

            // The tray's window now shows the detection command locked.
            MainViewModel tray = Window(ClientRights.Edit);
            Assert.True(tray.IsDetectionLocked);
        }

        [Fact]
        public void The_administrator_window_edits_the_scripts()
        {
            MainViewModel vm = Window(ClientRights.Admin);
            ScriptsViewModel scripts = vm.Scripts;
            Assert.Equal("script", scripts.EditedScriptId);
            Assert.Equal("silent.ps1", scripts.Name);

            scripts.NewScriptCommand.Execute(null);
            Assert.Equal("script1.ps1", scripts.Name);
            Assert.Contains("%PCPOWERTOOLS_SCRIPTS%\\script1.ps1", scripts.Content, StringComparison.Ordinal);
            scripts.Name = "fan";
            Assert.True(scripts.HasNameProblem);
            scripts.Name = "fan.cmd";
            Assert.False(scripts.HasNameProblem);
            scripts.Content = "exit /b 0";

            StoredScript added = _rig.Settings.Current.Scripts[1];
            Assert.Equal(("fan.cmd", "exit /b 0"), (added.Name, added.Content));
            Assert.Equal(["silent.ps1", "fan.cmd"], scripts.Choices.Select(c => c.Name));

            scripts.DeleteCommand.Execute(null);
            Assert.Equal("Delete?", scripts.DeleteText);
            scripts.DeleteCommand.Execute(null);
            Assert.Equal(["silent.ps1"], _rig.Settings.Current.Scripts.Select(s => s.Name));
            Assert.Equal("script", scripts.EditedScriptId);
        }

        [Fact]
        public void Without_an_administrator_account_the_window_only_switches()
        {
            MainViewModel vm = Window(ClientRights.Use);

            Assert.False(vm.CanEdit);
            Assert.False(vm.ShowsEditAsAdministrator);
            Assert.False(vm.NewProfileCommand.CanExecute(null));
            Assert.False(vm.Editor.AddStepCommand.CanExecute(null));
            Assert.True(vm.Editor.Steps[0].IsLocked);
            Assert.All(vm.Links, l => Assert.False(l.IsEnabled));

            vm.Profiles[0].IsActive = true;
            Eventually.True(() => _rig.Settings.Current.ActiveProfileId == "silent", "Silent to be chosen");
        }

        [Fact]
        public void An_elevated_command_the_service_would_refuse_shows_why()
        {
            string tool = Path.Combine(_rig.DataRoot, "tool.exe");
            File.WriteAllText(tool, "x");
            _rig.Contexts = _ => new CommandContext(Environment.SystemDirectory, new Dictionary<string, string>());
            _rig.Settings.TryUpdate(s => s.Profiles[1].Steps[2].Command = $"\"{tool}\"");

            MainViewModel vm = Window(ClientRights.Edit);

            Assert.True(vm.Editor.Steps[2].HasWarning);
            Assert.Contains(tool, vm.Editor.Steps[2].Warning, StringComparison.OrdinalIgnoreCase);
            Assert.False(vm.Editor.Steps[0].HasWarning);
        }
    }
}
