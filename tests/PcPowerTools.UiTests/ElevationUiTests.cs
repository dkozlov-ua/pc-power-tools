using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using PcPowerTools.UiTests.Support;

namespace PcPowerTools.UiTests;

/// <summary>
/// Commands that run as administrator, end to end: who may change them, what the service
/// refuses to run, the clean context they run in, the stored scripts and the administrator
/// window. (The console-mode service runs them as the test's own user; only the installed
/// service runs them as SYSTEM.)
/// </summary>
public sealed class ElevationUiTests : IDisposable
{
    private readonly AppUnderTest _app = new();

    public void Dispose() => _app.Dispose();

    /// <summary>Performance's second command, made to run as administrator.</summary>
    private void SeedElevated(string command) =>
        _app.SeedProfiles(s =>
        {
            var steps = s["Profiles"]![1]!["Steps"]!.AsArray();
            steps[1] = new JsonObject { ["Command"] = command, ["TimeoutSeconds"] = 20, ["RunElevated"] = true };
        });

    [Fact]
    public void Without_administrator_rights_the_window_shows_elevated_commands_locked()
    {
        SeedElevated("ver");
        _app.StartService("edit");
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);
        settings.ById("EditedProfile").Choose("Performance");

        Assert.False(settings.ById("StepCommand_1").IsReadOnly());
        Assert.True(settings.ById("StepCommand_2").IsReadOnly());
        Assert.True(settings.ById("StepTimeout_2").IsReadOnly());
        Assert.True(settings.ById("StepElevated_2").IsChecked());
        Assert.False(settings.ById("StepElevated_2").Current.IsEnabled);
        Assert.False(settings.ById("StepElevated_1").Current.IsEnabled);
        Assert.False(settings.ById("StepRemove_2").Current.IsEnabled);
        settings.ById("EditAsAdministrator");

        // What it may change, it changes.
        settings.ById("StepCommand_1").SetText(_app.Record("perf-b"));
        Ui.Until(() => _app.Settings()["Profiles"]![1]!["Steps"]![0]!["Command"]!.GetValue<string>() == _app.Record("perf-b"),
            "the unelevated command to be saved");
    }

    [Fact]
    public void An_elevated_command_that_uses_a_users_file_is_refused_and_the_window_says_why()
    {
        // ran.txt is in the user's own Temp: anyone running as the user could swap it for a link.
        SeedElevated(_app.Record("perf-2"));
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);
        settings.ById("EditedProfile").Choose("Performance");

        Ui.Until(() => window.ById("Status").Text().Contains("was not run as administrator", StringComparison.Ordinal), "the refusal");
        _app.RanExactly("perf startup ac");
        Assert.Contains("ran.txt", settings.ById("StepWarning_2").Text(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Notification: Performance: a command failed | Command 2 of 2 was not run as administrator", _app.Log(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void An_elevated_command_runs_in_the_scripts_folder_with_its_own_temp()
    {
        SeedElevated("cd & set TEMP");
        _app.Start("--background");

        Ui.Until(() => _app.ServiceLog().Contains("Performance command 2 (elevated) succeeded", StringComparison.Ordinal), "the elevated command");
        string log = _app.ServiceLog();
        Assert.Contains(_app.ScriptsFolder, log, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TEMP=" + Path.Combine(_app.DataFolder, "temp"), log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_stored_script_is_written_to_the_scripts_folder()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);

        settings.ById("NewScript").Invoke();
        Ui.Until(() => settings.ById("ScriptName").Value() == "script1.ps1", "the new script");
        settings.ById("ScriptName").SetText("record.cmd");
        settings.ById("ScriptContent").SetText("@echo script %PCPOWERTOOLS_REASON%");

        string file = Path.Combine(_app.ScriptsFolder, "record.cmd");
        Ui.Until(() => File.Exists(file) && File.ReadAllText(file) == "@echo script %PCPOWERTOOLS_REASON%", "record.cmd to be written");
        Assert.False(File.Exists(Path.Combine(_app.ScriptsFolder, "script1.ps1")));
    }

    [Fact]
    public void The_administrator_window_is_a_window_of_its_own()
    {
        // Elevated, it would be the real one, on the installed service (AppUnderTest.IsElevated).
        if (AppUnderTest.IsElevated) return;
        _app.SeedProfiles();
        _app.StartService();

        using var admin = Process.Start(_app.StartInfo("--admin"))!;
        // The settings alone: no main flyout, no tray controls, nothing that offers itself again.
        AutomationElement window = Ui.WaitFor(() => AppUnderTest.TryWindow("Settings"), "the administrator window");
        window.ById("AdminBadge");
        Assert.Equal("PC power tools (administrator)", window.Current.Name);
        Assert.Null(AppUnderTest.TryWindow("Flyout"));
        foreach (string id in new[] { "StartWithWindows", "Update", "EditAsAdministrator" })
            Assert.Null(window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)));

        window.ById("CloseSettings").Invoke();
        Assert.True(admin.WaitForExit(TimeSpan.FromSeconds(15)));
    }
}
