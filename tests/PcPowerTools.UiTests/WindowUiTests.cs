using System.Windows.Automation;
using System.Text.Json.Nodes;
using PcPowerTools.UiTests.Support;

namespace PcPowerTools.UiTests;

/// <summary>The flyout's controls, end to end: what each one saves and which commands then run.</summary>
public sealed class WindowUiTests : IDisposable
{
    private readonly AppUnderTest _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public void The_gear_opens_the_settings_beside_the_flyout_and_they_hide_together()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        Assert.Null(window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "EditedProfile")));

        var settings = AppUnderTest.OpenSettings(window);
        System.Windows.Rect main = window.Current.BoundingRectangle, beside = settings.Current.BoundingRectangle;
        Assert.True(beside.Right <= main.Left + 2 || beside.Left >= main.Right - 2, $"the settings ({beside}) cover the flyout ({main})");

        // An explanation waits behind its (i).
        Assert.Null(settings.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "DetectionHelp")));
        settings.ById("DetectionInfo").SetChecked(true);
        Assert.StartsWith("Optional.", settings.ById("DetectionHelp").Text(), StringComparison.Ordinal);

        // Their own close hides only them; the flyout's hides both.
        settings.ById("CloseSettings").Invoke();
        Ui.Until(() => AppUnderTest.TryWindow("Settings", window) == null, "the settings to hide");
        Assert.NotNull(_app.TryWindow());
        AppUnderTest.OpenSettings(window);
        window.ById("Close").Invoke();
        Ui.Until(() => _app.TryWindow() == null && AppUnderTest.TryWindow("Settings") == null, "both flyouts to hide");
    }

    [Fact]
    public void Starting_applies_the_profile_linked_to_the_power_source()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;

        _app.RanExactly("perf startup ac", "perf-2 startup ac");
        Ui.Until(() => window.ById("Profile_Performance").IsSelected(), "Performance to be chosen");
        Assert.False(window.ById("Profile_Silent").IsSelected());
        window.HasText("PowerSource", "AC adapter");
        Ui.Until(() => window.ById("Status").Text().StartsWith("Performance applied at", StringComparison.Ordinal), "the status");
    }

    [Fact]
    public void Choosing_a_profile_runs_its_commands()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        window.ById("Profile_Silent").Select();

        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent manual ac");
        Ui.Until(() => _app.Settings()["ActiveProfileId"]?.GetValue<string>() == "silent", "Silent to be saved as active");
        Assert.False(window.ById("Profile_Performance").IsSelected());
    }

    [Fact]
    public void A_profile_chosen_by_hand_lasts_until_the_source_changes_and_changes_no_link()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        window.ById("Profile_Silent").Select();
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent manual ac");
        Ui.Until(() => _app.Settings()["ActiveProfileId"]?.GetValue<string>() == "silent", "Silent to be saved as active");
        Assert.Equal("perf", _app.Settings()["AcProfileId"]?.GetValue<string>());
        Assert.Equal("Performance", settings.ById("Link_Ac").Selection());

        _app.SetOnline(false);
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent manual ac", "silent power-source battery");
        _app.SetOnline(true);
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent manual ac", "silent power-source battery",
            "perf power-source ac", "perf-2 power-source ac");
    }

    [Fact]
    public void Unplugging_the_charger_switches_to_the_battery_profile_and_says_so()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        _app.SetOnline(false);

        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent power-source battery");
        window.HasText("PowerSource", "Battery");
        Ui.Until(() => window.ById("Profile_Silent").IsSelected(), "Silent to be chosen");
        Assert.Contains("Notification: Power source: Battery | Switching to Silent.", _app.Log(), StringComparison.Ordinal);

        _app.SetOnline(true);
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent power-source battery",
            "perf power-source ac", "perf-2 power-source ac");
    }

    [Fact]
    public void A_failing_command_stops_the_profile_and_shows_why()
    {
        _app.SeedProfiles(s => s["Profiles"]![1] = AppUnderTest.Profile("perf", "Performance", "#EF4444",
            _app.Record("perf"), "exit /b 5", _app.Record("perf-never")));
        var window = _app.Start()!;

        Ui.Until(() => window.ById("Status").Text().Contains("command 2 of 3 exited with code 5", StringComparison.Ordinal),
            "the failure to show");
        _app.RanExactly("perf startup ac");
        Assert.Contains("Notification: Performance: a command failed | Command 2 of 3 exited with code 5.", _app.Log(), StringComparison.Ordinal);
    }

    [Fact]
    public void Editing_a_profile_saves_its_name_colour_and_commands()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);

        settings.ById("EditedProfile").Choose("Silent");
        settings.ById("ProfileName").SetText("Quiet");
        settings.ById("Swatch_#A855F7").Select();
        settings.ById("AddStep").Invoke();
        settings.ById("StepCommand_2").SetText(_app.Record("quiet-2"));
        settings.ById("StepTimeout_2").SetText("7");

        Ui.Until(() =>
        {
            JsonNode silent = _app.Settings()["Profiles"]![0]!;
            return silent["Name"]?.GetValue<string>() == "Quiet" &&
                   silent["Color"]?.GetValue<string>() == "#A855F7" &&
                   silent["Steps"]![1]?["Command"]?.GetValue<string>() == _app.Record("quiet-2") &&
                   silent["Steps"]![1]?["TimeoutSeconds"]?.GetValue<int>() == 7;
        }, "the edited profile to be saved");
        window.ById("Profile_Quiet");

        settings.ById("ApplyProfile").Invoke();
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent manual ac", "quiet-2 manual ac");
    }

    [Fact]
    public void A_new_profile_can_be_added_and_deleted()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);

        settings.ById("NewProfile").Invoke();
        window.ById("Profile_Profile 3");
        Assert.Equal("Profile 3", settings.ById("ProfileName").Value());

        settings.ById("DeleteProfile").Invoke();
        settings.HasText("DeleteProfile", "Delete?");
        settings.ById("DeleteProfile").Invoke();

        Ui.Until(() => _app.Settings()["Profiles"]!.AsArray().Count == 2, "the profile to be deleted");
    }

    [Fact]
    public void Linking_a_source_saves_which_profile_it_switches_to()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);
        Assert.False(settings.ById("Link_UsbC").Current.IsEnabled);

        settings.ById("Link_Battery").Choose("Performance");
        Ui.Until(() => _app.Settings()["BatteryProfileId"]?.GetValue<string>() == "perf", "the battery link to be saved");

        settings.ById("Link_Battery").Choose("None");
        Ui.Until(() => _app.Settings()["BatteryProfileId"] == null, "the battery link to be removed");
    }

    [Fact]
    public void A_detection_command_tells_usbc_from_the_ac_adapter()
    {
        string charger = Path.Combine(_app.Work, "charger.txt");
        File.WriteAllText(charger, "ac");
        _app.SeedProfiles(s =>
        {
            s["SourceDetectionCommand"] = $"type \"{charger}\"";
            s["UsbCProfileId"] = "silent";
        });
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);
        _app.RanExactly("perf startup ac", "perf-2 startup ac");
        Assert.True(settings.ById("Link_UsbC").Current.IsEnabled);

        File.WriteAllText(charger, "usbc");
        settings.ById("Detect").Invoke();

        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent power-source usbc");
        window.HasText("PowerSource", "USB-C");
    }

    [Fact]
    public void A_charger_swap_on_line_power_is_found_without_a_power_event()
    {
        // Line power throughout, so the simulator raises nothing: only the periodic look finds it.
        string charger = Path.Combine(_app.Work, "charger.txt");
        File.WriteAllText(charger, "ac");
        _app.SeedProfiles(s =>
        {
            s["SourceDetectionCommand"] = $"type \"{charger}\"";
            s["UsbCProfileId"] = "silent";
        });
        var window = _app.Start()!;
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        File.WriteAllText(charger, "usbc");

        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent power-source usbc");
        window.HasText("PowerSource", "USB-C");
        Assert.Contains("Notification: Power source: USB-C | Switching to Silent.", _app.Log(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_ups_is_set_up_in_the_window_and_switches_only_on_the_ac_adapter()
    {
        _app.SetPower(online: true, upsGrid: true);
        _app.SeedProfiles(s =>
        {
            s["Profiles"]!.AsArray().Add(AppUnderTest.Profile("ups", "Outage", "#F59E0B", _app.Record("ups")));
            s["ActiveProfileId"] = "perf";
        });
        _app.StartService("edit"); // the tray's own rights are enough
        var window = _app.Start()!;
        var settings = AppUnderTest.OpenSettings(window);
        var expected = new List<string> { "perf startup ac", "perf-2 startup ac" };
        void Then(params string[] lines)
        {
            expected.AddRange(lines);
            _app.RanExactly([.. expected]);
        }
        Then();
        Assert.False(settings.ById("Link_Ups").Current.IsEnabled);
        Assert.False(settings.ById("UpsChoice").Current.IsEnabled);

        settings.ById("UpsCode").SetText("nonsense");
        settings.ById("SaveUpsCode").Invoke();
        Assert.StartsWith("That is not a sharing code.", settings.ById("UpsCodeProblem").Text(), StringComparison.Ordinal);
        settings.ById("UpsCode").SetText("7KQ2-M9XD-4FTB-R1WE");
        settings.ById("SaveUpsCode").Invoke();
        Ui.Until(() => settings.ById("UpsChoice").Current.IsEnabled, "the UPS list to open up");
        Assert.Equal("", settings.ById("UpsCode").Value());
        settings.ById("UpsChoice").Choose("Test UPS");
        settings.HasText("UpsStatus", "On the grid. Read through the simulator.");
        Ui.Until(() => settings.ById("Link_Ups").Current.IsEnabled, "the UPS link to open up");
        settings.ById("Link_Ups").Choose("Outage");
        Ui.Until(() => _app.Settings()["UpsProfileId"]?.GetValue<string>() == "ups", "the UPS link to be saved");

        _app.SetPower(online: true, upsGrid: false);
        Then("ups power-source ups");
        window.HasText("PowerSource", "UPS");
        Assert.Contains("Notification: Power source: UPS | Switching to Outage.", _app.Log(), StringComparison.Ordinal);

        _app.SetPower(online: true, upsGrid: null); // stops answering: nothing changes
        Ui.Until(() => settings.ById("UpsStatus").Text().StartsWith("Not answering.", StringComparison.Ordinal), "the silence to show");
        window.HasText("PowerSource", "UPS");

        _app.SetPower(online: true, upsGrid: true);
        Then("perf power-source ac", "perf-2 power-source ac");

        _app.SetPower(online: false, upsGrid: true);
        Then("silent power-source battery");
        _app.SetPower(online: false, upsGrid: false); // unplugged: the UPS does not matter
        settings.HasText("UpsStatus", "The grid is lost: running on its battery. Read through the simulator.");
        Thread.Sleep(1000);
        Then();
        window.HasText("PowerSource", "Battery");

        // The code is nowhere in the clear.
        Assert.DoesNotContain("7KQ2", _app.Log() + _app.Settings() + File.ReadAllText(Path.Combine(_app.DataFolder, "ups-code.dat")),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Start_with_windows_writes_the_run_value()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;
        var startup = AppUnderTest.OpenSettings(window).ById("StartWithWindows");
        Assert.False(startup.IsChecked());

        startup.SetChecked(true);
        Assert.Equal($"\"{AppUnderTest.Exe}\" --background", _app.RunValue());

        startup.SetChecked(false);
        Assert.Null(_app.RunValue());
    }
}
