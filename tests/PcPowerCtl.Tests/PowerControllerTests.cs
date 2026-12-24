using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PcPowerCtl.Core;
using Xunit;

namespace PcPowerCtl.Tests
{
    public sealed class PowerControllerTests : IDisposable
    {
        private readonly Rig _rig = new();

        public void Dispose() => _rig.Dispose();

        [Fact]
        public async Task Startup_applies_the_profile_linked_to_the_power_source()
        {
            await _rig.Controller.StartAsync(applyProfile: true);

            Assert.Equal(PowerSource.Ac, _rig.Controller.Source);
            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);
            // Blank commands are skipped; the rest run in order, each with its own timeout.
            Assert.Equal(["perf-1", "perf-2"], _rig.Runner.Commands);
            Assert.Equal(TimeSpan.FromSeconds(30), _rig.Runner.Ran.First().Timeout);
            Assert.Empty(_rig.Notifier.Shown);
            Assert.False(_rig.Controller.Status.IsError);
        }

        [Fact]
        public async Task Startup_with_no_linked_profile_applies_the_last_active_one()
        {
            _rig.Settings.TryUpdate(s => { s.AcProfileId = null; s.ActiveProfileId = "silent"; });

            await _rig.Controller.StartAsync(applyProfile: true);

            Assert.Equal(["silent-1"], _rig.Runner.Commands);
        }

        [Fact]
        public async Task Startup_for_a_profile_set_launch_applies_nothing()
        {
            await _rig.Controller.StartAsync(applyProfile: false);

            Assert.Equal(PowerSource.Ac, _rig.Controller.Source);
            Assert.Empty(_rig.Runner.Ran);
        }

        [Fact]
        public async Task Commands_see_the_profile_the_source_and_why()
        {
            _rig.Line.IsOnline = false;
            await _rig.Controller.StartAsync(applyProfile: true);

            var environment = _rig.Runner.Ran.Single().Environment!;
            Assert.Equal("Silent", environment["PCPOWERCTL_PROFILE_NAME"]);
            Assert.Equal("battery", environment["PCPOWERCTL_POWER_SOURCE"]);
            Assert.Equal("startup", environment["PCPOWERCTL_REASON"]);
        }

