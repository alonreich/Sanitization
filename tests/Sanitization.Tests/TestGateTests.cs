using Sanitization.TestGate;
using Xunit;

namespace Sanitization.Tests;

[Collection("TestGate home")]
public sealed class TestGateTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "testgate-tests", Guid.NewGuid().ToString("N"));

    private string Proj => Path.Combine(_home, "proj");

    [Fact]
    public void Each_project_keeps_its_own_window_settings_in_its_developer_tools_folder()
    {
        var other = Path.Combine(_home, "other");
        new OverlaySettings { Width = 800, Volume = 10, Layout = OverlaySettings.CurrentLayout }.Save(Proj);
        Assert.True(File.Exists(Path.Combine(Proj, "developer_tools", "test-window.json")));
        Assert.Equal((800.0, 10), (OverlaySettings.Load(Proj).Width, OverlaySettings.Load(Proj).Volume));
        Assert.Equal((1035.0, 50), (OverlaySettings.Load(other).Width, OverlaySettings.Load(other).Volume));
    }

    public TestGateTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("TESTGATE_HOME", _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TESTGATE_HOME", null);
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("  Passed My.Tests.CoreTests.Works [3 ms]", 1, 0, 0, "My.Tests.CoreTests")]
    [InlineData("  Failed My.Tests.CoreTests.Breaks(x: 1) [3 ms]", 0, 1, 0, "My.Tests.CoreTests")]
    [InlineData("  Skipped My.Tests.CoreTests.Later [1 ms]", 0, 0, 1, "My.Tests.CoreTests")]
    [InlineData("test_a (tests.test_x.Demo.test_a) ... ok", 1, 0, 0, "tests.test_x.Demo")]
    [InlineData("test_b (tests.test_x.Demo) ... FAIL", 0, 1, 0, "tests.test_x.Demo")]
    [InlineData("tests/test_x.py::test_c PASSED", 1, 0, 0, "tests/test_x.py")]
    [InlineData("not ok 3 - opens the popup", 0, 1, 0, "opens the popup")]
    [InlineData("ok 4 - later # SKIP no browser", 0, 0, 1, "later")]
    [InlineData("✔ adds numbers (1.2ms)", 1, 0, 0, "adds numbers")]
    [InlineData("ok   gate: one trace at a time", 1, 0, 0, "gate: one trace at a time")]
    [InlineData("FAIL gate: cool-down", 0, 1, 0, "gate: cool-down")]
    [InlineData("PASS  background.test.js  96 passed, 0 expected failures (known defects)  -> logs/background.test.log", 96, 0, 0, "background.test.js")]
    [InlineData("FAIL  popup.test.js  14 passed, 2 failed  -> logs/popup.test.log", 14, 2, 0, "popup.test.js")]
    public void Every_common_test_runner_is_understood(string line, int passed, int failed, int skipped, string current)
    {
        var p = new OutputParser();
        Assert.True(p.Feed(line, out _));
        Assert.Equal((passed, failed, skipped, current), (p.Passed, p.Failed, p.Skipped, p.Current));
    }

    [Fact]
    public void A_failure_brings_its_error_lines_with_it()
    {
        var p = new OutputParser();
        p.Feed("  Failed A.B.C [1 ms]", out var first);
        p.Feed("  Error Message:", out var second);
        p.Feed("   Assert.Equal() Failure", out var third);
        Assert.Equal("  FAILED A.B.C", first);
        Assert.Contains("Error Message", second);
        Assert.Contains("Assert.Equal", third);
        Assert.Equal(["A.B.C"], p.Failures);
    }

    [Fact]
    public void Listed_tests_are_counted() =>
        Assert.Equal(2, OutputParser.CountListed(["Build ok", "The following Tests are available:", "    A.B.C", "    A.B.D", ""]));

    [Fact]
    public void Checks_follow_the_build_mode_and_know_the_repo()
    {
        var root = Path.Combine(_home, "repo");
        Directory.CreateDirectory(Path.Combine(root, "build"));
        File.WriteAllText(Path.Combine(root, "build", "app.json"), """
            { "checks": [
              { "title": "Unit", "run": ["dotnet", "test", "x.csproj"] },
              { "title": "Dev only", "when": "dev", "run": ["a", "{repo}/b"] },
              { "title": "Release only", "when": "release", "run": ["c"] } ] }
            """);
        var dev = Checks.Load(root, "dev");
        Assert.Equal(["Unit", "Dev only"], dev.Select(c => c.Title));
        Assert.True(dev[0].IsDotnetTest);
        Assert.Equal(root + "/b", dev[1].Run[1]);
        Assert.Equal(["Unit", "Release only"], Checks.Load(root, "release").Select(c => c.Title));
    }

    [Fact]
    public void Pause_and_stop_touch_only_their_own_project_and_allow_clears_it()
    {
        var a = Path.Combine(_home, "A");
        var b = Path.Combine(_home, "B");
        Assert.Null(Gate.Stop(a));
        Gate.SetStopped(a);
        Gate.SetPaused(a, true);
        Assert.Equal(["A"], Gate.Stop(a)!.Pending);
        Assert.Contains("Tests have NOT been run yet for: A", Gate.StopMessage(Gate.Stop(a)!));
        Assert.Null(Gate.Stop(b));
        Assert.False(Gate.IsPaused(b));
        Gate.Allow(a);
        Assert.Null(Gate.Stop(a));
        Assert.False(Gate.IsPaused(a));
    }

    [Fact]
    public void Stop_ends_by_itself_after_twelve_hours()
    {
        var root = Path.Combine(_home, "proj");
        Directory.CreateDirectory(Gate.RunFolder(root));
        File.WriteAllText(Gate.StopFile(root), """{ "atUtc": "2020-01-01T00:00:00Z", "untilUtc": "2020-01-01T12:00:00Z", "pending": [] }""");
        Assert.Null(Gate.Stop(root));
        Assert.False(File.Exists(Gate.StopFile(root)));
    }

    [Fact]
    public void An_agent_is_refused_while_stopped_but_the_user_can_start_tests()
    {
        var root = Path.Combine(_home, "proj");
        Gate.SetStopped(Path.Combine(_home, "other"));
        var free = new Follower(Path.Combine(_home, "free"), new StringWriter(), TimeSpan.FromSeconds(5), false) { StartHost = (_, _) => -1 };
        Assert.Equal(Exit.Error, free.Run("dev", human: false));
        Gate.SetStopped(root);
        var started = 0;
        var o = new StringWriter();
        var agent = new Follower(root, o, TimeSpan.FromSeconds(5), false) { StartHost = (_, _) => ++started };
        Assert.Equal(Exit.Stopped, agent.Run("dev", human: false));
        Assert.Equal(0, started);
        Assert.Contains("STOPPED BY THE USER", o.ToString());
        Assert.Contains("proj", string.Join(",", Gate.Stop(root)!.Pending));

        var finished = new RunState { Project = "proj", Root = root, Pid = 4242, Phase = "passed", ExitCode = Exit.Passed, StartedUtc = DateTime.UtcNow };
        var user = new Follower(root, new StringWriter(), TimeSpan.FromSeconds(5), true) { StartHost = (_, _) => { Gate.Save(finished); return 4242; } };
        Assert.Equal(Exit.Passed, user.Run("dev", human: true));
        Assert.Null(Gate.Stop(root));
    }

    [Fact]
    public void Tests_are_built_with_the_same_settings_they_run_with()
    {
        var args = Host.BuildArgs(["App.Tests.csproj", "-c", "Release", "-r", "win-x64", "-p:VersionPrefix=0.0.0.1", "--filter", "Category!=Smoke", "--logger", "trx", "--blame-hang", "--no-build", "--", "RunConfiguration.X=1"]);
        Assert.Equal(["App.Tests.csproj", "-c", "Release", "-r", "win-x64", "-p:VersionPrefix=0.0.0.1"], args);
    }

    [Fact]
    public void A_check_that_prints_nothing_for_ten_minutes_counts_as_hung()
    {
        var saved = Environment.GetEnvironmentVariable("TESTGATE_HANG_MINUTES");
        try
        {
            Environment.SetEnvironmentVariable("TESTGATE_HANG_MINUTES", null);
            Assert.Equal(TimeSpan.FromMinutes(10), Host.HangLimit());
            Environment.SetEnvironmentVariable("TESTGATE_HANG_MINUTES", "3");
            Assert.Equal(TimeSpan.FromMinutes(3), Host.HangLimit());
        }
        finally { Environment.SetEnvironmentVariable("TESTGATE_HANG_MINUTES", saved); }
    }

    [Fact]
    public void Build_settings_of_the_calling_dotnet_are_not_passed_to_the_tests()
    {
        Assert.True(Host.InheritedBuildSetting("MSBuildExtensionsPath"));
        Assert.True(Host.InheritedBuildSetting("MSBUILD_EXE_PATH"));
        Assert.True(Host.InheritedBuildSetting("MSBuildSDKsPath"));
        Assert.True(Host.InheritedBuildSetting("DOTNET_HOST_PATH"));
        Assert.False(Host.InheritedBuildSetting("PATH"));
        Assert.False(Host.InheritedBuildSetting("DOTNET_ROOT"));
    }

    [Fact]
    public void Overlay_starts_wide_with_sound_at_half()
    {
        var s = OverlaySettings.Load(Proj);
        Assert.Equal(1035, s.Width);
        Assert.Null(s.Height);
        Assert.Equal(50, s.Volume);
        Assert.False(s.Muted);
        Assert.Null(s.X);
    }

    [Fact]
    public void Overlay_remembers_place_size_volume_and_mute()
    {
        new OverlaySettings { X = -1500, Y = 300, Width = 820, Height = 410, Volume = 35, Muted = true, Layout = OverlaySettings.CurrentLayout }.Save(Proj);
        var s = OverlaySettings.Load(Proj);
        Assert.Equal((-1500, 300, 820.0, 410.0, 35, true), (s.X!.Value, s.Y!.Value, s.Width, s.Height!.Value, s.Volume, s.Muted));
    }

    [Fact]
    public void Broken_or_extreme_overlay_settings_fall_back_to_safe_values()
    {
        Directory.CreateDirectory(Path.Combine(Proj, "developer_tools"));
        File.WriteAllText(OverlaySettings.PathFor(Proj), "{ not json");
        Assert.Equal(1035, OverlaySettings.Load(Proj).Width);
        new OverlaySettings { Width = 10, Height = 5, Volume = 400, Layout = OverlaySettings.CurrentLayout }.Save(Proj);
        var s = OverlaySettings.Load(Proj);
        Assert.Equal((OverlaySettings.MinWidth, OverlaySettings.MinHeight, 100), (s.Width, s.Height!.Value, s.Volume));
    }

    [Fact]
    public void Size_saved_by_the_older_narrower_window_gives_way_to_the_new_default_once_but_place_and_sound_stay()
    {
        Directory.CreateDirectory(Path.Combine(Proj, "developer_tools"));
        File.WriteAllText(OverlaySettings.PathFor(Proj), "{\"x\":-1500,\"y\":300,\"width\":690,\"height\":400,\"volume\":20,\"muted\":true}");
        var s = OverlaySettings.Load(Proj);
        Assert.Equal((-1500, 300, 1035.0, 20, true), (s.X!.Value, s.Y!.Value, s.Width, s.Volume, s.Muted));
        Assert.Null(s.Height);
        s.Width = 900;
        s.Save(Proj);
        Assert.Equal(900, OverlaySettings.Load(Proj).Width);
    }

    [Fact]
    public void Test_sound_control_touches_nothing_when_no_test_is_running()
    {
        Assert.Equal(0, TestAudio.Apply([], 50, false));
        Assert.Equal(0, TestAudio.Apply([uint.MaxValue - 7], 50, true));
    }

    [Fact]
    public void The_newer_dotnet_test_runner_is_counted_from_its_summary_without_counting_a_failure_twice()
    {
        var p = new OutputParser();
        foreach (var line in (string[])["skipped A.B.Later", "failed A.B.Breaks (12ms)", "C:\\x\\A.dll (net10.0|x64) failed with 1 error(s) (3s)", "Test run summary: Failed!", "  total: 921", "  failed: 1", "  succeeded: 919", "  skipped: 1", "  duration: 1m 58s 349ms"]) p.Feed(line, out _);
        Assert.Equal((919, 1, 1), (p.Passed, p.Failed, p.Skipped));
        Assert.Equal(["A.B.Breaks"], p.Failures);
    }

    [Fact]
    public void Test_names_are_read_from_both_kinds_of_test_list()
    {
        Assert.Equal(["Opens_a_window", "A.B.Other"], OutputParser.ListedNames(["  App -> C:\\x\\App.dll", "Test run for C:\\x\\App.dll", "The following Tests are available:", "    Opens_a_window", "  A.B.Other", "    0 Warning(s)", "", "Discovered 1 tests."]));
    }

    private static Check Mixed => new("Unit", ["dotnet", "test", "x.csproj"], new WindowTests("real windows", ["--filter", "TestCategory=OpensWindow"], ["--filter", "TestCategory!=OpensWindow"]));

    [Fact]
    public void Tests_that_open_windows_run_last_and_apart_from_the_others()
    {
        var whole = new Check("Desktop", ["x"], new WindowTests("everything", [], []));
        var parts = Checks.Parts([Mixed, whole, new Check("Plain", ["y"])], onlyWindows: false);
        Assert.Equal(["Unit", "Plain", "Unit (tests that open windows)", "Desktop"], parts.Select(p => p.Title));
        Assert.Equal("TestCategory!=OpensWindow", parts[0].Command[^1]);
        Assert.Equal("TestCategory=OpensWindow", parts[2].Command[^1]);
        Assert.Equal([2, 3], Checks.Parts([Mixed, whole, new Check("Plain", ["y"])], onlyWindows: false).Select((p, i) => (p, i)).Where(x => x.p.OpensWindows).Select(x => x.i));
        Assert.Equal(["Unit (tests that open windows)", "Desktop"], Checks.Parts([Mixed, whole], onlyWindows: true).Select(p => p.Title));
    }

    [Fact]
    public void Extra_test_options_stay_before_the_double_dash() =>
        Assert.Equal(["a", "--only", "--", "b"], new Part(new Check("t", ["a", "--", "b"]), false, ["--only"]).Command);

    [Fact]
    public void A_half_written_window_list_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(Proj, "build"));
        File.WriteAllText(Checks.ConfigPath(Proj), """{ "checks": [ { "title": "Unit", "run": ["x"], "windows": { "only": ["--a"] } } ] }""");
        Assert.Contains("needs both", Assert.Throws<InvalidOperationException>(() => Checks.Load(Proj, "dev")).Message);
        File.WriteAllText(Checks.ConfigPath(Proj), """{ "checks": [ { "title": "Unit", "run": ["x"], "windows": { "what": "Chrome", "only": ["--a"], "skip": ["--b"] } } ] }""");
        Assert.Equal("Chrome", Checks.Load(Proj, "dev")[0].Windows!.What);
    }

    [Theory]
    [InlineData("FortniteClient-Win64-Shipping", true)]
    [InlineData("SomeNewGame-Win64-Shipping", true)]
    [InlineData("chrome", false)]
    [InlineData("mygame", true)]
    [InlineData("cs2", false)]
    public void Games_are_known_by_name_and_the_user_can_add_or_exclude_one(string process, bool game) =>
        Assert.Equal(game, GameWatch.ByName(process, ["mygame.exe", "-cs2"]));

    [Theory]
    [InlineData(@"D:\Steam\steamapps\common\Portal 2\portal2.exe", true)]
    [InlineData(@"D:\Steam\steamapps\common\wallpaper_engine\wallpaper64.exe", false)]
    [InlineData(@"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe", false)]
    [InlineData(@"C:\Program Files (x86)\Epic Games\Epic Online Services\service\EpicOnlineServicesHost.exe", false)]
    [InlineData(@"D:\Epic Games\RocketRacing\Game.exe", true)]
    [InlineData(@"C:\Windows\explorer.exe", false)]
    [InlineData(null, false)]
    public void Games_are_known_by_the_folder_they_are_installed_in(string? path, bool game) =>
        Assert.Equal(game, GameWatch.ByFolder("x", path, []));

    [Fact]
    public void Fortnite_is_called_by_its_name() => Assert.Equal(("Fortnite", "Other"), (GameWatch.Friendly("FortniteClient-Win64-Shipping"), GameWatch.Friendly("Other-Win64-Shipping")));

    [Theory]
    [InlineData(0xFFFFFFFFUL, 0xFF000000UL)]
    [InlineData(0xFUL, 0xCUL)]
    [InlineData(0x1UL, 0x1UL)]
    public void During_a_game_the_tests_keep_a_quarter_of_the_processor(ulong all, ulong few) => Assert.Equal(few, Native.QuietCores(all));

    [Fact]
    public void Progress_and_time_left_come_from_the_last_run()
    {
        PastRun?[] past = [new() { Seconds = 60, Count = 10 }, new() { Seconds = 180, Count = 0 }];
        Assert.Equal(12, History.Percent(past, 0, 0.5));
        Assert.Equal(25, History.Percent(past, 1, 0));
        Assert.Equal(100, History.Percent(past, 2, 0));
        Assert.Equal(210, History.SecondsLeft(past, 0, 30));
        Assert.Equal(-1, History.SecondsLeft([past[0], null], 0, 30));
        Assert.Equal(0.5, History.Fraction(past[1], 90, 0, 0));
        Assert.Equal("about 4 min left", History.Say(210));
        Assert.Equal("", History.Say(-1));
        Assert.Equal(0, History.Percent([null], 0, History.Fraction(null, 50, 0, 0)));
    }

    private static NotRunNote Left => new() { AtUtc = DateTime.UtcNow, Game = "Fortnite", Groups = [new() { Check = "Unit", What = "real windows", Tests = ["Opens_a_window"] }] };

    [Fact]
    public void Left_tests_are_remembered_by_name_until_they_have_run()
    {
        Assert.Null(Gate.NotRun(Proj));
        Gate.SetNotRun(Proj, Left);
        var message = Gate.NotRunMessage(Proj, Gate.NotRun(Proj)!);
        foreach (var part in (string[])["Fortnite", "Opens_a_window", "NOT finished", "Run_Tests.cmd left", "do not push"]) Assert.Contains(part, message);
        Gate.SetNotRun(Proj, new NotRunNote());
        Assert.Null(Gate.NotRun(Proj));
    }

    [Fact]
    public void Left_tests_wait_for_the_end_of_the_game_and_then_run()
    {
        var started = new List<string>();
        var finished = new RunState { Project = "proj", Root = Proj, Pid = 4242, Phase = "passed", ExitCode = Exit.Passed, StartedUtc = DateTime.UtcNow };
        Follower Make(StringWriter o, Func<Game?> game, int ms) => new(Proj, o, TimeSpan.FromMilliseconds(ms), false)
        {
            FindGame = game, CalmAfterGame = TimeSpan.FromMilliseconds(100),
            StartHost = (_, mode) => { started.Add(mode); Gate.SetNotRun(Proj, null); Gate.Save(finished); return 4242; },
        };
        var none = new StringWriter();
        Assert.Equal(Exit.Passed, Make(none, () => null, 1000).Run("left", human: false));
        Assert.Contains("NONE", none.ToString());

        Gate.SetNotRun(Proj, Left);
        var busy = new StringWriter();
        Assert.Equal(Exit.LeftOver, Make(busy, () => new Game("Fortnite", 1), 300).Run("left", human: false));
        Assert.Contains("Opens_a_window", busy.ToString());
        Assert.Empty(started);

        var polls = 0;
        Assert.Equal(Exit.Passed, Make(new StringWriter(), () => ++polls < 4 ? new Game("Fortnite", 1) : null, 5000).Run("left", human: false));
        Assert.Equal(["left"], started);
    }

    [Fact]
    public void A_failure_stays_on_screen_as_one_line() =>
        Assert.Equal("✖  Demo:  2 failed  ·  A.B", Overlay.StripText(new RunState { Project = "Demo", Failed = 2, Failures = ["A.A", "A.B"] }, Exit.Failed));
}
