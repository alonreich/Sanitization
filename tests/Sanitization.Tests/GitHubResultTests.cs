using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sanitization.TestGate;
using Xunit;

namespace Sanitization.Tests;

public sealed class GitHubResultTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private static string Run(string name, string status, string conclusion, int id = 1) =>
        $$"""{"databaseId":{{id}},"workflowName":"{{name}}","status":"{{status}}","conclusion":"{{conclusion}}","url":"https://example.com/{{id}}"}""";

    private static (int Code, string Text) Ask(string[] answers, bool pushed = true, string log = "", TimeSpan? limit = null)
    {
        var left = new Queue<string>(answers);
        var text = new StringWriter();
        var code = new GitHubResult(".", text, limit ?? TimeSpan.FromSeconds(20))
        {
            Every = TimeSpan.FromMilliseconds(1),
            Appear = TimeSpan.Zero,
            Run = (file, args) => (file, args[0], args.ElementAtOrDefault(1)) switch
            {
                ("git", "rev-parse", _) => (0, Sha),
                ("git", _, _) => (pushed ? 0 : 1, ""),
                (_, _, "view") => (0, log),
                _ => (0, "[" + (left.Count > 1 ? left.Dequeue() : left.Peek()) + "]"),
            },
        }.Wait();
        return (code, text.ToString());
    }

    [Fact]
    public void It_waits_until_every_check_is_done()
    {
        var (code, text) = Ask([Run("CI", "in_progress", ""), Run("CI", "completed", "success") + "," + Run("Leak check", "completed", "success", 2)]);
        Assert.Equal(0, code);
        Assert.Contains("GREEN", text);
        Assert.Contains("Leak check", text);
    }

    [Fact]
    public void A_red_check_names_the_test_that_failed()
    {
        var log = "Build\tTest\t2026-12-31T22:00:00.1234567Z [xUnit.net 00:00:12.71]     Demo.Tests.Opens [FAIL]\nBuild\tTest\t2026-12-31T22:00:00.1234567Z fine\nBuild\tTest\t2026-12-31T22:00:01.1234567Z ##[error]Process completed with exit code 1.";
        var (code, text) = Ask([Run("CI", "completed", "failure")], log: log);
        Assert.Equal(1, code);
        Assert.Contains("Demo.Tests.Opens", text);
        Assert.Contains("NOT finished", text);
        Assert.DoesNotContain("fine", text);
        Assert.DoesNotContain("exit code 1", text);
    }

    [Fact]
    public void The_newest_run_of_a_check_counts() =>
        Assert.Equal(0, Ask([Run("CI", "completed", "failure", 1) + "," + Run("CI", "completed", "success", 2)]).Code);

    [Fact]
    public void A_cancelled_check_is_not_green() => Assert.Equal(1, Ask([Run("CI", "completed", "cancelled")]).Code);

    [Fact]
    public void A_commit_that_is_not_pushed_is_an_error() => Assert.Equal(2, Ask([Run("CI", "completed", "success")], pushed: false).Code);

    [Fact]
    public void Still_running_at_the_limit_is_not_a_pass()
    {
        var (code, text) = Ask([Run("CI", "queued", "")], limit: TimeSpan.Zero);
        Assert.Equal(5, code);
        Assert.Contains("CI", text);
    }
}
