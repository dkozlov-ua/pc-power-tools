using System;
using System.IO;
using System.Runtime.CompilerServices;
using PcPowerCtl.Core;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

internal static class TestProcessBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        NormalizeWindir();
        RedirectAppDataAwayFromTheRealUser();
    }

    /// <summary>
    /// WPF's native theme loader reads WINDIR directly; some test runners expose only SystemRoot.
    /// </summary>
    private static void NormalizeWindir()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WINDIR")))
        {
            string? systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
            if (!string.IsNullOrWhiteSpace(systemRoot))
                Environment.SetEnvironmentVariable("WINDIR", systemRoot);
        }
    }

    /// <summary>
    /// Points every app-owned path at a throwaway folder for the whole test process, before any
    /// test runs (Gloam's lesson): a plain <c>new SettingsStore()</c> in a test would otherwise
    /// write the developer's real settings.json, and the log would grow in their real data folder.
    /// Tests that want a folder of their own use <see cref="PcPowerCtl.Tests.TempDataScope"/>.
    /// </summary>
    private static void RedirectAppDataAwayFromTheRealUser()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "PcPowerCtlTests",
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        AppPaths.UseDataDirectoryForCurrentProcess(root);
    }
}
