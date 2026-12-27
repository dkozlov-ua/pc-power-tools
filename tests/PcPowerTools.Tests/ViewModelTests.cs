using System;
using System.Linq;
using System.Threading.Tasks;
using PcPowerTools.Core;
using PcPowerTools.ViewModels;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>The window's logic against fakes: what each control saves and what it shows.</summary>
    public sealed class ViewModelTests : IDisposable
    {
        private readonly Rig _rig = new();
        private readonly FakeStartupRegistration _startup = new();
        private readonly MainViewModel _vm;

        public ViewModelTests()
        {
            _vm = new MainViewModel(_rig.Service, new FakeUpdater(), _startup, post: a => a(), exit: () => { });
            _vm.Start();
        }

        public void Dispose()
        {
            _vm.Dispose();
            _rig.Dispose();
        }

        [Fact]
        public void Every_profile_has_a_button_with_its_colour_and_linked_sources()
        {
            Assert.Equal(["Silent", "Performance"], _vm.Profiles.Select(p => p.Name));
            Assert.Equal("#22C55E", _vm.Profiles[0].Color);
            Assert.Equal("Battery", _vm.Profiles[0].Hint);
            Assert.Equal("AC", _vm.Profiles[1].Hint);
            Assert.All(_vm.Profiles, p => Assert.False(p.IsActive));
        }

        [Fact]
        public void Choosing_a_button_switches_the_profile()
        {
            _vm.Profiles[0].IsActive = true;

            Eventually.True(() => _rig.Runner.Commands.SequenceEqual(["silent-1"]), "Silent's command");
            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Eventually.True(() => _vm.Status.StartsWith("Silent applied at", StringComparison.Ordinal), "the status");
            Assert.False(_vm.IsStatusError);
        }

        [Fact]
        public async Task Choosing_a_button_running_a_profile_or_reapplying_changes_no_link()
        {
            await _rig.Controller.StartAsync(applyProfile: false);

            await _vm.SelectProfileAsync("silent");
            await _vm.ReapplyCommand.ExecuteAsync(null);
            _vm.EditedProfileId = "silent";
            await _vm.Editor.ApplyCommand.ExecuteAsync(null);

            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Assert.Equal("perf", _vm.Links.Single(l => l.Source == PowerSource.Ac).SelectedId);
            Assert.Equal("Battery", _vm.Profiles[0].Hint);
            Assert.Equal("AC", _vm.Profiles[1].Hint);
        }

        [Fact]
        public async Task A_switch_from_elsewhere_moves_the_check_mark()
        {
            await _rig.Controller.ApplyAsync("perf", ApplyReason.CommandLine);

            Assert.True(_vm.Profiles[1].IsActive);
            Assert.False(_vm.Profiles[0].IsActive);
            Assert.True(_vm.ReapplyCommand.CanExecute(null));
        }

        [Fact]
        public async Task A_failed_switch_shows_as_an_error()
        {
            _rig.Runner.Answer = _ => Task.FromResult(FakeRunner.Exit(4));

            await _vm.SelectProfileAsync("silent");

            Assert.True(_vm.IsStatusError);
            Assert.Contains("exited with code 4", _vm.Status, StringComparison.Ordinal);
        }

        [Fact]
        public void A_link_saves_which_profile_a_source_switches_to()
        {
            SourceLinkViewModel battery = _vm.Links.Single(l => l.Source == PowerSource.Battery);
            Assert.Equal("silent", battery.SelectedId);
            Assert.Equal(["None", "Silent", "Performance"], battery.Choices.Select(c => c.Name));

            battery.SelectedId = "perf";
            Assert.Equal("perf", _rig.Settings.Current.BatteryProfileId);

            battery.SelectedId = ProfileChoice.NoneId;
            Assert.Null(_rig.Settings.Current.BatteryProfileId);

            // A combo box letting go of its selection (its item was removed) changes nothing.
            battery.SelectedId = "silent";
            battery.SelectedId = null;
            Assert.Equal("silent", _rig.Settings.Current.BatteryProfileId);
        }

        [Fact]
        public void Usb_c_can_be_linked_only_with_a_detection_command()
        {
            SourceLinkViewModel usbc = _vm.Links.Single(l => l.Source == PowerSource.UsbC);
            Assert.False(usbc.IsEnabled);

            _vm.DetectionCommand = "detect.cmd";

            Assert.True(usbc.IsEnabled);
            Assert.Equal("detect.cmd", _rig.Settings.Current.SourceDetectionCommand);
        }

        [Fact]
        public void The_ups_can_be_linked_only_once_one_is_chosen()
        {
            SourceLinkViewModel link = _vm.Links.Single(l => l.Source == PowerSource.Ups);
            Assert.Equal("On UPS", link.Label);
            Assert.False(link.IsEnabled);
            Assert.False(_vm.Ups.CanChoose);

            _rig.Ups.Set(grid: true);
            Assert.True(_vm.Ups.CanChoose);
            Assert.Equal(["None", "Desk UPS"], _vm.Ups.Choices.Select(c => c.Name));
            Assert.Equal("Choose the UPS the AC adapter is plugged into.", _vm.Ups.Status);
            _vm.Ups.SelectedKey = "ups/1";

            Assert.Equal(("ups/1", "Desk UPS"), (_rig.Settings.Current.UpsKey, _rig.Settings.Current.UpsTitle));
            Assert.True(link.IsEnabled);
            link.SelectedId = "silent";
            Assert.Equal("silent", _rig.Settings.Current.UpsProfileId);
            Assert.Equal("Battery · UPS", _vm.Profiles[0].Hint);
        }

        [Fact]
        public void The_chosen_ups_stays_in_the_list_while_it_is_not_found()
        {
            _rig.Ups.Set(grid: true);
            _vm.Ups.SelectedKey = "ups/1";

            _rig.Ups.State = new UpsState { HasCode = true, Problem = "UPS Tools is not heard." };
            _rig.Settings.TryUpdate(s => s.NotifyOnSourceChange = false); // any refresh

            Assert.Equal(["None", "Desk UPS"], _vm.Ups.Choices.Select(c => c.Name));
            Assert.Equal("ups/1", _vm.Ups.SelectedKey);
            _vm.Ups.SelectedKey = null; // a combo box letting go of its selection
            Assert.Equal("ups/1", _rig.Settings.Current.UpsKey);
            Assert.True(_vm.Ups.HasProblem);

            _vm.Ups.SelectedKey = ProfileChoice.NoneId;
            Assert.Equal((null, null), (_rig.Settings.Current.UpsKey, _rig.Settings.Current.UpsTitle));
        }

        [Fact]
        public void The_state_of_the_ups_is_told()
        {
            _rig.Settings.TryUpdate(s => s.UpsKey = "ups/1");
            Assert.Equal("Enter the sharing code to follow it.", _vm.Ups.Status);
            _rig.Ups.Set(grid: true);
            Assert.Equal("On the grid. Read through DESK.", _vm.Ups.Status);
            _rig.Ups.Set(grid: false);
            Assert.Equal("The grid is lost: running on its battery. Read through DESK.", _vm.Ups.Status);
            _rig.Ups.Set(grid: null, answering: false);
            Assert.Equal("Waiting for its first reading…", _vm.Ups.Status);
            _rig.Ups.State = new UpsState { HasCode = true, GridPresent = false, Problem = "Gone." };
            _rig.Settings.TryUpdate(s => s.NotifyOnSourceChange = false);
            Assert.StartsWith("Not answering. The grid was lost", _vm.Ups.Status, StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_sharing_code_is_sent_once_and_not_kept()
        {
            Assert.False(_vm.Ups.SaveCodeCommand.CanExecute(null));
            _vm.Ups.Code = "wrong";
            _rig.Ups.Refusal = "That is not a sharing code.";
            await _vm.Ups.SaveCodeCommand.ExecuteAsync(null);
            Assert.Equal("That is not a sharing code.", _vm.Ups.CodeProblem);
            Assert.Equal("wrong", _vm.Ups.Code); // to correct it

            _rig.Ups.Refusal = null;
            _vm.Ups.Code = FakeUpsSharer.Code;
            Assert.False(_vm.Ups.HasCodeProblem);
            await _vm.Ups.SaveCodeCommand.ExecuteAsync(null);
            Assert.Equal([FakeUpsSharer.Code], _rig.Ups.Codes);
            Assert.Equal(string.Empty, _vm.Ups.Code);
            Assert.True(_vm.Ups.HasCode);

            await _vm.Ups.ForgetCodeCommand.ExecuteAsync(null);
            Assert.False(_vm.Ups.HasCode);
        }

        [Fact]
        public async Task The_current_source_is_shown()
        {
            Assert.Equal("…", _vm.SourceText);

            await _rig.Controller.StartAsync(applyProfile: false);

            Assert.Equal("AC adapter", _vm.SourceText);
            Assert.True(_vm.Links.Single(l => l.Source == PowerSource.Ac).IsCurrent);
            Assert.False(_vm.Links.Single(l => l.Source == PowerSource.Battery).IsCurrent);
        }

        [Fact]
        public async Task Detect_reads_the_source_now_and_shows_a_failing_command()
        {
            await _rig.Controller.StartAsync(applyProfile: false);
            _vm.DetectionCommand = "detect";
            _rig.Runner.Answer = c => Task.FromResult(c == "detect" ? FakeRunner.Ok("usbc") : FakeRunner.Ok());

            await _vm.DetectCommand.ExecuteAsync(null);
            Assert.Equal("USB-C", _vm.SourceText);
            Assert.Equal("Detected: USB-C.", _vm.Status);

            _rig.Runner.Answer = c => Task.FromResult(c == "detect" ? FakeRunner.Exit(9) : FakeRunner.Ok());
            await _vm.DetectCommand.ExecuteAsync(null);
            Assert.True(_vm.HasSourceProblem);
            Assert.Contains("exited with code 9", _vm.SourceProblem, StringComparison.Ordinal);
        }

        [Fact]
        public void The_editor_shows_the_first_profile_until_one_is_chosen()
        {
            Assert.Equal("silent", _vm.EditedProfileId);
            Assert.Equal("Silent", _vm.Editor.Name);
            Assert.Equal("#22C55E", _vm.Editor.Color);
            Assert.True(_vm.Editor.Swatches.Single(s => s.Hex == "#22C55E").IsSelected);
            Assert.Equal(["silent-1"], _vm.Editor.Steps.Select(s => s.Command));

            _vm.EditedProfileId = "perf";

            Assert.Equal("Performance", _vm.Editor.Name);
            Assert.Equal(3, _vm.Editor.Steps.Count);
        }

        [Fact]
        public void Editing_saves_the_name_and_colour()
        {
            _vm.Editor.Name = "Quiet";
            Assert.Equal("Quiet", _rig.Settings.Current.Profiles[0].Name);
            Assert.Equal("Quiet", _vm.Profiles[0].Name);
            Assert.Equal("Quiet", _vm.EditChoices[0].Name);

            _vm.Editor.Swatches.Single(s => s.Hex == "#A855F7").IsSelected = true;
            Assert.Equal("#A855F7", _rig.Settings.Current.Profiles[0].Color);
            Assert.Equal("#A855F7", _vm.Editor.Color);

            // A colour being typed is saved once it is one.
            _vm.Editor.Color = "#12";
            Assert.False(_vm.Editor.IsColorValid);
            Assert.Equal("#A855F7", _rig.Settings.Current.Profiles[0].Color);
            _vm.Editor.Color = "#123456";
            Assert.True(_vm.Editor.IsColorValid);
            Assert.Equal("#123456", _rig.Settings.Current.Profiles[0].Color);
            Assert.All(_vm.Editor.Swatches, s => Assert.False(s.IsSelected));
        }

        [Fact]
        public void A_cleared_name_stays_cleared_while_it_is_retyped()
        {
            _vm.Editor.Name = string.Empty;

            Assert.Equal(string.Empty, _vm.Editor.Name);
            Assert.Equal("Unnamed", _vm.Profiles[0].Name);
        }

        [Fact]
        public void Commands_are_added_edited_reordered_and_removed()
        {
            ProfileEditorViewModel editor = _vm.Editor;

            editor.AddStepCommand.Execute(null);
            Assert.Equal(2, editor.Steps.Count);
            editor.Steps[1].Command = "silent-2";
            editor.Steps[1].TimeoutSeconds = 5;
            Assert.Equal(["silent-1", "silent-2"], _rig.Settings.Current.Profiles[0].Steps.Select(s => s.Command));
            Assert.Equal(5, _rig.Settings.Current.Profiles[0].Steps[1].TimeoutSeconds);

            Assert.False(editor.Steps[0].MoveUpCommand.CanExecute(null));
            Assert.False(editor.Steps[1].MoveDownCommand.CanExecute(null));
            editor.Steps[1].MoveUpCommand.Execute(null);
            Assert.Equal(["silent-2", "silent-1"], _rig.Settings.Current.Profiles[0].Steps.Select(s => s.Command));
            Assert.Equal(["silent-2", "silent-1"], editor.Steps.Select(s => s.Command));
            Assert.Equal(["1", "2"], editor.Steps.Select(s => s.Number));

            editor.Steps[0].RemoveCommand.Execute(null);
            Assert.Equal(["silent-1"], _rig.Settings.Current.Profiles[0].Steps.Select(s => s.Command));
            Assert.Single(editor.Steps);
        }

        [Fact]
        public void A_timeout_is_kept_in_range()
        {
            _vm.Editor.Steps[0].TimeoutSeconds = 0;
            Assert.Equal(1, _vm.Editor.Steps[0].TimeoutSeconds);
            _vm.Editor.Steps[0].TimeoutSeconds = 100_000;
            Assert.Equal(CommandStep.MaxTimeoutSeconds, _rig.Settings.Current.Profiles[0].Steps[0].TimeoutSeconds);
        }

        [Fact]
        public void A_new_profile_gets_a_free_name_and_colour_and_is_edited()
        {
            _vm.NewProfileCommand.Execute(null);

            PowerProfile added = _rig.Settings.Current.Profiles.Last();
            Assert.Equal("Profile 3", added.Name);
            Assert.Equal(ProfileColors.Palette[1], added.Color); // green and red are taken
            Assert.Equal(added.Id, _vm.EditedProfileId);
            Assert.Equal("Profile 3", _vm.Editor.Name);
            Assert.Equal(3, _vm.Profiles.Count);
        }

        [Fact]
        public void Delete_asks_once_then_deletes()
        {
            _vm.EditedProfileId = "perf";

            _vm.Editor.DeleteCommand.Execute(null);
            Assert.Equal("Delete?", _vm.Editor.DeleteText);
            Assert.Equal(2, _rig.Settings.Current.Profiles.Count);

            _vm.Editor.DeleteCommand.Execute(null);
            Assert.Equal(["silent"], _rig.Settings.Current.Profiles.Select(p => p.Id));
            Assert.Null(_rig.Settings.Current.AcProfileId);
            Assert.Equal("silent", _vm.EditedProfileId);
            Assert.Equal("Delete", _vm.Editor.DeleteText);
        }

        [Fact]
        public void Hiding_the_window_takes_back_a_half_asked_delete()
        {
            _vm.Editor.DeleteCommand.Execute(null);
            _vm.OnHidden();

            Assert.False(_vm.Editor.IsConfirmingDelete);
            _vm.Editor.DeleteCommand.Execute(null);
            Assert.Equal(2, _rig.Settings.Current.Profiles.Count);
        }

        [Fact]
        public void With_every_profile_deleted_there_is_nothing_to_edit()
        {
            _rig.Settings.TryUpdate(s => s.Profiles.Clear());

            Assert.False(_vm.HasProfiles);
            Assert.Null(_vm.EditedProfileId);
            Assert.Null(_vm.Editor.Id);
            Assert.False(_vm.Editor.AddStepCommand.CanExecute(null));
        }

        [Fact]
        public void Run_now_applies_the_edited_profile()
        {
            _vm.EditedProfileId = "perf";

            _vm.Editor.ApplyCommand.Execute(null);

            Eventually.True(() => _rig.Settings.Current.ActiveProfileId == "perf" && _rig.Runner.Ran.Count == 2, "Performance's commands");
        }

        [Fact]
        public void Start_with_windows_and_notifications_are_switches()
        {
            _vm.StartWithWindows = true;
            Assert.True(_startup.IsEnabled);
            _startup.Fails = true;
            _vm.StartWithWindows = false;
            Assert.True(_vm.StartWithWindows);
            Assert.Contains("Start with Windows", _vm.Status, StringComparison.Ordinal);

            _vm.NotifyOnSourceChange = false;
            Assert.False(_rig.Settings.Current.NotifyOnSourceChange);
        }

        [Fact]
        public void A_settings_problem_is_shown()
        {
            Assert.False(_vm.HasSettingsProblem);

            using var data = new TempDataScope();
            System.IO.File.WriteAllText(data.SettingsFile, "not json");
            var settings = new SettingsStore(data.SettingsFile);
            var hub = new NotificationHub();
            using var controller = new PowerController(settings, _rig.Reader, _rig.Runner, hub);
            using var core = new ServiceCore(settings, controller, hub, null, data.Root, data.Root);
            using var service = new LocalPowerService(core, ClientRights.Admin);
            using var vm = new MainViewModel(service, new FakeUpdater(), _startup, post: a => a(), exit: () => { });
            vm.Start();

            Assert.True(vm.HasSettingsProblem);
            Assert.Contains("could not be read", vm.SettingsProblem, StringComparison.Ordinal);
        }
    }
}
