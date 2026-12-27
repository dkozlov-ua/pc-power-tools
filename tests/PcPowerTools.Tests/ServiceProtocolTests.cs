using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>
    /// The service's pipe, both ends in this process, on a pipe of the test's own: the
    /// <c>--profile-set</c> channel, the window's requests, who may change what, and what the
    /// service sends by itself.
    /// </summary>
    public sealed class ServiceProtocolTests : IDisposable
    {
        private readonly string _pipe = "PcPowerToolsTests-" + Guid.NewGuid().ToString("N");
        private readonly Rig _rig = new();

        public void Dispose() => _rig.Dispose();

        private ServiceServer Serve(ClientRights? rights = null, string version = "v-test")
        {
            var server = new ServiceServer(_rig.Core, _pipe, version, rights);
            server.Start();
            return server;
        }

        private async Task<ServiceClient> ConnectAsync()
        {
            ServiceClient? client = await ServiceClient.ConnectAsync(_pipe, TimeSpan.FromSeconds(5), verifyServer: false);
            Assert.NotNull(client);
            client.Start();
            return client;
        }

        [Fact]
        public async Task The_name_reaches_the_service_and_its_answer_comes_back()
        {
            using ServiceServer server = Serve();
            _rig.Runner.Answer = _ => Task.FromResult(FakeRunner.Exit(1, "line 1\nline 2"));

            ApplyResult? result = await ProfileCommandChannel.SendAsync("  Silent ", TimeSpan.FromSeconds(5), _pipe, verifyServer: false);

            Assert.Equal(["silent-1"], _rig.Runner.Commands);
            Assert.Equal(ApplyOutcome.Failed, result?.Outcome);
            Assert.Equal("Silent: command 1 of 1 exited with code 1.", result?.Message);
            Assert.Equal(ProfileCommandChannel.ExitCommandFailed, ProfileCommandChannel.ExitCode(result?.Outcome));
        }

        [Fact]
        public async Task An_unknown_profile_is_said_so()
        {
            using ServiceServer server = Serve(ClientRights.Use);

            ApplyResult? result = await ProfileCommandChannel.SendAsync("Turbo", TimeSpan.FromSeconds(5), _pipe, verifyServer: false);

            Assert.Equal(ApplyOutcome.UnknownProfile, result?.Outcome);
            Assert.Equal(ProfileCommandChannel.ExitUnknownProfile, ProfileCommandChannel.ExitCode(result?.Outcome));
            Assert.Empty(_rig.Runner.Ran);
        }

        [Fact]
        public async Task A_source_switches_to_its_linked_profile_and_changes_no_link()
        {
            using ServiceServer server = Serve(ClientRights.Use);
            await _rig.Controller.StartAsync(applyProfile: false); // on AC, linked to Performance
            long revision = _rig.Settings.Revision;

            ApplyResult? result = await ProfileCommandChannel.SendForSourceAsync(PowerSource.Battery, TimeSpan.FromSeconds(5), _pipe, verifyServer: false);

            Assert.Equal(ApplyOutcome.Succeeded, result?.Outcome);
            Assert.Equal(["silent-1"], _rig.Runner.Commands);
            Assert.Equal("command-line", _rig.Runner.Ran.Single().Environment!["PCPOWERTOOLS_REASON"]);
            AppSettings settings = _rig.Settings.Current;
            Assert.Equal("silent", settings.ActiveProfileId);
            Assert.Equal(("perf", (string?)null, "silent"), (settings.AcProfileId, settings.UsbCProfileId, settings.BatteryProfileId));
            Assert.Equal(revision + 1, _rig.Settings.Revision); // the active profile, nothing else
        }

        [Fact]
        public async Task A_source_with_no_linked_profile_is_said_so()
        {
            using ServiceServer server = Serve(ClientRights.Use);
            _rig.Settings.TryUpdate(s => s.BatteryProfileId = null);

            ApplyResult? result = await ProfileCommandChannel.SendForSourceAsync(PowerSource.Battery, TimeSpan.FromSeconds(5), _pipe, verifyServer: false);

            Assert.Equal(ApplyOutcome.UnknownProfile, result?.Outcome);
            Assert.Equal("No profile is linked to Battery.", result?.Message);
            Assert.Equal(ProfileCommandChannel.ExitUnknownProfile, ProfileCommandChannel.ExitCode(result?.Outcome));
            Assert.Empty(_rig.Runner.Ran);
        }

        [Fact]
        public async Task Usbc_has_a_profile_only_with_a_detection_command()
        {
            using ServiceServer server = Serve(ClientRights.Use);
            _rig.Settings.TryUpdate(s => s.UsbCProfileId = "silent"); // left over from when there was a command

            ApplyResult? without = await ProfileCommandChannel.SendForSourceAsync(PowerSource.UsbC, TimeSpan.FromSeconds(5), _pipe, verifyServer: false);
            Assert.Equal(ApplyOutcome.UnknownProfile, without?.Outcome);
            Assert.Contains("detection command", without?.Message, StringComparison.Ordinal);
            Assert.Empty(_rig.Runner.Ran);

            _rig.Settings.TryUpdate(s => s.SourceDetectionCommand = "detect");
            ApplyResult? with = await ProfileCommandChannel.SendForSourceAsync(PowerSource.UsbC, TimeSpan.FromSeconds(5), _pipe, verifyServer: false);
            Assert.Equal(ApplyOutcome.Succeeded, with?.Outcome);
            Assert.Equal(["silent-1"], _rig.Runner.Commands);
        }

        [Fact]
        public async Task The_ups_has_a_profile_only_once_one_is_chosen()
        {
            using ServiceServer server = Serve(ClientRights.Use);
            _rig.Settings.TryUpdate(s => s.UpsProfileId = "silent");

            ApplyResult? without = await ProfileCommandChannel.SendForSourceAsync(PowerSource.Ups, TimeSpan.FromSeconds(5), _pipe, verifyServer: false);
            Assert.Equal(ApplyOutcome.UnknownProfile, without?.Outcome);
            Assert.Contains("no UPS is chosen", without?.Message, StringComparison.Ordinal);

            _rig.Settings.TryUpdate(s => s.UpsKey = "ups/1");
            ApplyResult? with = await ProfileCommandChannel.SendForSourceAsync(PowerSource.Ups, TimeSpan.FromSeconds(5), _pipe, verifyServer: false);
            Assert.Equal(ApplyOutcome.Succeeded, with?.Outcome);
            Assert.Equal(["silent-1"], _rig.Runner.Commands);
        }

        [Theory]
        [InlineData(ClientRights.Use, false)]
        [InlineData(ClientRights.Edit, true)]
        [InlineData(ClientRights.Admin, true)]
        public async Task The_sharing_code_takes_the_right_to_change_settings(ClientRights rights, bool allowed)
        {
            using ServiceServer server = Serve(rights);
            using ServiceClient client = await ConnectAsync();

            ServiceMessage? reply = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.SetUpsCodeType, UpsCode = FakeUpsSharer.Code }, TimeSpan.FromSeconds(5));

            Assert.Equal(allowed ? null : ElevationPolicy.NeedsAccount, reply?.Error);
            Assert.Equal(allowed ? [FakeUpsSharer.Code] : [], _rig.Ups.Codes);
        }

        [Fact]
        public async Task The_window_sees_the_ups_over_the_pipe_as_it_changes()
        {
            using ServiceServer server = Serve(ClientRights.Edit);
            using var window = new RemotePowerService(_pipe, verifyServer: false);
            window.Start();
            Eventually.True(() => window.IsConnected, "the connection");

            Assert.Null(await window.SetUpsCodeAsync("code"));
            Eventually.True(() => window.Ups.HasCode, "the code to count as saved");
            _rig.Ups.Set(grid: false);
            Eventually.True(() => window.Ups is { GridPresent: false, IsAnswering: true, Via: "DESK" }, "the lost grid");
            Assert.Equal([new UpsChoice("ups/1", "Desk UPS")], window.Ups.Found);

            _rig.Ups.Refusal = "no good";
            Assert.Equal("no good", await window.SetUpsCodeAsync("code"));
        }

        [Fact]
        public async Task A_source_request_without_a_source_is_refused()
        {
            using ServiceServer server = Serve();
            using ServiceClient client = await ConnectAsync();

            ServiceMessage? reply = await client.RequestAsync(new ServiceRequest { Type = ServiceRequest.ApplyBySourceType }, TimeSpan.FromSeconds(5));

            Assert.NotNull(reply?.Error);
            Assert.Null(reply?.Outcome);
            Assert.Empty(_rig.Runner.Ran);
        }

        [Theory]
        [InlineData("ac", PowerSource.Ac)]
        [InlineData(" AC ", PowerSource.Ac)]
        [InlineData("usbc", PowerSource.UsbC)]
        [InlineData("UPS", PowerSource.Ups)]
        [InlineData("USB-C", PowerSource.UsbC)]
        [InlineData("typec", PowerSource.UsbC)]
        [InlineData("Type-C", PowerSource.UsbC)]
        [InlineData("battery", PowerSource.Battery)]
        public void A_source_is_read_from_its_token_or_a_usbc_spelling(string text, PowerSource expected)
        {
            Assert.True(PowerSourceText.TryParse(text, out PowerSource source));
            Assert.Equal(expected, source);
        }

        [Theory]
        [InlineData("")]
        [InlineData("dc")]
        [InlineData("bat")]
        [InlineData(null)]
        public void Anything_else_is_not_a_source(string? text) => Assert.False(PowerSourceText.TryParse(text, out _));

        [Fact]
        public async Task The_answer_waits_for_the_profile_to_finish()
        {
            using ServiceServer server = Serve();
            var done = new TaskCompletionSource<CommandResult>();
            _rig.Runner.Answer = _ => done.Task;

            Task<ApplyResult?> sending = ProfileCommandChannel.SendAsync("Silent", TimeSpan.FromSeconds(5), _pipe, verifyServer: false);
            await Task.Delay(300);
            Assert.False(sending.IsCompleted);
            done.SetResult(FakeRunner.Ok());

            Assert.Equal(ApplyOutcome.Succeeded, (await sending)?.Outcome);
        }

        [Fact]
        public async Task Requests_are_served_while_a_profile_is_still_applying()
        {
            using ServiceServer server = Serve();
            var release = new TaskCompletionSource<CommandResult>();
            _rig.Runner.Answer = _ => release.Task;
            using ServiceClient client = await ConnectAsync();

            Task<ServiceMessage?> applying = client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.ApplyType, Profile = "perf" }, TimeSpan.FromSeconds(30));
            Eventually.True(() => _rig.Runner.Ran.Count == 1, "the first command to start");

            // The window keeps saving while a long profile runs, on the same connection.
            long revision = _rig.Settings.Revision;
            AppSettings renamed = SettingsStore.Clone(_rig.Settings.Current);
            renamed.Profiles[0].Name = "Quiet";
            ServiceMessage? saved = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.UpdateType, Settings = renamed, BaseRevision = revision }, TimeSpan.FromSeconds(5));
            Assert.Null(saved?.Error);
            Assert.Equal("Quiet", _rig.Settings.Current.Profiles[0].Name);
            Assert.False(applying.IsCompleted);

            release.SetResult(FakeRunner.Ok());
            Assert.Equal(ApplyOutcome.Succeeded, (await applying)?.Outcome);
        }

        [Fact]
        public async Task With_no_service_listening_it_gives_up()
        {
            var clock = Stopwatch.StartNew();

            ApplyResult? result = await ProfileCommandChannel.SendAsync("Silent", TimeSpan.FromSeconds(1), _pipe, verifyServer: false);

            Assert.Null(result);
            Assert.Equal(ProfileCommandChannel.ExitUnreachable, ProfileCommandChannel.ExitCode(result?.Outcome));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task It_stops_trying_when_told_to()
        {
            var clock = Stopwatch.StartNew();

            ServiceClient? client = await ServiceClient.ConnectAsync(_pipe, TimeSpan.FromSeconds(30), verifyServer: false, giveUp: () => true);

            Assert.Null(client);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task A_server_that_is_not_the_installed_service_is_not_trusted()
        {
            // The PcPowerTools service is not this test process, whatever is installed.
            using ServiceServer server = Serve();

            ServiceClient? client = await ServiceClient.ConnectAsync(_pipe, TimeSpan.FromSeconds(5), verifyServer: true);

            Assert.Null(client);
        }

        [Fact]
        public async Task A_second_server_cannot_take_over_the_pipe()
        {
            using ServiceServer first = Serve(version: "first");
            await Task.Delay(200);
            using ServiceServer second = Serve(version: "second");
            await Task.Delay(500);

            for (int i = 0; i < 3; i++)
            {
                using ServiceClient client = await ConnectAsync();
                ServiceMessage? hello = await client.RequestAsync(new ServiceRequest { Type = ServiceRequest.HelloType }, TimeSpan.FromSeconds(5));
                Assert.Equal("first", hello?.Version);
            }
        }

        [Fact]
        public async Task Hello_tells_a_client_the_rights_its_own_token_gives_it()
        {
            using ServiceServer server = Serve();
            using ServiceClient client = await ConnectAsync();

            ServiceMessage? hello = await client.RequestAsync(new ServiceRequest { Type = ServiceRequest.HelloType }, TimeSpan.FromSeconds(5));

            Assert.Equal(ClientIdentity.OfCurrentProcess(), hello?.Rights);
            Assert.Equal("v-test", hello?.Version);
        }

        [Fact]
        public async Task Without_administrator_rights_an_elevated_command_cannot_be_added()
        {
            using ServiceServer server = Serve(ClientRights.Edit);
            using ServiceClient client = await ConnectAsync();
            long revision = _rig.Settings.Revision;
            AppSettings proposed = SettingsStore.Clone(_rig.Settings.Current);
            proposed.Profiles[0].Steps.Add(new CommandStep { Command = "format c:", RunElevated = true });

            ServiceMessage? reply = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.UpdateType, Settings = proposed, BaseRevision = revision }, TimeSpan.FromSeconds(5));

            Assert.Equal(ElevationPolicy.NeedsAdministrator, reply?.Error);
            Assert.False(reply?.Conflict);
            Assert.Single(_rig.Settings.Current.Profiles[0].Steps);
            Assert.Equal(revision, _rig.Settings.Revision);
        }

        [Fact]
        public async Task Someone_without_an_administrator_account_can_switch_but_not_change()
        {
            using ServiceServer server = Serve(ClientRights.Use);
            using ServiceClient client = await ConnectAsync();
            AppSettings proposed = SettingsStore.Clone(_rig.Settings.Current);
            proposed.Profiles[0].Name = "Quiet";

            ServiceMessage? update = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.UpdateType, Settings = proposed, BaseRevision = _rig.Settings.Revision }, TimeSpan.FromSeconds(5));
            ServiceMessage? apply = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.ApplyType, Profile = "silent" }, TimeSpan.FromSeconds(5));

            Assert.Equal(ElevationPolicy.NeedsAccount, update?.Error);
            Assert.Equal("Silent", _rig.Settings.Current.Profiles[0].Name);
            Assert.Equal(ApplyOutcome.Succeeded, apply?.Outcome);
        }

        [Fact]
        public async Task An_update_built_on_old_settings_is_a_conflict_with_the_latest()
        {
            using ServiceServer server = Serve(ClientRights.Edit);
            using ServiceClient client = await ConnectAsync();
            long revision = _rig.Settings.Revision;
            AppSettings first = SettingsStore.Clone(_rig.Settings.Current);
            first.Profiles[0].Name = "Quiet";
            AppSettings second = SettingsStore.Clone(_rig.Settings.Current);
            second.Profiles[1].Name = "Turbo";

            ServiceMessage? saved = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.UpdateType, Settings = first, BaseRevision = revision }, TimeSpan.FromSeconds(5));
            ServiceMessage? stale = await client.RequestAsync(
                new ServiceRequest { Type = ServiceRequest.UpdateType, Settings = second, BaseRevision = revision }, TimeSpan.FromSeconds(5));

            Assert.Null(saved?.Error);
            Assert.True(stale?.Conflict);
            Assert.Equal("Quiet", stale?.State?.Settings.Profiles[0].Name);
            Assert.Equal("Performance", _rig.Settings.Current.Profiles[1].Name);
        }

        [Fact]
        public async Task A_subscriber_gets_the_state_and_the_notifications()
        {
            using ServiceServer server = Serve();
            using ServiceClient client = await ConnectAsync();
            var received = new ConcurrentQueue<ServiceMessage>();
            client.Received += received.Enqueue;
            ServiceMessage? subscribed = await client.RequestAsync(new ServiceRequest { Type = ServiceRequest.SubscribeType }, TimeSpan.FromSeconds(5));
            Assert.Equal(["Silent", "Performance"], subscribed?.State?.Settings.Profiles.Select(p => p.Name));
            Assert.Equal(_rig.DataRoot, subscribed?.State?.DataFolder);

            _rig.Runner.Answer = _ => Task.FromResult(FakeRunner.Exit(3));
            await _rig.Core.ApplyAsync("silent");

            Eventually.True(() => received.Any(m => m.Type == ServiceMessage.NotificationType && m.Title == "Silent: a command failed"),
                "the notification");
            Eventually.True(() => received.Any(m => m.Type == ServiceMessage.StateType && m.State?.Status.IsError == true &&
                                                     m.State.Settings.ActiveProfileId == "silent"), "the state");
        }

        [Fact]
        public async Task The_window_sees_and_changes_the_settings_through_the_service()
        {
            using ServiceServer server = Serve(ClientRights.Edit);
            using var service = new RemotePowerService(_pipe, verifyServer: false);
            int changes = 0;
            service.SettingsChanged += () => System.Threading.Interlocked.Increment(ref changes);
            service.Start();
            Eventually.True(() => service.Rights == ClientRights.Edit && service.Current.Profiles.Count == 2, "the connection");

            Assert.True(service.TryUpdate(s => s.Profiles[0].Name = "Quiet"));
            Assert.Equal("Quiet", service.Current.Profiles[0].Name);
            Assert.Equal("Quiet", _rig.Settings.Current.Profiles[0].Name);

            Assert.False(service.TryUpdate(s => s.Profiles[0].Steps[0].RunElevated = true));
            Assert.Equal(ElevationPolicy.NeedsAdministrator, service.Problem);
            Assert.False(_rig.Settings.Current.Profiles[0].Steps[0].RunElevated);

            // A change made elsewhere meanwhile is kept: the window's change is applied to it.
            _rig.Settings.TryUpdate(s => s.Profiles[1].Color = "#000000");
            Assert.True(service.TryUpdate(s => s.Profiles[1].Name = "Turbo"));
            Assert.Equal("#000000", _rig.Settings.Current.Profiles[1].Color);
            Assert.Equal("Turbo", _rig.Settings.Current.Profiles[1].Name);
            Assert.Null(service.Problem);

            ApplyResult applied = await service.ApplyAsync("silent");
            Assert.Equal(ApplyOutcome.Succeeded, applied.Outcome);
            Assert.True(changes > 0);
        }

        [Fact]
        public async Task The_window_says_when_the_service_is_not_running()
        {
            using var service = new RemotePowerService(_pipe, verifyServer: false);
            service.Start();

            Assert.Equal(ClientRights.Use, service.Rights);
            Assert.False(service.TryUpdate(s => s.NotifyOnSourceChange = false));
            ApplyResult applied = await service.ApplyAsync("silent");
            Assert.Equal(ApplyOutcome.Failed, applied.Outcome);

            using ServiceServer server = Serve(ClientRights.Admin);
            Eventually.True(() => service.Rights == ClientRights.Admin, "the service to be found once it runs", 10000);
            Assert.Null(service.Problem);
        }

        [Fact]
        public void Messages_carry_enums_by_name()
        {
            string line = ServiceProtocol.Serialize(new ServiceMessage { Type = ServiceMessage.ReplyType, Id = 4, Outcome = ApplyOutcome.Superseded });

            Assert.Contains("\"Superseded\"", line, StringComparison.Ordinal);
            Assert.Equal(ApplyOutcome.Superseded, ServiceProtocol.Deserialize<ServiceMessage>(line)?.Outcome);
            Assert.DoesNotContain('\n', ServiceProtocol.Serialize(new ServiceState()));
        }
    }
}
