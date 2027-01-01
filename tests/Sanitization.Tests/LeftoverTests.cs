using Sanitization.Core;
using Xunit;

namespace Sanitization.Tests;

public class LeftoverTests
{
    private const string Recording = "Game 2026" + ".01.01 - 14.45.19" + ".17.Double Win.DVR.mp4";

    private static async Task<ProjectScanResult> Scan(TestRepo repo, ScanContext? context = null) =>
        await Scanner.ScanAsync(repo.Info, Fakes.Id, [], [], null, CancellationToken.None, context);

    private static byte[] Png(int width, int height)
    {
        byte[] d = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, (byte)(width >> 8), (byte)width, 0, 0, (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0];
        return d;
    }

    private static ScanContext Source(Func<GitHubLeftovers?> found) => new(new AppSettings()) { LeftoverSource = (_, _) => Task.FromResult(found()) };

    private static (TestRepo Bare, TestRepo Repo, string Lost) ForcePushedAway(string file, string text)
    {
        var bare = new TestRepo(false);
        bare.Git("init", "-q", "--bare", "-b", "main");
        bare.Git("config", "uploadpack.allowAnySHA1InWant", "true");
        bare.Git("config", "uploadpack.allowFilter", "true");
        var other = new TestRepo();
        other.Write("a.txt", "a");
        other.Commit("first");
        other.Git("remote", "add", "origin", bare.Path);
        other.Git("push", "-q", "origin", "main");
        other.Write(file, text);
        other.Commit("second");
        var lost = other.Git("rev-parse", "HEAD").Trim();
        other.Git("push", "-q", "origin", "main");
        other.Git("reset", "-q", "--hard", "HEAD~1");
        other.Git("push", "-q", "--force", "origin", "main");
        other.Dispose();
        var repo = new TestRepo();
        repo.Git("remote", "add", "origin", bare.Path);
        repo.Git("fetch", "-q", "origin");
        repo.Git("reset", "-q", "--hard", "origin/main");
        return (bare, repo, lost);
    }

    [Fact]
    public async Task Commits_that_a_force_push_left_on_the_server_are_found_and_read()
    {
        var (bare, repo, lost) = ForcePushedAway("notes.md", "mail " + Fakes.PersonalEmail + "\n");
        using (bare) using (repo)
        {
            Assert.DoesNotContain((await Scan(repo)).Findings, f => f.Value == Fakes.PersonalEmail);

            var before = repo.Git("count-objects", "-v");
            var r = await Scan(repo, Source(() => new GitHubLeftovers([lost], bare.Path, true)));
            Assert.Equal("found", r.Project.LeftoverCheck);
            Assert.Equal(1, r.Project.OldCommitsOnGitHub);
            var mail = Assert.Single(r.Findings, f => f.Value == Fakes.PersonalEmail);
            Assert.Equal("notes.md", mail.RelativePath);
            Assert.False(mail.CanFix);
            Assert.Contains("GitHub Support", mail.NoFixReason);
            var row = Assert.Single(r.Findings, f => f.Category == Leftovers.OldCommitsCategory);
            Assert.NotEqual(Severity.Low, mail.Severity);
            Assert.Equal(mail.Severity, row.Severity);
            Assert.Contains(lost, row.Snippet);
            Assert.Equal(before, repo.Git("count-objects", "-v"));
        }
    }

    [Fact]
    public async Task Old_commits_teach_the_tool_no_organisation_names()
    {
        var (bare, repo, lost) = ForcePushedAway("sample.md", "mail maria.k@" + "widgetworks.net\n");
        using (bare) using (repo)
        {
            repo.Write("words.txt", "widgetworks is a word here\n");
            repo.Commit("words");
            var settings = new AppSettings();
            var context = new ScanContext(settings) { LeftoverSource = (_, _) => Task.FromResult<GitHubLeftovers?>(new GitHubLeftovers([lost], bare.Path, true)) };
            var found = (await Scan(repo, context)).Findings;
            Assert.Contains(found, f => f.Origin.Length > 0 && f.Value.Contains("widgetworks"));
            Assert.DoesNotContain(found, f => f.RelativePath == "words.txt");
            Assert.Empty(settings.OrgTerms);
        }
    }

