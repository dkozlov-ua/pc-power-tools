using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>
    /// What an elevated command may use and run with: the permission check, how a command line
    /// is read for the files it uses, the clean environment, and the runner that refuses what
    /// fails the check.
    /// </summary>
    public sealed class ElevatedCommandTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PcPowerToolsElevated", Guid.NewGuid().ToString("N"));
        private static readonly string System32 = System.Environment.SystemDirectory;

        public ElevatedCommandTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static bool IsElevated => ClientIdentity.OfCurrentProcess() == ClientRights.Admin &&
                                          new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        private static Dictionary<string, string> Environment(params (string Name, string Value)[] values)
        {
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = System32 + ";" + Path.Combine(System32, "WindowsPowerShell", "v1.0"),
                ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            };
            foreach (var (name, value) in values) environment[name] = value;
            return environment;
        }

        // --- ProtectedPaths ---

        [Fact]
        public void Windows_own_programs_and_folders_are_protected()
        {
            Assert.Null(ProtectedPaths.Check(Path.Combine(System32, "cmd.exe")));
            Assert.Null(ProtectedPaths.CheckFolder(System32));
            // A file that is not there yet, in a folder only administrators can add to.
            Assert.Null(ProtectedPaths.Check(Path.Combine(System32, "no-such-file-" + Guid.NewGuid().ToString("N") + ".exe")));
        }

        [Fact]
        public void A_file_in_the_users_own_folders_is_not()
        {
            string file = Path.Combine(_dir, "tool.exe");
            File.WriteAllText(file, "x");

            Assert.NotNull(ProtectedPaths.Check(file));
            Assert.NotNull(ProtectedPaths.Check(Path.Combine(_dir, "not-yet.exe")));
            Assert.NotNull(ProtectedPaths.CheckFolder(_dir));
        }

        [Fact]
        public void A_network_path_is_not()
        {
            Assert.Contains("network", ProtectedPaths.Check(@"\\server\share\tool.exe"), StringComparison.Ordinal);
        }

        [Fact]
        public void A_protected_folder_fails_once_users_may_write_to_it_or_it_links_out()
        {
            // Making a folder only administrators can change takes administrator rights, and it
            // must be somewhere the user cannot rename (not their own Temp): beside the service's own.
            if (!IsElevated) return;
            string parent = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
                "PcPowerToolsTests-" + Guid.NewGuid().ToString("N"));
            DataFolderGuard.Prepare(parent);
            try
            {
                ProtectedFolderFails(Path.Combine(parent, "protected"), parent);
            }
            finally
            {
                Directory.Delete(parent, recursive: true);
            }
        }

        private void ProtectedFolderFails(string root, string parent)
        {
            DataFolderGuard.Prepare(root);
            string script = Path.Combine(root, DataFolderGuard.ScriptsFolderName, "silent.ps1");
            File.WriteAllText(script, "x");
            // Written by an elevated process, it may be the user's: the next start hands it to Administrators.
            if (DataFolderGuard.Problem(root) is { } owned)
            {
                Assert.Contains("owned by", owned, StringComparison.Ordinal);
                DataFolderGuard.Prepare(root);
                Assert.Empty(Directory.GetDirectories(parent, "protected.untrusted-*"));
            }
            Assert.Null(DataFolderGuard.Problem(root));
            Assert.Null(ProtectedPaths.Check(script));

            // A link inside it to the user's folder: the final path is checked too.
            string link = Path.Combine(root, DataFolderGuard.ScriptsFolderName, "out");
            Directory.CreateSymbolicLink(link, _dir);
            File.WriteAllText(Path.Combine(_dir, "tool.exe"), "x");
            Assert.NotNull(ProtectedPaths.Check(Path.Combine(link, "tool.exe")));
            Assert.NotNull(DataFolderGuard.Problem(root));
            Directory.Delete(link);

            var security = new FileInfo(script).GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify, AccessControlType.Allow));
            new FileInfo(script).SetAccessControl(security);
            Assert.Contains("can change", ProtectedPaths.Check(script), StringComparison.Ordinal);
            Assert.NotNull(DataFolderGuard.Problem(root));

            // An unsafe folder is moved aside, untouched, and a new one made.
            DataFolderGuard.Prepare(root);
            Assert.Null(DataFolderGuard.Problem(root));
            Assert.False(File.Exists(script));
            Assert.Single(Directory.GetDirectories(parent, "protected.untrusted-*"));
        }

        [Fact]
        public void A_folder_the_user_made_and_then_locked_is_still_theirs()
        {
            // Users may create folders in ProgramData (and C:\): a stale PATH entry there, filled
            // and then locked down by its owner, must not pass. Removing it afterwards takes
            // administrator rights.
            if (!IsElevated) return;
            string folder = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
                "PcPowerToolsTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var security = new DirectorySecurity();
                security.SetOwner(WindowsIdentity.GetCurrent().User!);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                foreach (WellKnownSidType admin in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                {
                    security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(admin, null), FileSystemRights.FullControl, all,
                        PropagationFlags.None, AccessControlType.Allow));
                }
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-3-4"), FileSystemRights.ReadAndExecute, all,
                    PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(folder).SetAccessControl(security);

                Assert.Contains("is owned by", ProtectedPaths.CheckFolder(folder), StringComparison.Ordinal);
                Assert.Contains("is owned by",
                    CommandContexts.IsCmdSafe(folder) ? ProtectedPaths.Check(Path.Combine(folder, "tool.exe")) : "is owned by", StringComparison.Ordinal);
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }

        // --- What a command line uses ---

        [Fact]
        public void Every_absolute_path_on_the_line_is_used()
        {
            IReadOnlyList<string> paths = ElevatedCommandCheck.UsedPaths(
                "\"C:\\Program Files\\Fan\\fan.exe\" -c \"C:\\Users\\me\\Quiet.json\" /LOG=C:\\Logs\\fan.log " +
                "& powershell -NoProfile -Command \"& 'C:\\a b\\c.ps1' -x\"",
                Environment(), System32);

            Assert.Contains(@"C:\Program Files\Fan\fan.exe", paths);
            Assert.Contains(@"C:\Users\me\Quiet.json", paths);
            Assert.Contains(@"C:\Logs\fan.log", paths);
            Assert.Contains(@"C:\a b\c.ps1", paths);
        }

        [Fact]
        public void The_program_is_found_as_cmd_would_find_it()
        {
            string tool = Path.Combine(_dir, "ryzenadj.exe");
            File.WriteAllText(tool, "x");
            Dictionary<string, string> environment = Environment();
            environment["PATH"] = System32 + ";" + _dir;

            Assert.Contains(tool, ElevatedCommandCheck.UsedPaths("ryzenadj --stapm-limit=25000", environment, System32), StringComparer.OrdinalIgnoreCase);
            Assert.Contains(tool, ElevatedCommandCheck.UsedPaths("start \"\" /b ryzenadj --fast", environment, System32), StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.Combine(System32, "powercfg.exe"),
                ElevatedCommandCheck.UsedPaths("powercfg /setactive SCHEME_MAX", environment, System32), StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void Variables_relative_files_and_redirects_count_but_urls_and_devices_do_not()
        {
            Dictionary<string, string> environment = Environment((CommandContexts.ScriptsVariable, _dir));
            File.WriteAllText(Path.Combine(_dir, "silent.ps1"), "x");

            IReadOnlyList<string> paths = ElevatedCommandCheck.UsedPaths(
                "powershell -NoProfile -File \"%PCPOWERTOOLS_SCRIPTS%\\fan.ps1\" && powershell -NoProfile -File silent.ps1 " +
                "> C:\\Out\\log.txt 2>&1 & curl https://example.com/x >nul",
                environment, _dir);

            Assert.Contains(Path.Combine(_dir, "fan.ps1"), paths);
            Assert.Contains(Path.Combine(_dir, "silent.ps1"), paths);
            Assert.Contains(@"C:\Out\log.txt", paths);
            Assert.DoesNotContain(paths, p => p.Contains("example.com", StringComparison.Ordinal) || p.EndsWith("nul", StringComparison.Ordinal));
            Assert.DoesNotContain(paths, p => p.EndsWith("\\1", StringComparison.Ordinal));
        }

        [Fact]
        public void Each_used_path_is_checked_and_every_problem_reported()
        {
            var checkedPaths = new List<string>();
            IReadOnlyList<string> problems = ElevatedCommandCheck.Problems("\"C:\\Tools\\a.exe\" \"C:\\Tools\\b.json\"", Environment(), System32,
                path =>
                {
                    checkedPaths.Add(path);
                    return path.EndsWith(".json", StringComparison.Ordinal) ? $"{path} is yours" : null;
                });

            Assert.Equal([@"C:\Tools\a.exe", @"C:\Tools\b.json"], checkedPaths);
            Assert.Equal([@"C:\Tools\b.json is yours"], problems);
        }

        [Fact]
        public void PowerShell_is_judged_by_the_files_it_names_like_any_program()
        {
            // Elevated commands run as SYSTEM, whose PowerShell profile and modules only
            // administrators can change: -NoProfile is not required.
            Assert.Empty(ElevatedCommandCheck.Problems("powershell -Command Get-Date", Environment(), System32, _ => null));
        }

        // --- The environment ---

        [Fact]
        public void An_elevated_command_gets_the_systems_environment_with_a_safe_path_and_temp()
        {
            var system = new Dictionary<string, string>
            {
                ["PATH"] = $"{System32};C:\\Python39\\Scripts;relative",
                ["SystemRoot"] = @"C:\Windows",
                ["USERPROFILE"] = @"C:\Windows\system32\config\systemprofile",
            };

            Dictionary<string, string> environment = CommandContexts.ElevatedEnvironment(system,
                @"C:\ProgramData\PcPowerTools\temp", @"C:\ProgramData\PcPowerTools\scripts",
                folder => folder.StartsWith(@"C:\Python", StringComparison.Ordinal) ? "a user made it" : null);

            Assert.Equal(System32, environment["PATH"]);
            Assert.Equal(@"C:\Windows", environment["SystemRoot"]);
            Assert.Equal(@"C:\Windows\system32\config\systemprofile", environment["USERPROFILE"]);
            Assert.Equal(@"C:\ProgramData\PcPowerTools\temp", environment["TEMP"]);
            Assert.Equal(@"C:\ProgramData\PcPowerTools\temp", environment["TMP"]);
            Assert.Equal(@"C:\ProgramData\PcPowerTools\scripts", environment[CommandContexts.ScriptsVariable]);
        }

        [Fact]
        public void The_machines_environment_holds_none_of_this_processs_variables()
        {
            string name = "PCPOWERTOOLS_TEST_" + Guid.NewGuid().ToString("N");
            System.Environment.SetEnvironmentVariable(name, "set by the user");
            try
            {
                Dictionary<string, string> machine = CommandContexts.SystemEnvironment();

                Assert.False(machine.ContainsKey(name));
                Assert.True(machine.ContainsKey("SystemRoot"));
                Assert.True(machine.ContainsKey("PATH"));
            }
            finally
            {
                System.Environment.SetEnvironmentVariable(name, null);
            }
        }

        [Fact]
        public void An_environment_block_ends_each_entry_and_the_list_with_a_nul()
        {
            Assert.Equal("A=1\0b=2\0\0", CommandContexts.ToBlock(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1" }));
        }

        // --- The runner ---

        [Fact]
        public async Task An_elevated_command_runs_in_its_own_context_without_the_users_variables()
        {
            string temp = Path.Combine(_dir, "temp");
            string name = "PCPOWERTOOLS_TEST_" + Guid.NewGuid().ToString("N");
            System.Environment.SetEnvironmentVariable(name, "yours");
            try
            {
                var runner = new ShellCommandRunner(CommandContexts.ForThisProcess(_dir, temp));

                // set prints variables without naming a path on the line (a path of the user's would be refused).
                CommandResult elevatedTemp = await runner.RunAsync("set TEMP", TimeSpan.FromSeconds(10), elevated: true);
                CommandResult elevatedOwn = await runner.RunAsync($"set {name}", TimeSpan.FromSeconds(10), elevated: true);
                CommandResult normal = await runner.RunAsync($"echo [%{name}%] [%{CommandContexts.ScriptsVariable}%]", TimeSpan.FromSeconds(10));

                Assert.True(elevatedTemp.Succeeded, elevatedTemp.Describe() + elevatedTemp.Output);
                Assert.StartsWith($"TEMP={temp}", elevatedTemp.Output, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(1, elevatedOwn.ExitCode); // not defined
                Assert.Equal($"[yours] [{_dir}]", normal.Output);
            }
            finally
            {
                System.Environment.SetEnvironmentVariable(name, null);
            }
        }

        [Fact]
        public async Task An_elevated_command_that_uses_a_users_file_is_not_run()
        {
            string file = Path.Combine(_dir, "ran.txt");
            Func<bool, CommandContext> contexts = CommandContexts.ForThisProcess(_dir, Path.Combine(_dir, "temp"));
            var runner = new ShellCommandRunner(contexts);

            CommandResult result = await runner.RunAsync($"echo ran> \"{file}\"", TimeSpan.FromSeconds(10), elevated: true);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.Refusal);
            Assert.StartsWith("was not run as administrator: ", result.Describe(), StringComparison.Ordinal);
            Assert.False(File.Exists(file));
        }

        [Fact]
        public async Task An_elevated_command_needs_a_context_to_run_in()
        {
            CommandResult result = await new ShellCommandRunner().RunAsync("ver", TimeSpan.FromSeconds(10), elevated: true);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.StartError);
        }
    }
}
