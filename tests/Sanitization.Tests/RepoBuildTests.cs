using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using RepoBuild;
using Xunit;

namespace Sanitization.Tests;

public sealed class RepoBuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sanitization-repobuild-" + Guid.NewGuid().ToString("N"));
    private readonly string _before = Cli.Root;

    public RepoBuildTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        Write("build/app.json", """{"name":"Demo","version":{"scheme":"short","files":[{"path":"version.txt"}]},"changelog":{"path":"log.md","pending":"[Unreleased]"},"checks":[{"title":"one","run":["cmd"]}]}""");
        Write("version.txt", "26.1.101.0");
        Write("log.md", "## [Unreleased]\n- New\n");
        Write("source.txt", "old");
        Directory.CreateDirectory(Path.Combine(_root, "developer_tools"));
        Write("developer_tools/test-window.json", "old place");
        Cli.Root = _root;
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "Dev User");
        Git("config", "user.email", "dev@example.com");
        Git("config", "core.autocrlf", "false");
        Git("add", "-A");
        Git("commit", "-q", "-m", "start");
    }

    public void Dispose()
    {
        Cli.Root = _before;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AFailedReleaseKeepsWorkSavedDuringTheBuild()
    {
        var (plan, ctx, log) = Begin();
        Release.CommitVersion(plan, ctx, log);
        Write("source.txt", "written while the build ran");
        Release.Undo(plan, ctx.Config, log);
        Assert.Equal(plan.BaseSha, Git("rev-parse", "HEAD"));
        Assert.Equal("26.1.101.0", Read("version.txt"));
        Assert.Equal("written while the build ran", Read("source.txt"));
        Assert.Equal("", Git("tag", "--list"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedReleaseKeepsTheMovedTestWindow(bool committed)
    {
        var (plan, ctx, log) = Begin();
        if (committed) Release.CommitVersion(plan, ctx, log);
        Write("developer_tools/test-window.json", "new place");
        Release.Undo(plan, ctx.Config, log);
        Assert.Equal(plan.BaseSha, Git("rev-parse", "HEAD"));
        Assert.Equal("new place", Read("developer_tools/test-window.json"));
    }

    [Fact]
    public void AFailedReleaseNeverDropsANewerCommit()
    {
        var (plan, ctx, log) = Begin();
        Release.CommitVersion(plan, ctx, log);
        Write("source.txt", "newer");
        Git("commit", "-q", "-am", "newer work");
        var head = Git("rev-parse", "HEAD");
        Release.Undo(plan, ctx.Config, log);
        Assert.Equal(head, Git("rev-parse", "HEAD"));
        Assert.Equal("newer", Read("source.txt"));
    }

    [Fact]
    public void AReleaseThatCannotBeCommittedLeavesNoHalfVersion()
    {
        var (plan, ctx, log) = Begin();
        Write(".git/hooks/pre-commit", "#!/bin/sh\nexit 1\n");
        Assert.Throws<StepFailed>(() => Release.CommitVersion(plan, ctx, log));
        Assert.Equal("26.1.102.0", Read("version.txt"));
        Release.Undo(plan, ctx.Config, log);
        Assert.Equal("26.1.101.0", Read("version.txt"));
        Assert.Equal("", Git("status", "--porcelain"));
        var program = File.ReadAllText(Path.Combine(Source(), "build", "RepoBuild", "Program.cs"));
        var commit = program.IndexOf("Release.CommitVersion(", StringComparison.Ordinal);
        Assert.InRange(program.LastIndexOf("try", commit, StringComparison.Ordinal), commit - 40, commit);
    }

    [Fact]
    public void APushThatArrivedCountsEvenWhenItReportsAnError()
    {
        var (plan, ctx, log) = Begin();
        var remote = Path.Combine(_root, ".git", "remote.git");
        Git("init", "-q", "--bare", remote);
        Git("remote", "add", "origin", remote);
        Release.CommitVersion(plan, ctx, log);
        Git("remote", "set-url", "--push", "origin", Path.Combine(_root, "missing"));
        Assert.False(Release.Push(plan, log));
        Git("push", "-q", remote, "HEAD:main", "refs/tags/" + plan.Tag);
        Assert.True(Release.Push(plan, log));
        Git("commit", "-q", "--allow-empty", "-m", "newer");
        Assert.False(Release.Push(plan, log));
    }

    private static string Checks(params (string Name, string Conclusion)[] runs) =>
        "{\"check_runs\":[" + string.Join(",", runs.Select(r => $$"""{"name":"{{r.Name}}","status":"{{(r.Conclusion == "" ? "queued" : "completed")}}","conclusion":"{{r.Conclusion}}","started_at":"2026-12-31T10:00:00Z"}""")) + "]}";

    private string Commit(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, path))!);
        Write(path, text);
        Git("add", "-A");
        Git("commit", "-q", "-m", path);
        return Git("rev-parse", "HEAD");
    }

    [Theory]
    [InlineData("success", 0)]
    [InlineData("failure", 1)]
    [InlineData("cancelled", 1)]
    [InlineData("skipped", 1)]
    [InlineData("", 1)]
    public void AReleaseAfterATextChangeUsesTheChecksOfTheLastCodeChange(string tests, int problems)
    {
        var code = Commit("source.txt", "new code");
        Commit("docs/guide.md", "words");
        var head = Commit("developer_tools/test-window.json", "moved");
        var found = Release.CiProblems(head, ["Tests"], sha => sha == code ? Checks(("Tests", tests)) : Checks(("Leak check", "success")));
        Assert.Equal(problems, found.Count);
    }

    [Fact]
    public void AReleaseIsBlockedUntilTheTestsOfTheCodeChangeAppear()
    {
        var older = Git("rev-parse", "HEAD");
        Commit("source.txt", "new code");
        var head = Commit("README.md", "words");
        var found = Release.CiProblems(head, ["Tests"], sha => sha == older ? Checks(("Tests", "success")) : Checks(("Leak check", "success")));
        Assert.Contains("has not run", Assert.Single(found));
    }

    [Fact]
    public void ARedCheckOnTheNewestCommitBlocksEvenWhenItIsNotListed() =>
        Assert.Contains("Leak check", Assert.Single(Release.CiProblems(Git("rev-parse", "HEAD"), ["Tests"], _ => Checks(("Tests", "success"), ("Leak check", "failure")))));

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("docs/a/b.md", true)]
    [InlineData("developer_tools/test-window.json", true)]
    [InlineData("docs/ci/ci.yml", false)]
    [InlineData("src/readme.md", false)]
    [InlineData("version.txt", false)]
    public void OnlyTextFilesSkipTheTestsOnGitHub(string path, bool text)
    {
        Assert.Equal(text, Release.IsText(path));
        Assert.Contains("paths-ignore: ['*.md', 'docs/**/*.md', 'developer_tools/test-window.json']", File.ReadAllText(Path.Combine(Source(), "docs", "ci", "ci.yml")));
    }

    [Fact]
    public void TheTestToolIsRefusedWhenOtherAccountsCanChangeIt()
    {
        var (_, ctx, log) = Begin();
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Compiled"));
        Write("Compiled/test-gate.exe", "not a program");
        var ci = Environment.GetEnvironmentVariable("CI");
        var gate = Environment.GetEnvironmentVariable("TESTGATE");
        try
        {
            Environment.SetEnvironmentVariable("CI", null);
            Environment.SetEnvironmentVariable("TESTGATE", null);
            var rules = folder.GetAccessControl();
            rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.Modify, AccessControlType.Allow));
            folder.SetAccessControl(rules);
            var refused = Assert.Throws<BlockedException>(() => global::RepoBuild.TestGate.Run(ctx, log, "BLOCKED"));
            Assert.Contains("Every account on this PC can change", string.Join(" ", refused.Reasons));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CI", ci);
            Environment.SetEnvironmentVariable("TESTGATE", gate);
        }
        Assert.DoesNotContain("GetPathRoot", File.ReadAllText(Path.Combine(Source(), "build", "RepoBuild", "TestGate.cs")));
    }

    private (Plan, Context, Log) Begin()
    {
        var config = Config.Load(_root);
        var ctx = new Context { Root = _root, Config = config, Dev = false, Version = "26.1.102.0" };
        return (new Plan(ctx.Version, "v" + ctx.Version, "main", Git("rev-parse", "HEAD"), ""), ctx, new Log(Path.Combine(_root, ".git", "build.log")));
    }

    private static string Git(params string[] args)
    {
        var (exit, output) = Cli.Git(args);
        Assert.Equal(0, exit);
        return output;
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_root, name), text);

    private string Read(string name) => File.ReadAllText(Path.Combine(_root, name)).Trim();

    private static string Source()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "version.txt"))) root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository not found");
        return root;
    }
}