    [Fact]
    public async Task What_only_a_tag_holds_on_the_server_counts_as_on_the_server()
    {
        using var bare = new TestRepo(false);
        bare.Git("init", "-q", "--bare", "-b", "main");
        using var repo = new TestRepo();
        repo.Write("a.txt", "a");
        repo.Commit("first");
        repo.Git("remote", "add", "origin", bare.Path);
        repo.Git("push", "-q", "origin", "main");
        repo.Write("notes.md", "mail " + Fakes.PersonalEmail + "\n");
        repo.Commit("second");
        repo.Git("tag", "-a", "v1", "-m", "one");
        repo.Git("reset", "-q", "--hard", "HEAD~1");
        Assert.False(Assert.Single((await Scan(repo)).Findings, f => f.Value == Fakes.PersonalEmail).OnRemote);
        repo.Git("push", "-q", "origin", "v1");
        Assert.True(Assert.Single((await Scan(repo)).Findings, f => f.Value == Fakes.PersonalEmail).OnRemote);
    }

    [Fact]
    public async Task Harmless_old_commits_are_only_a_low_row_and_removed_ones_are_no_row()
    {
        var (bare, repo, lost) = ForcePushedAway("b.txt", "nothing private");
        using (bare) using (repo)
        {
            var r = await Scan(repo, Source(() => new GitHubLeftovers([lost], bare.Path, true)));
            Assert.Equal(Severity.Low, Assert.Single(r.Findings, f => f.Category == Leftovers.OldCommitsCategory).Severity);

            var gone = await Scan(repo, Source(() => new GitHubLeftovers([new string('a', 40)], bare.Path, true)));
            Assert.Equal("ok", gone.Project.LeftoverCheck);
            Assert.DoesNotContain(gone.Findings, f => f.Origin.Length > 0);
        }
    }

    [Fact]
    public async Task A_project_is_never_called_checked_when_GitHub_could_not_be_asked()
    {
        using var repo = new TestRepo();
        repo.Write("a.txt", "a");
        repo.Commit("first");
        var r = await Scan(repo, Source(() => null));
        Assert.True(r.Project.RemoteNotChecked);
        Assert.Contains("NOT checked", r.Project.NotCheckedText);

        var broken = await Scan(repo, Source(() => new GitHubLeftovers([new string('a', 40)], Path.Combine(repo.Path, "no-such-remote"), true)));
        Assert.True(broken.Project.RemoteNotChecked);
    }

    [Theory]
    [InlineData("cache/thumbnails/07914e18_start.png", true)]
    [InlineData("data/.cache/list.json", true)]
    [InlineData("thumbnails/3af16ede.jpg", true)]
    [InlineData("src/cache/store.cs", false)]
    [InlineData("assets/thumbnails/hero.png", false)]
    public void App_leftover_folders_are_told_apart_from_source(string path, bool expected) =>
        Assert.Equal(expected, Leftovers.CachePath().IsMatch(path));

    [Theory]
    [InlineData("2026" + "-01-01 14-45-19.mkv", true)]
    [InlineData("Screenshot 2026" + "-01-01 144519.png", true)]
    [InlineData("VID_2026" + "0101_144519.mp4", true)]
    [InlineData(Recording, true)]
    [InlineData("intro.mp4", false)]
    [InlineData("release-2026" + ".01.01.zip", false)]
    public void Recording_names_with_a_time_are_recognised(string name, bool expected) =>
        Assert.Equal(expected, Leftovers.RecordingName().IsMatch(name));

    [Theory]
    [InlineData("app.conf", "{ \"last_import\": \"D:/Clips/Duo\" }", Leftovers.SettingsCategory)]
    [InlineData("app.ini", "LastExportDir=D:\\Clips\\Out", Leftovers.SettingsCategory)]
    [InlineData("app.json", "{ \"popout_geometry\": \"-1832,63,1753,926\" }", Leftovers.SettingsCategory)]
    [InlineData("p.json", "{ \"timeline\": [ { \"name\": \"my clip.mp4\" } ] }", Leftovers.ProjectCategory)]
    [InlineData("app.json", "{ \"last_import\": \"\" }", null)]
    [InlineData("map.json", "{ \"geometry\": { \"type\": \"Point\" } }", null)]
    [InlineData("app.py", "last_import = \"D:/Clips/Duo\"", null)]
    public void Saved_settings_and_projects_are_recognised(string path, string text, string? category) =>
        Assert.Equal(category, Leftovers.Classify(path, text)?.Category);

