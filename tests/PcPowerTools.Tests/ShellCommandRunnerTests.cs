using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>Real cmd.exe processes: what a profile's commands go through.</summary>
    public sealed class ShellCommandRunnerTests : IDisposable
    {
        private readonly ShellCommandRunner _runner = new();
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PcPowerToolsRunner", Guid.NewGuid().ToString("N"));

        public ShellCommandRunnerTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [Fact]
        public async Task A_command_that_exits_0_succeeds_and_its_output_is_kept()
        {
            CommandResult result = await _runner.RunAsync("echo hello & echo oops 1>&2", TimeSpan.FromSeconds(10));

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("hello", result.Output, StringComparison.Ordinal);
            Assert.Contains("oops", result.Output, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_non_zero_exit_code_fails()
        {
            CommandResult result = await _runner.RunAsync("exit /b 7", TimeSpan.FromSeconds(10));

            Assert.False(result.Succeeded);
            Assert.Equal(7, result.ExitCode);
            Assert.Equal("exited with code 7", result.Describe());
        }

        [Fact]
        public async Task Quotes_and_redirects_work_as_typed()
        {
            string file = Path.Combine(_dir, "with space.txt");

            CommandResult result = await _runner.RunAsync($"echo \"quoted words\"> \"{file}\"", TimeSpan.FromSeconds(10));

            Assert.True(result.Succeeded, result.Output);
            Assert.Equal("\"quoted words\"", File.ReadAllText(file).Trim());
        }

        [Fact]
        public async Task The_environment_reaches_the_command()
        {
            CommandResult result = await _runner.RunAsync("echo %PCPOWERTOOLS_PROFILE_NAME%", TimeSpan.FromSeconds(10),
                new Dictionary<string, string> { ["PCPOWERTOOLS_PROFILE_NAME"] = "Silent" });

            Assert.Equal("Silent", result.Output.Trim());
        }

        [Fact]
        public async Task A_command_past_its_timeout_is_killed_with_what_it_started()
        {
            var clock = Stopwatch.StartNew();
            // cmd starts ping, which would run for a minute.
            CommandResult result = await _runner.RunAsync("ping -n 60 127.0.0.1 >nul", TimeSpan.FromSeconds(1));

            Assert.True(result.TimedOut);
            Assert.False(result.Succeeded);
            Assert.Null(result.ExitCode);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
            Assert.StartsWith("did not finish within", result.Describe(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_program_left_running_by_start_does_not_hold_the_command_up()
        {
            // `start` returns at once; the program it starts keeps cmd's output pipe open, which
            // must not make the step wait for it.
            var clock = Stopwatch.StartNew();
            CommandResult result = await _runner.RunAsync("start \"\" /b ping -n 20 127.0.0.1", TimeSpan.FromSeconds(30));

            Assert.True(result.Succeeded, result.Describe());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        }

        [Fact]
        public async Task A_command_that_asks_for_input_gets_none_and_does_not_hang()
        {
            CommandResult result = await _runner.RunAsync("pause", TimeSpan.FromSeconds(20));

            Assert.False(result.TimedOut);
        }

        [Fact]
        public async Task Long_output_is_cut()
        {
            CommandResult result = await _runner.RunAsync("for /l %i in (1,1,2000) do @echo line %i", TimeSpan.FromSeconds(30));

            Assert.True(result.Succeeded);
            Assert.True(result.Output.Length <= ShellCommandRunner.MaxOutputChars + 2);
            Assert.EndsWith("…", result.Output, StringComparison.Ordinal);
        }
    }
}
