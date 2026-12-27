using PcPowerTools.UiTests.Support;

namespace PcPowerTools.UiTests;

/// <summary>Starting, hiding, exiting, and the command line.</summary>
public sealed class LifecycleUiTests : IDisposable
{
    private readonly AppUnderTest _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public void Closing_hides_the_flyout_and_starting_the_app_again_opens_it()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;

        window.ById("Close").Invoke();
        Ui.Until(() => _app.TryWindow() == null, "the flyout to hide");
        Assert.False(_app.Process!.HasExited);

        Assert.Equal(0, _app.Run());
        _app.Window();
        Assert.Single(AppUnderTest.RunningPids());
    }

    [Fact]
    public void A_background_start_applies_the_profile_without_a_window()
    {
        _app.SeedProfiles();
        _app.Start("--background");

        _app.RanExactly("perf startup ac", "perf-2 startup ac");
        Assert.Null(_app.TryWindow());
    }

    [Fact]
    public void Exit_ends_the_app()
    {
        _app.SeedProfiles();
        var window = _app.Start()!;

        AppUnderTest.OpenSettings(window).ById("Exit").Invoke();

        Assert.True(_app.Process!.WaitForExit(TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public void Profile_set_switches_the_running_app_and_reports_how_it_went()
    {
        _app.SeedProfiles(s => s["Profiles"]!.AsArray().Add(AppUnderTest.Profile("broken", "Broken", "#64748B", "exit /b 1")));
        _app.Start("--background");
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        Assert.Equal(0, _app.Run("--profile-set", "silent"));
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent command-line ac");
        Assert.Equal("silent", _app.Settings()["ActiveProfileId"]?.GetValue<string>());

        Assert.Equal(3, _app.Run("--profile-set", "Broken"));
        Assert.Equal(2, _app.Run("--profile-set", "Turbo"));
        Assert.Equal(1, _app.Run("--profile-set"));
    }

    [Fact]
    public void Profile_set_for_switches_to_a_sources_profile_for_the_time_being()
    {
        _app.SeedProfiles();
        _app.StartService();
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        Assert.Equal(0, _app.Run("--profile-set-for", "battery"));
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent command-line ac");
        Assert.Equal("silent", _app.Settings()["ActiveProfileId"]?.GetValue<string>());
        Assert.Equal("perf", _app.Settings()["AcProfileId"]?.GetValue<string>());

        Assert.Equal(2, _app.Run("--profile-set-for", "type-c")); // no detection command, so no USB-C profile
        Assert.Equal(2, _app.Run("--profile-set-for", "ups")); // no UPS chosen
        Assert.Equal(1, _app.Run("--profile-set-for", "moon"));
        Assert.Equal(1, _app.Run("--profile-set-for"));

        // The battery's profile was only borrowed: unplugging and plugging back in goes by the links.
        _app.SetOnline(false);
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent command-line ac", "silent power-source battery");
        _app.SetOnline(true);
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent command-line ac", "silent power-source battery",
            "perf power-source ac", "perf-2 power-source ac");
    }

    [Fact]
    public void Profile_set_needs_only_the_service()
    {
        _app.SeedProfiles();
        _app.StartService();
        _app.RanExactly("perf startup ac", "perf-2 startup ac");

        Assert.Equal(0, _app.Run("--profile-set", "Silent"));

        // The service runs the commands; no window or tray is started for it.
        _app.RanExactly("perf startup ac", "perf-2 startup ac", "silent command-line ac");
        Assert.Empty(AppUnderTest.RunningPids());
    }

    [Fact]
    public void Profile_set_without_the_service_says_so()
    {
        _app.SeedProfiles();

        Assert.Equal(4, _app.Run("--profile-set", "Silent"));
        Assert.Empty(_app.Ran());
    }

    [Fact]
    public void The_window_waits_for_the_service_and_follows_it_when_it_comes()
    {
        _app.SeedProfiles();
        var window = _app.StartWithoutService();
        Ui.Until(() => window.ById("SettingsProblem").Text().Contains("service", StringComparison.Ordinal), "the window to say there is no service");

        _app.StartService();

        window.ById("Profile_Performance");
        Ui.Until(() => window.ById("Profile_Performance").IsSelected(), "Performance, linked to AC, to be chosen");
    }

    [Fact]
    public void A_first_start_has_three_profiles_to_fill_in()
    {
        var window = _app.Start()!;

        window.ById("Profile_Silent");
        window.ById("Profile_Balanced");
        window.ById("Profile_Performance");
        Ui.Until(() => window.ById("Profile_Balanced").IsSelected(), "Balanced, linked to AC, to be chosen");
        Ui.Until(() => window.ById("Status").Text() == "Balanced is on. It has no commands to run yet.", "the status");
        // A dev build is no installation: it leaves Start with Windows alone.
        Assert.Null(_app.RunValue());
    }
}
