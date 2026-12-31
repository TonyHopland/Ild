using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts;

namespace ILD.Tests;

public class ToolchainSettingsTests
{
    [Theory]
    [InlineData(null, 1440)]
    [InlineData("3d", 4320)]
    [InlineData("12h", 720)]
    [InlineData(" 30M ", 30)]
    public void The_refresh_interval_is_a_number_of_days_hours_or_minutes_and_a_day_when_unset(string? value, int minutes)
        => Assert.Equal(TimeSpan.FromMinutes(minutes), RunHostOptions.ToolchainsRefreshOf(value));

    [Theory]
    [InlineData("off")]
    public void The_refresh_can_be_switched_off(string value) => Assert.Null(RunHostOptions.ToolchainsRefreshOf(value));

    [Theory]
    [InlineData("1")]
    [InlineData("0d")]
    [InlineData("d")]
    public void A_refresh_interval_that_is_not_one_is_refused_naming_the_setting(string value)
        => Assert.Contains("ILD_RUN_TOOLCHAINS_REFRESH", Assert.Throws<InvalidOperationException>(() => RunHostOptions.ToolchainsRefreshOf(value)).Message);

    [Theory]
    [InlineData(null, 14)]
    [InlineData("7", 7)]
    [InlineData(" 90 ", 90)]
    public void The_unused_period_is_a_number_of_days_and_14_when_unset(string? value, int days)
        => Assert.Equal(TimeSpan.FromDays(days), RunHostOptions.ToolchainsUnusedOf(value));

    [Theory]
    [InlineData(null, 7)]
    [InlineData("0", 0)]
    [InlineData(" 14 ", 14)]
    [InlineData("365", 365)]
    public void The_minimum_release_age_is_a_number_of_days_and_7_when_unset(string? value, int days)
        => Assert.Equal(days, RunHostOptions.ToolchainsMinReleaseAgeOf(value));

    [Theory]
    [InlineData("-1")]
    [InlineData("366")]
    [InlineData("7d")]
    [InlineData("99999999999")]
    public void A_minimum_release_age_that_is_not_a_number_of_days_is_refused_naming_the_setting(string value)
        => Assert.Contains("ILD_RUN_TOOLCHAINS_MIN_RELEASE_AGE", Assert.Throws<InvalidOperationException>(() => RunHostOptions.ToolchainsMinReleaseAgeOf(value)).Message);

    [Theory]
    [InlineData("2147483647d")]
    [InlineData("5256001m")]
    [InlineData("100000h")]
    public void A_refresh_interval_beyond_ten_years_is_refused_naming_the_setting_not_overflowed(string value)
        => Assert.Contains("ILD_RUN_TOOLCHAINS_REFRESH", Assert.Throws<InvalidOperationException>(() => RunHostOptions.ToolchainsRefreshOf(value)).Message);

    [Theory]
    [InlineData("99999999")]
    [InlineData("3651")]
    public void An_unused_period_beyond_ten_years_is_refused_naming_the_setting_not_overflowed(string value)
        => Assert.Contains("ILD_RUN_TOOLCHAINS_UNUSED_DAYS", Assert.Throws<InvalidOperationException>(() => RunHostOptions.ToolchainsUnusedOf(value)).Message);

    [Fact]
    public void The_installer_is_told_the_minimum_release_age_only_when_there_is_one()
    {
        Assert.Contains("ILD_TOOLS_MIN_RELEASE_AGE_DAYS=7", ILD.Core.Services.RunHosts.Tools.RunToolStore.InstallerEnvironment("/opt/ild-toolchains", false, null, 7));
        Assert.DoesNotContain("ILD_TOOLS_MIN_RELEASE_AGE_DAYS", string.Join('\n', ILD.Core.Services.RunHosts.Tools.RunToolStore.InstallerEnvironment("/opt/ild-toolchains", false, null, 0)));
    }

    [Fact]
    public void Pruning_can_be_switched_off() => Assert.Null(RunHostOptions.ToolchainsUnusedOf("off"));

    [Theory]
    [InlineData("0")]
    [InlineData("1d")]
    public void An_unused_period_that_is_not_a_whole_number_of_days_is_refused_naming_the_setting(string value)
        => Assert.Contains("ILD_RUN_TOOLCHAINS_UNUSED_DAYS", Assert.Throws<InvalidOperationException>(() => RunHostOptions.ToolchainsUnusedOf(value)).Message);

    [Fact]
    public void A_saved_value_holds_over_the_environment_and_says_which_variable_it_overrides()
    {
        var variables = new Dictionary<string, string> { ["ILD_RUN_TOOLCHAINS_REFRESH"] = "off", ["ILD_RUN_TOOLCHAINS_MIN_RELEASE_AGE"] = "3" };
        var settings = new ToolSettings(
            new ToolchainStoreSettings(true, RunHostOptions.ToolchainsRefreshOf("off"), 3, TimeSpan.FromDays(14)), new AgentUpdateOptions(5), variables.GetValueOrDefault);
        string[] Values(SavedToolSettings saved) => [.. ToolSettings.Keys.Select(k => settings.Value(k, saved))];

        Assert.Equal(["false", "3", "true", "5", "3", "14"], Values(new()));
        Assert.Empty(settings.Overridden(new()));
        // Switched on over REFRESH=off, listed tools are looked at daily.
        var off = new ToolchainStoreSettings(true, null, 3, null);
        Assert.Equal(TimeSpan.FromDays(1), off.ListedToolsRefresh(new SavedToolSettings(ToolsAutoUpdate: true)));

        var saved = new SavedToolSettings(ToolsAutoUpdate: true, LanguagesWaitDays: 9, UnusedDays: 0);
        Assert.Equal(["true", "3", "true", "5", "9", "0"], Values(saved));
        // The unused days have no variable set, and the tools' wait is the environment's still.
        Assert.Equal([AppSettingKeys.ToolsAutoUpdate, AppSettingKeys.LanguagesWaitDays], settings.Overridden(saved).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Active_paths_are_the_store_paths_in_an_environment_and_nothing_else()
    {
        var paths = ILD.Core.Services.RunHosts.Tools.RunToolStore.ActivePaths(
        [
            "PATH=/opt/ild-toolchains/mise/installs/node/24.1.0/bin:/home/x/.local/bin:/opt/ild-tools/agents/pi/1.0.0/wrap:/usr/bin",
            "DOTNET_ROOT=/opt/ild-repo-tools/abc/mise/installs/dotnet/10.0.1",
            "HOME=/ild-run/x/home",
            "NOEQUALS",
            "PATH=/opt/ild-toolchains/mise/installs/node/24.1.0/bin",
        ]);

        Assert.Equal(
            ["/opt/ild-toolchains/mise/installs/node/24.1.0/bin", "/opt/ild-tools/agents/pi/1.0.0/wrap", "/opt/ild-repo-tools/abc/mise/installs/dotnet/10.0.1"], paths);
    }

    [Fact]
    public void A_quote_in_a_kept_path_cannot_end_the_assignment_the_prune_script_starts_with()
    {
        var script = ILD.Core.Services.RunHosts.Tools.RunToolStore.PruneScript(["/opt/ild-tools/a'b", "/opt/ild-tools/c"]);

        Assert.StartsWith("ILD_KEEP='/opt/ild-tools/a'\\''b\n/opt/ild-tools/c'\n", script);
    }
}
