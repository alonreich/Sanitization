using System.Text.Json.Nodes;
using Sanitization.Core;
using Xunit;

namespace Sanitization.Tests;

public sealed class RepoRenewerTests : IDisposable
{
    private readonly Dictionary<string, (TestRepo Bare, JsonObject Info, JsonArray Releases)> _hub = [];
    private readonly TestRepo _repo = new();
    private readonly List<string> _calls = [];
    private readonly ProjectInfo _project;
    private string _failOn = "";

    public RepoRenewerTests()
    {
        Create("o/app", "private");
        _repo.Write("a.txt", "a");
        _repo.Commit("first");
        _repo.Git("tag", "v1");
        _repo.Git("remote", "add", "origin", _hub["o/app"].Bare.Path);
        _repo.Git("push", "-q", "origin", "main", "v1");
        _hub["o/app"].Releases.Add(new JsonObject
        {
            ["tag_name"] = "v1", ["name"] = "One", ["body"] = "notes", ["draft"] = false, ["prerelease"] = false,
            ["assets"] = new JsonArray(new JsonObject { ["name"] = "app.zip", ["size"] = 3 }),
        });
        _project = new ProjectInfo { Name = "app", Path = _repo.Path, IsGit = true, GitHub = new GitHubRepoRef("o", "app") };
    }

    public void Dispose()
    {
        _repo.Dispose();
        foreach (var h in _hub.Values) h.Bare.Dispose();
    }

    private void Create(string name, string visibility)
    {
        var bare = new TestRepo(false);
        bare.Git("init", "-q", "--bare", "-b", "main");
        _hub[name] = (bare, new JsonObject
        {
            ["name"] = name.Split('/')[1], ["default_branch"] = "main", ["visibility"] = visibility, ["fork"] = false, ["forks_count"] = 0, ["stargazers_count"] = 0,
            ["has_pages"] = false, ["has_issues"] = true, ["description"] = "An app",
        }, []);
    }

