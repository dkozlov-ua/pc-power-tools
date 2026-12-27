using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>The listener against devices that share a UPS as UPS Tools does (<see cref="FakeUpsSharer"/>).</summary>
    public sealed class UpsListenerTests : IDisposable
    {
        private static readonly UpsListener.Timings Fast = new(TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(600),
            TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));

        private readonly TempDataScope _data = new();
        private readonly SettingsStore _settings;
        private readonly List<FakeUpsDiscovery> _discoveries = [];
        private readonly UpsListener _listener;
        private readonly FakeUpsSharer _desk = new();
        private Timer? _announcing;
        private int _gridChanges;

        public UpsListenerTests()
        {
            _settings = new SettingsStore(_data.SettingsFile);
            _listener = Listener();
            _listener.GridChanged += () => Interlocked.Increment(ref _gridChanges);
        }

        private string CodeFile => Path.Combine(_data.Root, "ups-code.dat");

        private UpsListener Listener() => new(_settings, CodeFile, () =>
        {
            var discovery = new FakeUpsDiscovery();
            lock (_discoveries) _discoveries.Add(discovery);
            return discovery;
        }, Fast);

        public void Dispose()
        {
            _announcing?.Dispose();
            _listener.Dispose();
            _desk.Dispose();
            _data.Dispose();
        }

        private void Say(byte[] datagram)
        {
            FakeUpsDiscovery? current;
            lock (_discoveries) current = _discoveries.LastOrDefault();
            current?.Say(datagram);
        }

        /// <summary>Has <paramref name="sharer"/> announce itself over and over, as UPS Tools does.</summary>
        private void KeepAnnouncing(FakeUpsSharer sharer)
        {
            _announcing?.Dispose();
            _announcing = new Timer(_ => Say(sharer.Announce()), null, 0, 50);
        }

        private void Follow()
        {
            _settings.TryUpdate(s => { s.UpsKey = FakeUpsSharer.Ups; s.UpsTitle = "Desk UPS"; });
            _listener.Start();
            Assert.Null(_listener.SetCode(FakeUpsSharer.Code));
            KeepAnnouncing(_desk);
        }

        [Fact]
        public void Without_a_code_nothing_is_opened()
        {
            _listener.Start();
            Thread.Sleep(150);
            Assert.Empty(_discoveries);
            Assert.False(_listener.State.HasCode);
            Assert.Null(_listener.State.Problem);
        }

        [Fact]
        public void Finds_the_upses_to_choose_from_and_reads_none_until_one_is_chosen()
        {
            _listener.Start();
            _listener.SetCode(FakeUpsSharer.Code);
            KeepAnnouncing(_desk);

            Eventually.True(() => _listener.State.Found.SequenceEqual([new UpsChoice(FakeUpsSharer.Ups, "Desk UPS")]), "the UPS to be found");
            Thread.Sleep(150);
            Assert.Equal(0, _desk.Connections);
            Assert.Null(_listener.State.GridPresent);
        }

        [Fact]
        public void Follows_the_grid_of_the_chosen_ups()
        {
            Follow();
            _desk.Grid(true);
            Eventually.True(() => _listener.State is { IsAnswering: true, GridPresent: true, Via: "DESK", Problem: null }, "the first reading");
            Assert.False(_listener.IsGridLost);
            Assert.Equal(0, _gridChanges); // nothing was known before, which counts as on the grid

            _desk.Grid(false);
            Eventually.True(() => _listener.IsGridLost && _gridChanges == 1, "the grid to be lost");
            _desk.Grid(true);
            Eventually.True(() => !_listener.IsGridLost && _gridChanges == 2, "the grid to be back");
            Assert.Equal(1, _desk.Connections);
        }

        [Fact]
        public void A_failed_read_keeps_the_last_known_grid_state()
        {
            Follow();
            _desk.Grid(false);
            Eventually.True(() => _listener.IsGridLost, "the grid to be lost");

            _desk.FailToRead();

            Eventually.True(() => !_listener.State.IsAnswering, "the failure to show");
            Assert.True(_listener.IsGridLost);
            Assert.Contains("DESK", _listener.State.Problem, StringComparison.Ordinal);
            Assert.Equal(1, _gridChanges);
        }

        [Fact]
        public void A_reading_that_does_not_say_keeps_the_last_known_grid_state()
        {
            Follow();
            _desk.Grid(false);
            Eventually.True(() => _listener.IsGridLost, "the grid to be lost");

            _desk.Grid(null);

            Eventually.True(() => !_listener.State.IsAnswering, "the reading to count as none");
            Assert.True(_listener.IsGridLost);
        }

        [Fact]
        public void A_device_that_goes_quiet_leaves_the_last_known_state_and_is_read_again_once_back()
        {
            Follow();
            _desk.Grid(false);
            Eventually.True(() => _listener.IsGridLost, "the grid to be lost");

            _announcing!.Dispose();
            _announcing = null;
            Eventually.True(() => _listener.State is { IsAnswering: false, Problem: not null, Found.Count: 0 }, "the device to be missed");
            Assert.True(_listener.IsGridLost);

            _desk.Grid(true);
            KeepAnnouncing(_desk);
            Eventually.True(() => _listener.State is { IsAnswering: true, GridPresent: true }, "the readings to go on");
        }

        [Fact]
        public void A_dropped_link_is_made_again()
        {
            Follow();
            _desk.Grid(true);
            Eventually.True(() => _listener.State.IsAnswering, "the first reading");

            _desk.DropLinks();
            _desk.Grid(false);

            Eventually.True(() => _listener.IsGridLost, "the next reading, over a new link");
            Assert.True(_desk.Connections >= 2);
        }

        [Fact]
        public void When_another_device_takes_the_ups_over_it_is_read_through_that_one()
        {
            using var phone = new FakeUpsSharer("instance-2", "PHONE");
            Follow();
            _desk.Grid(true);
            Eventually.True(() => _listener.State.Via == "DESK" && _listener.State.IsAnswering, "the first reading");

            phone.Grid(false);
            KeepAnnouncing(phone);
            Say(_desk.Announce(bye: true));

            Eventually.True(() => _listener.State is { Via: "PHONE", GridPresent: false, IsAnswering: true }, "the reading through the phone");
        }

        [Fact]
        public void A_device_that_only_watches_the_ups_is_not_asked()
        {
            _settings.TryUpdate(s => s.UpsKey = FakeUpsSharer.Ups);
            _listener.Start();
            _listener.SetCode(FakeUpsSharer.Code);
            _announcing = new Timer(_ => Say(_desk.Announce(UpsRole.Watching)), null, 0, 50);

            Eventually.True(() => _listener.State.Problem?.Contains("connected to this UPS", StringComparison.Ordinal) == true, "the problem");
            Assert.Equal(0, _desk.Connections);
        }

        [Fact]
        public void Choosing_another_ups_or_none_forgets_what_the_last_one_said()
        {
            Follow();
            _desk.Grid(false);
            Eventually.True(() => _listener.IsGridLost, "the grid to be lost");

            _settings.TryUpdate(s => s.UpsKey = "other/1");
            Assert.False(_listener.IsGridLost);
            Assert.Null(_listener.State.GridPresent);
            Assert.Equal(2, _gridChanges);

            _settings.TryUpdate(s => s.UpsKey = null);
            Assert.False(_listener.IsGridLost);
        }

        [Fact]
        public void Forgetting_the_code_stops_listening()
        {
            Follow();
            _desk.Grid(false);
            Eventually.True(() => _listener.IsGridLost, "the grid to be lost");

            Assert.Null(_listener.SetCode("  "));

            Assert.False(_listener.IsGridLost);
            Assert.False(_listener.State.HasCode);
            Assert.Empty(_listener.State.Found);
            Assert.False(File.Exists(CodeFile));
            Assert.All(_discoveries, d => Assert.True(d.Disposed));
        }

        [Fact]
        public void A_bad_code_is_refused_and_the_saved_one_stays()
        {
            _listener.Start();
            _listener.SetCode(FakeUpsSharer.Code);

            Assert.Equal(UpsCodes.NotACode, _listener.SetCode("nope"));

            Assert.True(_listener.State.HasCode);
            using UpsListener again = Listener();
            Assert.True(again.State.HasCode); // kept for the next start
        }

        [Fact]
        public void Another_code_on_the_network_is_named_as_the_problem()
        {
            _listener.Start();
            _listener.SetCode("0000-0000-0000-0000");
            KeepAnnouncing(_desk);

            Eventually.True(() => _listener.State.Problem?.Contains("another sharing code", StringComparison.Ordinal) == true, "the problem");
            Assert.Empty(_listener.State.Found);
        }

        [Fact]
        public void Silence_is_said_and_the_socket_is_opened_anew()
        {
            _listener.Start();
            _listener.SetCode(FakeUpsSharer.Code);
            Assert.Null(_listener.State.Problem); // too soon to say

            Eventually.True(() => _listener.State.Problem?.Contains("not heard", StringComparison.Ordinal) == true, "the problem");
            Eventually.True(() => { lock (_discoveries) return _discoveries.Count >= 2; }, "a second socket");
            lock (_discoveries) Assert.True(_discoveries[0].Disposed);
        }
    }
}