        [Fact]
        public async Task A_failing_command_stops_the_profile_and_notifies()
        {
            _rig.Runner.Answer = command => Task.FromResult(command == "perf-1" ? FakeRunner.Exit(2) : FakeRunner.Ok());

            ApplyResult result = await _rig.Controller.ApplyAsync("perf", ApplyReason.Manual);

            Assert.Equal(ApplyOutcome.Failed, result.Outcome);
            Assert.Equal(["perf-1"], _rig.Runner.Commands);
            Assert.True(_rig.Controller.Status.IsError);
            Assert.Contains("command 1 of 2 exited with code 2", _rig.Controller.Status.Message, StringComparison.Ordinal);
            var (title, text) = Assert.Single(_rig.Notifier.Shown);
            Assert.Equal("Performance: a command failed", title);
            Assert.Contains("skipped", text, StringComparison.Ordinal);
            // The choice holds even though its commands failed.
            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);
        }

        [Fact]
        public async Task A_timed_out_command_fails_the_profile_too()
        {
            _rig.Runner.Answer = _ => Task.FromResult(FakeRunner.Timeout());

            ApplyResult result = await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);

            Assert.Equal(ApplyOutcome.Failed, result.Outcome);
            Assert.Contains("did not finish", result.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_unknown_profile_runs_nothing()
        {
            ApplyResult result = await _rig.Controller.ApplyAsync("nope", ApplyReason.CommandLine);

            Assert.Equal(ApplyOutcome.UnknownProfile, result.Outcome);
            Assert.Empty(_rig.Runner.Ran);
        }

        [Fact]
        public async Task A_profile_with_no_commands_just_becomes_active()
        {
            _rig.Settings.TryUpdate(s => s.Profiles[0].Steps.Clear());

            ApplyResult result = await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);

            Assert.Equal(ApplyOutcome.Succeeded, result.Outcome);
            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Assert.Contains("no commands", _rig.Controller.Status.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_newer_choice_skips_the_rest_of_the_older_one()
        {
            var firstCommand = new TaskCompletionSource<CommandResult>();
            var firstStarted = new TaskCompletionSource();
            _rig.Runner.Answer = command =>
            {
                if (command != "perf-1") return Task.FromResult(FakeRunner.Ok());
                firstStarted.TrySetResult();
                return firstCommand.Task;
            };

            Task<ApplyResult> older = _rig.Controller.ApplyAsync("perf", ApplyReason.Manual);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<ApplyResult> newer = _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);
            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId); // at once
            firstCommand.SetResult(FakeRunner.Ok());

            Assert.Equal(ApplyOutcome.Superseded, (await older).Outcome);
            Assert.Equal(ApplyOutcome.Succeeded, (await newer).Outcome);
            Assert.Equal(["perf-1", "silent-1"], _rig.Runner.Commands); // perf-2 skipped, never interleaved
        }

        [Fact]
        public async Task A_power_source_change_notifies_and_switches_to_the_linked_profile()
        {
            await _rig.Controller.StartAsync(applyProfile: true);
            _rig.Runner.Ran.Clear();

            _rig.Line.IsOnline = false;
            _rig.Controller.PowerStatusChanged();

            Eventually.True(() => _rig.Settings.Current.ActiveProfileId == "silent" && _rig.Runner.Ran.Count == 1, "the switch to Silent");
            Assert.Equal(PowerSource.Battery, _rig.Controller.Source);
            Assert.Equal("power-source", _rig.Runner.Ran.Single().Environment!["PCPOWERCTL_REASON"]);
            var (title, text) = Assert.Single(_rig.Notifier.Shown);
            Assert.Equal("Power source: Battery", title);
            Assert.Equal("Switching to Silent.", text);
        }

        [Fact]
        public async Task Power_status_changes_settle_before_anything_happens()
        {
            await _rig.Controller.StartAsync(applyProfile: true);
            _rig.Runner.Ran.Clear();

            // A charger flapping: off, on, off within the settle delay is one change, to battery.
            _rig.Line.IsOnline = false;
            _rig.Controller.PowerStatusChanged();
            _rig.Line.IsOnline = true;
            _rig.Controller.PowerStatusChanged();
            _rig.Line.IsOnline = false;
            _rig.Controller.PowerStatusChanged();

            Eventually.True(() => _rig.Runner.Ran.Count == 1, "one switch");
            Thread.Sleep(300);
            Assert.Single(_rig.Runner.Ran);
            Assert.Single(_rig.Notifier.Shown);
        }

        [Fact]
        public async Task A_status_change_with_the_same_source_does_nothing()
        {
            await _rig.Controller.StartAsync(applyProfile: true);
            _rig.Runner.Ran.Clear();

            await _rig.Controller.CheckSourceAsync();

            Assert.Empty(_rig.Runner.Ran);
            Assert.Empty(_rig.Notifier.Shown);
        }

        [Fact]
        public async Task A_manual_choice_becomes_the_profile_of_the_current_source()
        {
            await _rig.Controller.StartAsync(applyProfile: true);

            await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual); // on AC
            Assert.Equal("silent", _rig.Settings.Current.AcProfileId);
            Assert.Equal("silent", _rig.Settings.Current.BatteryProfileId); // untouched

            _rig.Line.IsOnline = false;
            await _rig.Controller.CheckSourceAsync();
            await _rig.Controller.ApplyAsync("perf", ApplyReason.Manual); // on battery
            Assert.Equal("perf", _rig.Settings.Current.BatteryProfileId);
            Assert.Equal("silent", _rig.Settings.Current.AcProfileId);

            _rig.Line.IsOnline = true;
            await _rig.Controller.CheckSourceAsync();
            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            _rig.Line.IsOnline = false;
            await _rig.Controller.CheckSourceAsync();
            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);
        }

        [Fact]
        public async Task A_manual_choice_links_a_source_that_had_none()
        {
            _rig.Settings.TryUpdate(s => s.BatteryProfileId = null);
            _rig.Line.IsOnline = false;
            await _rig.Controller.StartAsync(applyProfile: true);

            await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);

            Assert.Equal("silent", _rig.Settings.Current.BatteryProfileId);
        }

        [Fact]
        public async Task A_manual_choice_on_usbc_becomes_the_usbc_profile()
        {
            _rig.Settings.TryUpdate(s => s.SourceDetectionCommand = "detect");
            _rig.Runner.Answer = command => Task.FromResult(command == "detect" ? FakeRunner.Ok("usbc") : FakeRunner.Ok());
            await _rig.Controller.StartAsync(applyProfile: false);

            await _rig.Controller.ApplyAsync("perf", ApplyReason.Manual);

            Assert.Equal("perf", _rig.Settings.Current.UsbCProfileId);
            Assert.Equal("perf", _rig.Settings.Current.AcProfileId);
            Assert.Equal("silent", _rig.Settings.Current.BatteryProfileId);
        }

        [Fact]
        public async Task A_command_line_choice_holds_only_until_the_source_changes()
        {
            await _rig.Controller.StartAsync(applyProfile: true);
            await _rig.Controller.ApplyAsync("silent", ApplyReason.CommandLine);
            await _rig.Controller.CheckSourceAsync(); // still AC
            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Assert.Equal("perf", _rig.Settings.Current.AcProfileId);

            _rig.Line.IsOnline = false;
            await _rig.Controller.CheckSourceAsync();
            _rig.Line.IsOnline = true;
            await _rig.Controller.CheckSourceAsync();

            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);
        }

        [Fact]
        public async Task A_manual_choice_before_the_source_is_known_links_nothing()
        {
            await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);

            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Assert.Equal("perf", _rig.Settings.Current.AcProfileId);
        }

        [Fact]
        public async Task A_manual_choice_while_detection_fails_links_nothing()
        {
            // The source only counts as AC: it may well be the USB-C charger.
            _rig.Settings.TryUpdate(s => s.SourceDetectionCommand = "detect");
            _rig.Runner.Answer = command => Task.FromResult(command == "detect" ? FakeRunner.Exit(1) : FakeRunner.Ok());
            await _rig.Controller.StartAsync(applyProfile: false);
            Assert.NotNull(_rig.Controller.SourceProblem);

            await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);

            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Assert.Equal("perf", _rig.Settings.Current.AcProfileId);
            Assert.Null(_rig.Settings.Current.UsbCProfileId);
        }

        [Fact]
        public async Task A_source_with_no_linked_profile_keeps_the_active_one_and_says_so()
        {
            _rig.Settings.TryUpdate(s => s.BatteryProfileId = null);
            await _rig.Controller.StartAsync(applyProfile: true);
            _rig.Runner.Ran.Clear();

            _rig.Line.IsOnline = false;
            await _rig.Controller.CheckSourceAsync();

            Assert.Empty(_rig.Runner.Ran);
            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);
            Assert.Equal(("Power source: Battery", "No profile is linked to it; Performance stays on."), Assert.Single(_rig.Notifier.Shown));
        }

        [Fact]
        public async Task Turning_notifications_off_silences_source_changes_but_not_failures()
        {
            _rig.Settings.TryUpdate(s => s.NotifyOnSourceChange = false);
            await _rig.Controller.StartAsync(applyProfile: true);
            _rig.Runner.Answer = _ => Task.FromResult(FakeRunner.Exit(1));

            _rig.Line.IsOnline = false;
            await _rig.Controller.CheckSourceAsync();

            Assert.Equal("Silent: a command failed", Assert.Single(_rig.Notifier.Shown).Title);
        }

        [Fact]
        public async Task A_usbc_charger_switches_to_the_usbc_profile()
        {
            _rig.Settings.TryUpdate(s => { s.SourceDetectionCommand = "detect"; s.UsbCProfileId = "silent"; });
            string charger = "ac";
            _rig.Runner.Answer = command => Task.FromResult(command == "detect" ? FakeRunner.Ok(charger) : FakeRunner.Ok());
            await _rig.Controller.StartAsync(applyProfile: true);
            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);

            charger = "usbc";
            await _rig.Controller.CheckSourceAsync();

            Assert.Equal(PowerSource.UsbC, _rig.Controller.Source);
            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
            Assert.Equal("Power source: USB-C", _rig.Notifier.Shown.Last().Title);
            Assert.Equal("usbc", _rig.Runner.Ran.Last().Environment!["PCPOWERCTL_POWER_SOURCE"]);
        }

        /// <summary>A UPS profile, and a detection command that prints what the returned action sets.</summary>
        private Action<string> WithUps()
        {
            string charger = "ac";
            _rig.Settings.TryUpdate(s =>
            {
                s.Profiles.Add(new PowerProfile { Id = "ups", Name = "On UPS", Steps = [new() { Command = "ups-1" }] });
                s.UpsKey = "ups/1";
                s.UpsProfileId = "ups";
                s.UsbCProfileId = "silent";
                s.SourceDetectionCommand = "detect";
            });
            _rig.Runner.Answer = command => Task.FromResult(command == "detect" ? FakeRunner.Ok(charger) : FakeRunner.Ok());
            return c => charger = c;
        }

        private string? Active => _rig.Settings.Current.ActiveProfileId;

        [Fact]
        public async Task On_the_ac_adapter_the_ups_losing_the_grid_switches_to_the_ups_profile_and_back()
        {
            WithUps();
            _rig.Ups.Set(grid: true);
            await _rig.Controller.StartAsync(applyProfile: true);
            Assert.Equal("perf", Active);

            _rig.Ups.Set(grid: false);
            Eventually.True(() => _rig.Runner.Commands.Contains("ups-1"), "the switch to the UPS profile");
            Assert.Equal(PowerSource.Ups, _rig.Controller.Source);
            Assert.Equal("ups", _rig.Runner.Ran.Last().Environment!["PCPOWERCTL_POWER_SOURCE"]);
            Assert.Equal(("Power source: UPS", "Switching to On UPS."), _rig.Notifier.Shown.Last());

            _rig.Ups.Set(grid: true);
            Eventually.True(() => Active == "perf", "the switch back to the AC profile");
            Assert.Equal(PowerSource.Ac, _rig.Controller.Source);
        }

        [Theory]
        [InlineData(false, "ac", PowerSource.Battery)]
        [InlineData(true, "usbc", PowerSource.UsbC)]
        public async Task On_battery_or_usbc_the_ups_is_ignored(bool online, string charger, PowerSource expected)
        {
            WithUps()(charger);
            _rig.Line.IsOnline = online;
            _rig.Ups.Set(grid: true);
            await _rig.Controller.StartAsync(applyProfile: true);
            Assert.Equal("silent", Active);
            _rig.Runner.Ran.Clear();

            foreach (bool grid in new[] { false, true, false })
            {
                _rig.Ups.Set(grid);
                await _rig.Controller.CheckSourceAsync();
            }
            Thread.Sleep(200); // the settled looks the UPS's changes asked for

            Assert.Equal(expected, _rig.Controller.Source);
            Assert.DoesNotContain(_rig.Runner.Commands, c => c != "detect");
            Assert.Empty(_rig.Notifier.Shown);
        }

        [Fact]
        public async Task The_grid_coming_back_while_unplugged_changes_nothing_until_the_ac_adapter_is_back()
        {
            WithUps();
            _rig.Ups.Set(grid: false);
            await _rig.Controller.StartAsync(applyProfile: true);
            Assert.Equal("ups", Active);

            _rig.Line.IsOnline = false;
            await _rig.Controller.CheckSourceAsync();
            Assert.Equal("silent", Active);
            _rig.Ups.Set(grid: true);
            await _rig.Controller.CheckSourceAsync();
            Assert.Equal("silent", Active);

            _rig.Line.IsOnline = true;
            await _rig.Controller.CheckSourceAsync();
            Assert.Equal("perf", Active);
        }

        [Fact]
        public async Task Plugging_the_ac_adapter_in_during_an_outage_goes_straight_to_the_ups_profile()
        {
            WithUps();
            _rig.Line.IsOnline = false;
            _rig.Ups.Set(grid: false);
            await _rig.Controller.StartAsync(applyProfile: true);

            _rig.Line.IsOnline = true;
            await _rig.Controller.CheckSourceAsync();

            Assert.Equal("ups", Active);
            Assert.DoesNotContain("perf-1", _rig.Runner.Commands);
        }

        [Fact]
        public async Task A_ups_that_stops_answering_changes_nothing()
        {
            WithUps();
            _rig.Ups.Set(grid: false);
            await _rig.Controller.StartAsync(applyProfile: true);

            _rig.Ups.Set(grid: false, answering: false);
            await _rig.Controller.CheckSourceAsync();

            Assert.Equal(PowerSource.Ups, _rig.Controller.Source);
            Assert.Empty(_rig.Notifier.Shown);
        }

        [Fact]
        public async Task A_manual_choice_on_the_ups_becomes_the_ups_profile()
        {
            WithUps();
            _rig.Ups.Set(grid: false);
            await _rig.Controller.StartAsync(applyProfile: false);

            await _rig.Controller.ApplyAsync("silent", ApplyReason.Manual);

            Assert.Equal("silent", _rig.Settings.Current.UpsProfileId);
            Assert.Equal("perf", _rig.Settings.Current.AcProfileId);
        }

        [Fact]
        public async Task A_charger_swap_while_on_the_ups_is_found_without_a_status_change()
        {
            Action<string> charger = WithUps();
            _rig.Ups.Set(grid: false);
            using PowerController controller = Rechecking();
            await controller.StartAsync(applyProfile: true);
            Assert.Equal(PowerSource.Ups, controller.Source);

            charger("usbc");

            Eventually.True(() => Active == "silent", "the switch to the USB-C profile");
            Assert.Equal(PowerSource.UsbC, controller.Source);
        }

        private PowerController Rechecking() =>
            new(_rig.Settings, _rig.Reader, _rig.Runner, _rig.Hub, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100));

        private int Detections() => _rig.Runner.Commands.Count(c => c == "detect");

        [Fact]
        public async Task A_charger_swap_on_line_power_is_found_without_a_status_change()
        {
            // A barrel adapter plugged in beside a USB-C monitor: still line power, so Windows says nothing.
            _rig.Settings.TryUpdate(s => { s.SourceDetectionCommand = "detect"; s.UsbCProfileId = "silent"; });
            string charger = "ac";
            _rig.Runner.Answer = command => Task.FromResult(command == "detect" ? FakeRunner.Ok(charger) : FakeRunner.Ok());
            using PowerController controller = Rechecking();
            await controller.StartAsync(applyProfile: true);
            Assert.Equal("perf", _rig.Settings.Current.ActiveProfileId);

            charger = "usbc";

            Eventually.True(() => _rig.Settings.Current.ActiveProfileId == "silent" && _rig.Runner.Commands.Contains("silent-1"), "the switch to Silent");
            Assert.Equal(PowerSource.UsbC, controller.Source);
            Assert.Equal("power-source", _rig.Runner.Ran.Last(r => r.Command == "silent-1").Environment!["PCPOWERCTL_REASON"]);
            Assert.Equal(("Power source: USB-C", "Switching to Silent."), Assert.Single(_rig.Notifier.Shown));

            charger = "ac";
            Eventually.True(() => _rig.Settings.Current.ActiveProfileId == "perf", "the switch back to Performance");
            Thread.Sleep(400);
            Assert.Equal(1, _rig.Runner.Commands.Count(c => c == "silent-1")); // each change acted on once
        }

        [Fact]
        public async Task Re_checks_find_nothing_new_and_do_nothing()
        {
            _rig.Settings.TryUpdate(s => s.SourceDetectionCommand = "detect");
            _rig.Runner.Answer = command => Task.FromResult(command == "detect" ? FakeRunner.Ok("ac") : FakeRunner.Ok());
            using PowerController controller = Rechecking();
            await controller.StartAsync(applyProfile: true);
            int states = 0;
            controller.StateChanged += () => Interlocked.Increment(ref states);

            Eventually.True(() => Detections() >= 4, "a few re-checks");

            Assert.Equal(["perf-1", "perf-2"], _rig.Runner.Commands.Where(c => c != "detect"));
            Assert.Empty(_rig.Notifier.Shown);
            Assert.Equal(0, Volatile.Read(ref states));
        }

        [Fact]
        public async Task Nothing_is_re_checked_without_a_detection_command()
        {
            using PowerController controller = Rechecking();
            await controller.StartAsync(applyProfile: false);

            Thread.Sleep(400);

            Assert.Empty(_rig.Runner.Ran);
        }

        [Fact]
        public async Task Nothing_is_re_checked_on_battery()
        {
            // Windows reports the next plug-in itself; the detection command only runs on line power anyway.
            _rig.Settings.TryUpdate(s => s.SourceDetectionCommand = "detect");
            _rig.Line.IsOnline = false;
            using PowerController controller = Rechecking();
            await controller.StartAsync(applyProfile: false);

            Thread.Sleep(400);

            Assert.Equal(0, Detections());
        }

        [Fact]
        public async Task A_re_check_and_a_status_change_at_once_apply_the_change_once()
        {
            _rig.Settings.TryUpdate(s => { s.SourceDetectionCommand = "detect"; s.UsbCProfileId = "silent"; });
            string charger = "ac";
            _rig.Runner.Answer = async command =>
            {
                if (command != "detect") return FakeRunner.Ok();
                await Task.Delay(30);
                return FakeRunner.Ok(charger);
            };
            await _rig.Controller.StartAsync(applyProfile: false);

            charger = "usbc";
            await Task.WhenAll(_rig.Controller.CheckSourceAsync(), _rig.Controller.CheckSourceAsync(), _rig.Controller.CheckSourceAsync());

            Assert.Equal(["silent-1"], _rig.Runner.Commands.Where(c => c != "detect"));
            Assert.Single(_rig.Notifier.Shown);
        }

        [Fact]
        public async Task A_failing_notifier_does_not_stop_the_switch()
        {
            var notifier = new ThrowingNotifier();
            using var controller = new PowerController(_rig.Settings, _rig.Reader, _rig.Runner, notifier);
            await controller.StartAsync(applyProfile: true);

            _rig.Line.IsOnline = false;
            await controller.CheckSourceAsync();

            Assert.Equal("silent", _rig.Settings.Current.ActiveProfileId);
        }

        private sealed class ThrowingNotifier : INotifier
        {
            public void Notify(string title, string text) => throw new InvalidOperationException("no tray");
        }
    }
}