    private Task<ProcessResult> Gh(string[] args, CancellationToken ct)
    {
        var line = string.Join(' ', args);
        _calls.Add(line);
        static Task<ProcessResult> Ok(string s = "") => Task.FromResult(new ProcessResult(0, s, ""));
        static Task<ProcessResult> No() => Task.FromResult(new ProcessResult(1, "", "Not Found"));
        if (_failOn.Length > 0 && line.Contains(_failOn)) return No();
        if (line.StartsWith("repo create ")) { Create(args[2], args[3][2..]); return Ok(); }
        if (line.StartsWith("repo delete ")) { _hub.Remove(args[2], out var gone); gone.Bare.Dispose(); return Ok(); }
        if (line.StartsWith("release download ")) { File.WriteAllText(Path.Combine(args[^1], "app.zip"), "abc"); return Ok(); }
        if (line.StartsWith("release create "))
        {
            var files = args.Skip(3).TakeWhile(a => a != "--repo").Select(f => new FileInfo(f));
            _hub[args[Array.IndexOf(args, "--repo") + 1]].Releases.Add(new JsonObject
            {
                ["tag_name"] = args[2], ["assets"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["size"] = f.Length }).ToArray()),
            });
            return Ok();
        }
        if (line.StartsWith("api -X PATCH repos/"))
        {
            var key = args[3]["repos/".Length..];
            if (!_hub.TryGetValue(key, out var found)) return No();
            if (args[^1].StartsWith("name=")) { _hub.Remove(key); found.Info["name"] = args[^1][5..]; _hub["o/" + args[^1][5..]] = found; }
            return Ok();
        }
        var parts = args[1].Split('?')[0].Split('/');
        if (!_hub.TryGetValue(parts[1] + "/" + parts[2], out var hub)) return No();
        if (parts.Length == 3) return Ok(args.Length > 2 ? hub.Info["name"]!.ToString() : hub.Info.ToJsonString());
        if (args[1].Contains("/releases/latest")) return Ok("v1\n");
        if (parts[3] == "releases") return Ok(hub.Releases.ToJsonString());
        if (parts[3] == "rulesets" && hub.Info["visibility"]!.ToString() == "private")
            return Task.FromResult(new ProcessResult(1, "", "gh: Upgrade to GitHub Pro or make this repository public to enable this feature. (HTTP 403)"));
        if (parts[3] == "issues" && hub.Info["open"] is { } n) return Ok(n + "\n");
        return parts[3] == "vulnerability-alerts" ? No() : Ok();
    }

    private RepoRenewer Renewer() => new(Gh, r => _hub.TryGetValue(r.FullName, out var h) ? h.Bare.Path : Path.Combine(_repo.Path, "missing"));

    [Theory]
    [InlineData("private")]
    [InlineData("public")]
    public async Task The_clean_copy_takes_the_name_and_no_visibility_changes(string visibility)
    {
        _hub["o/app"].Info["visibility"] = visibility;
        var oldBare = _hub["o/app"].Bare;
        var r = await Renewer().RunAsync(_project, CancellationToken.None);
        Assert.True(r.Ok, string.Join("\n", r.Log));
        Assert.Equal("o/app" + RepoRenewer.OldSuffix, r.OldRepo);
        Assert.Equal(2, _hub.Count);
        Assert.NotSame(oldBare, _hub["o/app"].Bare);
        Assert.Equal(visibility, _hub["o/app"].Info["visibility"]!.ToString());
        Assert.Equal(visibility, _hub[r.OldRepo].Info["visibility"]!.ToString());
        Assert.Equal(_repo.Git("rev-parse", "HEAD"), _hub["o/app"].Bare.Git("rev-parse", "main"));
        Assert.Single(_hub["o/app"].Releases);
        Assert.DoesNotContain(_calls, c => c.Contains("delete", StringComparison.Ordinal) && !c.Contains(RepoRenewer.OldSuffix));
    }

    [Theory]
    [InlineData("stargazers_count", "star")]
    [InlineData("forks_count", "fork")]
    [InlineData("open", "issue")]
    public async Task It_refuses_when_something_would_be_lost_for_good(string field, string word)
    {
        _hub["o/app"].Info[field] = 2;
        var r = await Renewer().RunAsync(_project, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains(r.Log, l => l.Contains(word));
        Assert.Single(_hub);
    }

    [Fact]
    public async Task The_old_copy_is_deleted_only_when_the_clean_one_has_everything()
    {
        Assert.False((await Renewer().DeleteOldAsync(_project, CancellationToken.None)).Ok);
        Assert.True((await Renewer().RunAsync(_project, CancellationToken.None)).Ok);
        var releases = _hub["o/app"].Releases;
        var kept = releases[0]!.DeepClone();
        releases.Clear();
        Assert.False((await Renewer().DeleteOldAsync(_project, CancellationToken.None)).Ok);
        Assert.Equal(2, _hub.Count);
        releases.Add(kept);
        Assert.True((await Renewer().DeleteOldAsync(_project, CancellationToken.None)).Ok);
        Assert.Equal("o/app", Assert.Single(_hub).Key);
    }

    [Fact]
    public async Task An_unfinished_clean_copy_is_used_and_any_other_one_is_refused()
    {
        Create("o/app" + RepoRenewer.NewSuffix, "private");
        Assert.True((await Renewer().PlanAsync(_project, CancellationToken.None)).Ready);
        _hub["o/app" + RepoRenewer.NewSuffix].Info["visibility"] = "public";
        Assert.False((await Renewer().PlanAsync(_project, CancellationToken.None)).Ready);
        _hub["o/app" + RepoRenewer.NewSuffix].Info["visibility"] = "private";
        _repo.Git("push", "-q", _hub["o/app" + RepoRenewer.NewSuffix].Bare.Path, "main", "main:refs/heads/dependabot/nuget/x");
        Assert.True((await Renewer().PlanAsync(_project, CancellationToken.None)).Ready);
        _repo.Git("push", "-q", _hub["o/app" + RepoRenewer.NewSuffix].Bare.Path, "main:refs/heads/other");
        Assert.False((await Renewer().PlanAsync(_project, CancellationToken.None)).Ready);
    }

    [Fact]
    public async Task A_tag_on_old_commits_moves_to_the_same_commit_in_the_clean_history()
    {
        var old = _repo.Git("rev-parse", "v1").Trim();
        _repo.Git("commit", "-q", "--amend", "--allow-empty", "--no-edit", "--author", "Other <other@example.com>");
        var clean = _repo.Git("rev-parse", "main").Trim();
        Assert.NotEqual(old, clean);
        _repo.Git("push", "-q", "--force", "origin", "main");

        var r = await Renewer().RunAsync(_project, CancellationToken.None);
        Assert.True(r.Ok, string.Join("\n", r.Log));
        Assert.Equal(clean, _hub["o/app"].Bare.Git("rev-parse", "v1").Trim());
        Assert.DoesNotContain(old, _hub["o/app"].Bare.Git("rev-list", "--all"));
        Assert.Equal(clean, _repo.Git("rev-parse", "v1").Trim());
    }

    [Fact]
    public async Task A_tag_on_old_commits_without_a_clean_twin_stops_everything()
    {
        _repo.Git("commit", "-q", "--amend", "--allow-empty", "-m", "another text");
        _repo.Git("push", "-q", "--force", "origin", "main");
        Assert.Contains((await Renewer().PlanAsync(_project, CancellationToken.None)).Blocks, b => b.Contains("v1"));
    }

    [Fact]
    public async Task It_refuses_while_this_PC_and_GitHub_differ()
    {
        _repo.Write("b.txt", "b");
        _repo.Commit("not pushed");
        Assert.Contains((await Renewer().PlanAsync(_project, CancellationToken.None)).Blocks, b => b.Contains("differ"));
    }

    [Fact]
    public async Task A_failed_copy_never_touches_the_old_repository()
    {
        _failOn = "release create";
        var r = await Renewer().RunAsync(_project, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal("app", _hub["o/app"].Info["name"]!.ToString());
        Assert.DoesNotContain(_calls, c => c.Contains("name=app"));
    }

    [Fact]
    public async Task The_old_repository_gets_its_name_back_when_the_swap_fails()
    {
        _failOn = RepoRenewer.NewSuffix + " -f name=";
        var bare = _hub["o/app"].Bare;
        Assert.False((await Renewer().RunAsync(_project, CancellationToken.None)).Ok);
        Assert.Same(bare, _hub["o/app"].Bare);
    }
}
