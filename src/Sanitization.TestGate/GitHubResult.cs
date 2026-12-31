using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sanitization.TestGate;

public sealed partial class GitHubResult(string root, TextWriter output, TimeSpan limit)
{
    private sealed record Check(long Id, string Name, string Status, string Conclusion, string Url);

    public Func<string, string[], (int Exit, string Out)>? Run { get; init; }

    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan Appear { get; init; } = TimeSpan.FromSeconds(30);

    public int Wait()
    {
        var (code, sha) = Call("git", "rev-parse", "HEAD");
        if (code != 0) return Fail("this folder is not a git repository with a commit");
        if (Call("git", "merge-base", "--is-ancestor", "HEAD", "@{upstream}").Exit != 0) return Fail("the newest commit is not pushed yet. Push first");
        var clock = Stopwatch.StartNew();
        var misses = 0;
        while (true)
        {
            var checks = Read(sha);
            misses = checks is null ? misses + 1 : 0;
            if (misses >= 3) return Fail("GitHub could not be read (is gh installed and signed in? is there a network?)");
            if (checks is not null && clock.Elapsed >= Appear)
            {
                if (checks.Count == 0) return Fail("GitHub started no checks for this commit");
                if (checks.All(c => c.Status == "completed")) return Report(sha, checks);
            }
            if (clock.Elapsed >= limit)
            {
                var open = checks?.Where(c => c.Status != "completed").Select(c => c.Name) ?? [];
                output.WriteLine($"WAITING  GitHub is still checking {sha[..Math.Min(8, sha.Length)]}: {string.Join(", ", open)}. Run \"developer_tools\\Run_Tests.cmd github\" again later. Do not call the task finished yet.");
                return Exit.Waiting;
            }
            Thread.Sleep(Every);
        }
    }

    private int Report(string sha, List<Check> checks)
    {
        var bad = checks.Where(c => c.Conclusion is not ("success" or "skipped" or "neutral")).ToList();
        foreach (var c in checks) output.WriteLine($"{(bad.Contains(c) ? "FAILED  " : "OK      ")} {c.Name}{(bad.Contains(c) ? $" ({c.Conclusion}) {c.Url}" : "")}");
        foreach (var c in bad)
        {
            if (c.Conclusion == "cancelled") { output.WriteLine("           cancelled, usually because a newer push replaced it: check the newest commit"); continue; }
            foreach (var line in Reasons(Call("gh", "run", "view", c.Id.ToString(), "--log-failed").Out)) output.WriteLine("           " + line);
        }
        output.WriteLine(bad.Count == 0
            ? $"GITHUB   GREEN: every check of {sha[..Math.Min(8, sha.Length)]} passed"
            : $"GITHUB   RED: {bad.Count} of {checks.Count} checks of {sha[..Math.Min(8, sha.Length)]} did not pass. FOR AI AGENTS: the task is NOT finished. Fix the cause and push again, or tell the user.");
        return bad.Count == 0 ? Exit.Passed : Exit.Failed;
    }

    public static List<string> Reasons(string log)
    {
        var lines = log.Split('\n')
            .Select(l => Prefix().Replace(Colour().Replace(l.TrimEnd('\r'), ""), "").Trim())
            .Where(l => Telling().IsMatch(l) && !l.Contains("Process completed with exit code", StringComparison.Ordinal))
            .Select(l => l.Length > 300 ? l[..300] : l).Distinct().ToList();
        return lines.Count <= 15 ? lines : [.. lines.Take(15), $"... and {lines.Count - 15} more"];
    }

    private List<Check>? Read(string sha)
    {
        var (code, json) = Call("gh", "run", "list", "-c", sha, "-L", "50", "--json", "databaseId,workflowName,status,conclusion,url");
        if (code != 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return [.. doc.RootElement.EnumerateArray()
                .Select(r => new Check(r.GetProperty("databaseId").GetInt64(), r.GetProperty("workflowName").GetString() ?? "", r.GetProperty("status").GetString() ?? "", r.GetProperty("conclusion").GetString() ?? "", r.GetProperty("url").GetString() ?? ""))
                .GroupBy(c => c.Name).Select(g => g.MaxBy(c => c.Id)!)];
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private int Fail(string why)
    {
        output.WriteLine("ERROR    " + why);
        return Exit.Error;
    }

    private (int Exit, string Out) Call(string file, params string[] args)
    {
        if (Run is not null) return Run(file, args);
        var info = new ProcessStartInfo(file) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in args) info.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(info)!;
            var errors = p.StandardError.ReadToEndAsync();
            var text = p.StandardOutput.ReadToEnd();
            errors.Wait();
            p.WaitForExit();
            return (p.ExitCode, text.Trim());
        }
        catch (Win32Exception) { return (-1, ""); }
    }

    [GeneratedRegex(@"^[^\t]*\t[^\t]*\t\uFEFF?\d{4}-\d\d-\d\dT[\d:.]+Z ?")]
    private static partial Regex Prefix();

    [GeneratedRegex(@"\x1B\[[0-9;]*m")]
    private static partial Regex Colour();

    [GeneratedRegex(@"\[FAIL\]|^##\[error\]|^\s*Failed \S|\berror [A-Z]{2,}\d+|^FAIL(ED)?\b|^Error:")]
    private static partial Regex Telling();
}
