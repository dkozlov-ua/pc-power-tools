using System;
using System.IO;
using PcPowerTools.Core;
using PcPowerTools.Services;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>
    /// installer\PcPowerTools.iss names things the app defines - the mutexes it waits on, the
    /// service it registers, the switch the update passes it, the Start with Windows value it
    /// removes - in Inno Setup's Pascal, where nothing checks them against the C#. These pin the
    /// two together, so a rename on one side cannot silently break an update or an uninstall.
    /// </summary>
    public sealed class InstallerScriptTests
    {
        private static readonly string Script =
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PcPowerTools.iss"));

        [Fact]
        public void WaitsOnTheAppsSingleInstanceMutexes()
        {
            Assert.Contains($"InstanceMutex = '{Program.SingleInstanceMutexName}';", Script);
            Assert.Contains($"AdminMutex = '{Program.AdminMutexName}';", Script);
        }

        [Fact]
        public void RegistersTheServiceAndWaitsForItsProcess()
        {
            Assert.Contains($"ServiceName = '{ServiceProtocol.ServiceName}';", Script);
            Assert.Contains($"ServiceMutex = '{ServiceProtocol.ProcessMutexName}';", Script);
            Assert.Contains("ServiceExe = 'PcPowerTools.Service.exe';", Script);
        }

        [Fact]
        public void AsksToUninstallPcPowerCtlWhoseSettingsTheServiceTakesOver()
        {
            // PC Power Ctl's service and data folder had the same name.
            Assert.Contains($"OldServiceName = '{PcPowerCtlImport.OldDataFolderName}';", Script);
            Assert.NotEqual(PcPowerCtlImport.OldDataFolderName, ServiceProtocol.ServiceName);
        }

        [Fact]
        public void OpensOnlyTheListenersPortForOnlyTheServiceFromOnlyTheLocalNetwork()
        {
            Assert.Contains($"UpsPort = '{MulticastUpsDiscovery.Port}';", Script);
            Assert.Contains("dir=in action=allow protocol=UDP localport=' + UpsPort + ' remoteip=localsubnet'", Script);
            Assert.Contains(@"' program=""' + ExpandConstant('{app}\') + ServiceExe + '""'", Script);
            Assert.Contains("    RemoveFirewallRule;\n  end;", Script.ReplaceLineEndings("\n")); // the uninstall takes it away
        }

        [Fact]
        public void RelaunchesTheWindowAsTheUserNotElevated()
        {
            foreach (string line in Script.Split('\n'))
            {
                if (line.StartsWith("Filename: \"{app}\\PcPowerTools.exe\"", StringComparison.Ordinal))
                    Assert.Contains("runasoriginaluser", line, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void ReadsTheRelaunchSwitchTheUpdatePasses()
        {
            // "/relaunch=1" is Inno Setup's {param:relaunch}.
            string name = UpdateService.RelaunchSwitch.TrimStart('/').Split('=')[0];
            Assert.Equal("/relaunch=1", UpdateService.RelaunchSwitch);
            Assert.Contains($"{{param:{name}|0}}') = '1'", Script);
        }

        [Fact]
        public void RemovesTheStartWithWindowsValueTheAppWrites()
        {
            Assert.Contains($"RunKey = '{StartupManager.RegistryPath}';", Script);
            Assert.Contains($"RunValue = '{StartupManager.AppName}';", Script);
        }

        [Fact]
        public void InstallsForTheMachineIntoTheFixedFolder()
        {
            // Program Files, where only administrators can change what the service runs. The Run
            // value and the Start menu shortcut point into this folder, and every update must
            // land in the same one.
            Assert.Contains("PrivilegesRequired=admin", Script);
            Assert.Contains(@"DefaultDirName={autopf}\PcPowerTools", Script);
            Assert.Contains("DisableDirPage=yes", Script);
        }

        [Fact]
        public void NamesTheSetupTheUpdateLooksFor()
        {
            Assert.Equal("PcPowerTools-1.2.3-setup.exe", UpdateService.PackageFileName(new Version(1, 2, 3)));
            Assert.Contains("OutputBaseFilename=PcPowerTools-{#Version}-setup", Script);
        }

        [Fact]
        public void IsAscii()
        {
            // ISCC reads a BOM-less script in the ANSI codepage.
            Assert.DoesNotContain(Script, c => c > 127);
        }
    }
}
