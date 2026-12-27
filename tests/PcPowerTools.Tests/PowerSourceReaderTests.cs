using System;
using System.Threading.Tasks;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    public sealed class PowerSourceReaderTests
    {
        private readonly FakePowerLine _line = new();
        private readonly FakeRunner _runner = new();
        private string _command = string.Empty;

        private PowerSourceReader Reader() => new(_line, _runner, () => _command);

        [Fact]
        public async Task Off_line_power_is_the_battery_and_runs_nothing()
        {
            _line.IsOnline = false;
            _command = "detect";

            PowerSourceReading reading = await Reader().ReadAsync();

            Assert.Equal(PowerSource.Battery, reading.Source);
            Assert.Null(reading.Problem);
            Assert.Empty(_runner.Ran);
        }

        [Fact]
        public async Task A_command_that_keeps_failing_says_so_every_time()
        {
            // Logged once (the controller looks every 30 s), but every reading still carries the problem.
            _command = "detect";
            _runner.Answer = _ => Task.FromResult(FakeRunner.Exit(1));
            PowerSourceReader reader = Reader();

            for (int i = 0; i < 3; i++)
                Assert.Equal("The detection command exited with code 1; counted as AC.", (await reader.ReadAsync()).Problem);

            _runner.Answer = _ => Task.FromResult(FakeRunner.Ok("usbc"));
            PowerSourceReading fixedReading = await reader.ReadAsync();
            Assert.Equal(PowerSource.UsbC, fixedReading.Source);
            Assert.Null(fixedReading.Problem);
        }

        [Fact]
        public async Task Without_a_detection_command_line_power_is_ac()
        {
            PowerSourceReading reading = await Reader().ReadAsync();

            Assert.Equal(PowerSource.Ac, reading.Source);
            Assert.Empty(_runner.Ran);
        }

        [Theory]
        [InlineData("usbc", PowerSource.UsbC)]
        [InlineData("\r\n  USB-C  \r\nmore", PowerSource.UsbC)]
        [InlineData("AC", PowerSource.Ac)]
        [InlineData("battery", PowerSource.Battery)]
        public async Task The_detection_command_says_which_charger(string output, PowerSource expected)
        {
            _command = "detect";
            _runner.Answer = _ => Task.FromResult(FakeRunner.Ok(output));

            PowerSourceReading reading = await Reader().ReadAsync();

            Assert.Equal(expected, reading.Source);
            Assert.Null(reading.Problem);
            Assert.Equal("detect", Assert.Single(_runner.Ran).Command);
        }

        [Fact]
        public async Task A_failing_detection_command_counts_as_ac_with_the_reason()
        {
            _command = "detect";
            _runner.Answer = _ => Task.FromResult(FakeRunner.Exit(1));

            PowerSourceReading reading = await Reader().ReadAsync();

            Assert.Equal(PowerSource.Ac, reading.Source);
            Assert.Contains("exited with code 1", reading.Problem, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Unknown_output_counts_as_ac_with_the_reason()
        {
            _command = "detect";
            _runner.Answer = _ => Task.FromResult(FakeRunner.Ok("barrel"));

            PowerSourceReading reading = await Reader().ReadAsync();

            Assert.Equal(PowerSource.Ac, reading.Source);
            Assert.Contains("'barrel'", reading.Problem, StringComparison.Ordinal);
        }
    }
}