    [Fact]
    public async Task A_settings_file_is_removed_whole_from_every_commit_and_stays_on_disk()
    {
        using var repo = new TestRepo { TimeZone = "XXX-2" };
        repo.Write("app.conf", "{ \"last_import\": \"D:/Clips/Duo\" }");
        repo.Write("a.txt", "a");
        repo.Commit("first");
        repo.Write("app.conf", "{ \"last_import\": \"D:/Clips/Other\" }");
        repo.Commit("second");

        var found = (await Scan(repo)).Findings;
        var f = Assert.Single(found, x => x.Category == Leftovers.SettingsCategory);
        Assert.Contains("D:/Clips/Other", f.Snippet);
        Assert.Equal("+0200", Assert.Single(found, x => x.Category == Leftovers.TimeZoneCategory).Value);

        var outcome = await Fixer.ApplyAsync(repo.Info, [f], true, new UndoBatch(), null, CancellationToken.None);
        Assert.Empty(outcome.Errors);
        Assert.Empty(repo.Git("log", "--all", "--format=%h", "--", "app.conf").Trim());
        Assert.Contains("D:/Clips/Other", repo.Read("app.conf"));
        Assert.DoesNotContain("+0200", repo.Git("log", "--format=%ai %ci"));
    }

    [Fact]
    public async Task Time_zone_alone_can_be_cleaned_and_the_moment_stays_the_same()
    {
        using var repo = new TestRepo { TimeZone = "XXX-2" };
        repo.Write("a.txt", "a");
        repo.Commit("first");
        var moment = repo.Git("log", "-1", "--format=%at").Trim();
        var f = Assert.Single((await Scan(repo)).Findings, x => x.Category == Leftovers.TimeZoneCategory);
        Assert.Contains("UTC", f.FixDescription);
        await Fixer.ApplyAsync(repo.Info, [f], true, new UndoBatch(), null, CancellationToken.None);
        Assert.Equal(moment, repo.Git("log", "-1", "--format=%at").Trim());
        Assert.DoesNotContain((await Scan(repo)).Findings, x => x.Category == Leftovers.TimeZoneCategory);
    }

    [Fact]
    public async Task Screen_sized_pictures_and_old_recording_names_are_listed()
    {
        using var repo = new TestRepo();
        repo.WriteBytes("docs/shot.png", Png(1920, 1080));
        repo.WriteBytes("docs/logo.png", Png(300, 200));
        repo.Write("list.md", "best: Meeting with Dana 2026" + "-01-01 14-45-19.mkv\nclip: " + Recording + "\n");
        repo.Commit("first");
        repo.Git("rm", "-q", "list.md");
        repo.Commit("second");
        var found = (await Scan(repo)).Findings;
        var shot = Assert.Single(found, x => x.Category == Leftovers.ScreenshotCategory);
        Assert.Equal("docs/shot.png", shot.RelativePath);
        Assert.False(shot.CanFix);
        var name = Assert.Single(found, x => x.Category == Leftovers.RecordingCategory);
        Assert.DoesNotContain("DVR", name.Value);
        Assert.True(name.InLocalHistory);
        Assert.Equal(Severity.Medium, name.Severity);
    }

    [Fact]
    public async Task The_commit_check_stops_a_settings_file()
    {
        using var repo = new TestRepo();
        repo.Write("app.conf", "{ \"last_import\": \"D:/Clips/Duo\" }");
        repo.Git("add", "-A");
        var r = await Scanner.CheckAsync(repo.Info, Fakes.Id, [], [], ScanContext.Ephemeral(), CancellationToken.None, CheckScope.Staged);
        Assert.Contains(r.Findings, x => x.Category == Leftovers.SettingsCategory);
    }
}
