using System.Text.Json;

namespace Sanitization.Core;

public sealed record RenewPlan(bool Ready, IReadOnlyList<string> Blocks, IReadOnlyList<string> Lost, IReadOnlyList<string> Keeps, bool IsPublic);

public sealed record RenewResult(bool Ok, string OldRepo, IReadOnlyList<string> Log);

public sealed class RepoRenewer(Func<string[], CancellationToken, Task<ProcessResult>>? gh = null, Func<GitHubRepoRef, string>? url = null)
{
    public const string OldSuffix = "-old-to-delete";
    public const string NewSuffix = "-clean-copy";
    private readonly Func<string[], CancellationToken, Task<ProcessResult>> _gh = gh ?? ((args, ct) => Proc.RunAsync("gh", null, args, ct));
    private readonly Func<GitHubRepoRef, string> _url = url ?? (r => r.Url + ".git");
    private readonly List<string> _log = [];

    private sealed record Release(string Tag, string Title, string Body, bool Draft, bool Prerelease, IReadOnlyList<string> Assets);

    public async Task<RenewPlan> PlanAsync(ProjectInfo p, CancellationToken ct)
    {
        var blocks = new List<string>();
        var lost = new List<string>();
        var keeps = new List<string>();
        if (p.GitHub is not { } repo) return new RenewPlan(false, ["not a GitHub repository"], [], [], false);
        using var info = await JsonAsync($"repos/{repo.FullName}", ct);
        var root = info.RootElement;
        if (!root.GetProperty("name").GetString()!.Equals(repo.Name, StringComparison.Ordinal))
            blocks.Add($"GitHub calls it {root.GetProperty("name").GetString()}: correct the origin address first");
        var branch = Text(root, "default_branch");
        var isPublic = Text(root, "visibility") == "public";
        if (Flag(root, "fork")) blocks.Add("it is a fork: the old commits also live in the parent repository");
        if (Number(root, "forks_count") > 0) blocks.Add($"{Number(root, "forks_count")} fork(s) exist: old commits live on in them");
        if (Number(root, "stargazers_count") > 0) blocks.Add($"{Number(root, "stargazers_count")} star(s) would be lost");
        if (Flag(root, "has_pages")) blocks.Add("it has a GitHub Pages site");
        foreach (var (what, path, filter) in new[]
                 {
                     ("issue(s)", $"repos/{repo.FullName}/issues?state=all&per_page=100", ".[] | select(.pull_request == null) | .number"),
                     ("Actions secret(s)", $"repos/{repo.FullName}/actions/secrets", ".secrets[].name"),
                     ("Actions variable(s)", $"repos/{repo.FullName}/actions/variables", ".variables[].name"),
                     ("webhook(s)", $"repos/{repo.FullName}/hooks", ".[].id"),
                     ("deploy key(s)", $"repos/{repo.FullName}/keys", ".[].id"),
                     ("other collaborator(s)", $"repos/{repo.FullName}/collaborators", $".[] | select(.login != \"{repo.Owner}\") | .login"),
                 })
        {
            var count = (await LinesAsync(path, filter, ct)).Count;
            if (count > 0) blocks.Add($"{count} {what} cannot be copied");
        }
        foreach (var suffix in new[] { OldSuffix, NewSuffix })
            if (await ExistsAsync(new GitHubRepoRef(repo.Owner, repo.Name + suffix), ct)
                && !(suffix == NewSuffix && await IsUnfinishedAsync(p.Path, repo, new GitHubRepoRef(repo.Owner, repo.Name + suffix), isPublic, ct)))
                blocks.Add($"{repo.Name}{suffix} already exists on GitHub: finish or delete it first");

        var pulls = (await LinesAsync($"repos/{repo.FullName}/pulls?state=all&per_page=100", ".[].number", ct)).Count;
        if (pulls > 0) lost.Add($"{pulls} pull request(s)");
        var releases = await ReleasesAsync(repo, ct);
        if (releases.Count > 0) lost.Add("the dates and download counts of the releases");
        keeps.Add($"branch {branch}");
        if (releases.Count > 0) keeps.Add($"{releases.Count} release(s) with {releases.Sum(r => r.Assets.Count)} file(s)");

        var remote = await TipsAsync(p.Path, repo, ct);
        var local = await LocalTipsAsync(p.Path, ct);
        if (!remote.TryGetValue("refs/heads/" + branch, out var tip)) blocks.Add($"branch {branch} is not on GitHub");
        else if (!local.TryGetValue("refs/heads/" + branch, out var here) || here != tip) blocks.Add($"{branch} here and on GitHub differ: push or pull first");
        foreach (var (name, sha) in remote.Where(r => r.Key.StartsWith("refs/tags/", StringComparison.Ordinal)))
            if (!local.TryGetValue(name, out var mine) || mine != sha) blocks.Add($"{name} here and on GitHub differ");
        if (blocks.Count == 0)
            foreach (var (name, moved) in await MovedTagsAsync(p.Path, remote, branch, ct))
                if (moved.Length == 0) blocks.Add($"{name} holds commits that are not in {branch}, and {branch} has no copy of its commit");
                else keeps.Add($"{name["refs/tags/".Length..]}, moved from the old commits to the same commit in {branch} ({moved[..10]})");
        foreach (var name in remote.Keys.Where(n => n.StartsWith("refs/heads/", StringComparison.Ordinal) && n != "refs/heads/" + branch))
            if (name.StartsWith("refs/heads/dependabot/", StringComparison.Ordinal)) lost.Add($"{name["refs/heads/".Length..]} (the update bot makes it again)");
            else blocks.Add($"{name} is a second branch on GitHub: merge or delete it first");
        foreach (var r in releases.Where(r => !r.Draft && !remote.ContainsKey("refs/tags/" + r.Tag))) blocks.Add($"release {r.Tag} has no tag");
        return new RenewPlan(blocks.Count == 0, blocks, lost, keeps, isPublic);
    }

    public async Task<RenewResult> RunAsync(ProjectInfo p, CancellationToken ct)
    {
        var plan = await PlanAsync(p, ct);
        if (!plan.Ready || p.GitHub is not { } repo) return new RenewResult(false, "", plan.Blocks);
        var fresh = new GitHubRepoRef(repo.Owner, repo.Name + NewSuffix);
        var old = new GitHubRepoRef(repo.Owner, repo.Name + OldSuffix);
        var temp = Path.Combine(Path.GetTempPath(), "sanitization-renew-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var info = await JsonAsync($"repos/{repo.FullName}", ct);
            var root = info.RootElement;
            var branch = Text(root, "default_branch");
            var releases = await ReleasesAsync(repo, ct);
            var latest = (await _gh(["api", $"repos/{repo.FullName}/releases/latest", "--jq", ".tag_name"], ct)) is { Ok: true } l ? l.StdOut.Trim() : "";
            for (var i = 0; i < releases.Count; i++)
            {
                var folder = Directory.CreateDirectory(Path.Combine(temp, i.ToString())).FullName;
                if (releases[i].Assets.Count == 0) continue;
                await MustAsync(ct, "release", "download", releases[i].Tag, "--repo", repo.FullName, "--dir", folder);
                if (Directory.GetFiles(folder).Length != releases[i].Assets.Count) throw new InvalidOperationException($"not every file of release {releases[i].Tag} was downloaded");
            }
            var rules = new List<string>();
            var listed = await _gh(["api", $"repos/{repo.FullName}/rulesets", "--jq", ".[].id"], ct);
            var notInPlan = !plan.IsPublic && listed.StdErr.Contains("Upgrade to GitHub", StringComparison.Ordinal);
            if (!listed.Ok && !notInPlan) throw new InvalidOperationException("GitHub did not list the rulesets: " + listed.StdErr.Trim());
            foreach (var id in listed.Ok ? listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [])
            {
                var file = Path.Combine(temp, $"ruleset-{id}.json");
                await File.WriteAllTextAsync(file, await MustAsync(ct, "api", $"repos/{repo.FullName}/rulesets/{id}", "--jq", "{name,target,enforcement,conditions,rules,bypass_actors}"), ct);
                rules.Add(file);
            }

            var largeFiles = (await Git.TryOutAsync(p.Path, ct, "lfs", "ls-files", "--all", "--name-only")).Trim().Length > 0;
            if (largeFiles) await PushAsync(p.Path, ct, "lfs", "fetch", "--all", "origin");
            if (!await ExistsAsync(fresh, ct)) await MustAsync(ct, "repo", "create", fresh.FullName, plan.IsPublic ? "--public" : "--private", "--description", Text(root, "description"));
            _log.Add($"made {fresh.FullName}");
            var tags = (await TipsAsync(p.Path, repo, ct)).Where(t => t.Key.StartsWith("refs/tags/", StringComparison.Ordinal)).Select(t => t.Key).ToList();
            var heads = "refs/heads/" + branch;
            var moved = await MovedTagsAsync(p.Path, await TipsAsync(p.Path, repo, ct), branch, ct);
            if (largeFiles)
                await PushAsync(p.Path, ct, ["lfs", "push", "--all", _url(fresh), .. tags.Except(moved.Keys).Prepend(heads)]);
            await PushAsync(p.Path, ct, "push", _url(fresh), $"{heads}:{heads}");
            if (tags.Count > 0) await PushAsync(p.Path, ct, ["push", _url(fresh), .. tags.Select(t => $"{moved.GetValueOrDefault(t, t)}:{t}")]);
            _log.Add($"uploaded {branch} and {tags.Count} tag(s)");

            for (var i = releases.Count - 1; i >= 0; i--)
            {
                var r = releases[i];
                var notes = Path.Combine(temp, $"notes-{i}.md");
                await File.WriteAllTextAsync(notes, r.Body, ct);
                List<string> args = ["release", "create", r.Tag, .. Directory.GetFiles(Path.Combine(temp, i.ToString())), "--repo", fresh.FullName, "--title", r.Title, "--notes-file", notes,
                    "--latest=" + (r.Tag == latest ? "true" : "false")];
                if (r.Draft) args.Add("--draft"); else args.Add("--verify-tag");
                if (r.Prerelease) args.Add("--prerelease");
                await MustAsync(ct, [.. args]);
            }
            if (releases.Count > 0) _log.Add($"copied {releases.Count} release(s)");
            foreach (var file in rules) await MustAsync(ct, "api", "-X", "POST", $"repos/{fresh.FullName}/rulesets", "--input", file);
            await MustAsync(ct, "api", "-X", "PATCH", $"repos/{fresh.FullName}", "-F", $"has_issues={Lower(root, "has_issues")}", "-F", $"has_wiki={Lower(root, "has_wiki")}",
                "-F", $"has_projects={Lower(root, "has_projects")}", "-f", "homepage=" + Text(root, "homepage"), "-f", "default_branch=" + branch);
            var topics = root.TryGetProperty("topics", out var t2) && t2.ValueKind == JsonValueKind.Array ? t2.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
            if (topics.Count > 0) await MustAsync(ct, ["repo", "edit", fresh.FullName, .. topics.SelectMany(t => new[] { "--add-topic", t })]);
            if ((await _gh(["api", $"repos/{repo.FullName}/vulnerability-alerts"], ct)).Ok) await MustAsync(ct, "api", "-X", "PUT", $"repos/{fresh.FullName}/vulnerability-alerts");

            await VerifyAsync(p, repo, fresh, branch, releases, moved, ct);
            await MustAsync(ct, "api", "-X", "PATCH", $"repos/{repo.FullName}", "-f", "name=" + old.Name);
            _log.Add($"renamed the old one to {old.Name}");
            var swapped = await _gh(["api", "-X", "PATCH", $"repos/{fresh.FullName}", "-f", "name=" + repo.Name], ct);
            if (!swapped.Ok)
            {
                await MustAsync(ct, "api", "-X", "PATCH", $"repos/{old.FullName}", "-f", "name=" + repo.Name);
                throw new InvalidOperationException("the clean copy could not take the name, so the old one got it back: " + swapped.StdErr.Trim());
            }
            _log.Add($"{repo.FullName} is now the clean copy");
            await Git.RunAsync(p.Path, ct, "fetch", "--prune", "origin");
            if (moved.Count > 0) await Git.RunAsync(p.Path, ct, ["fetch", "--force", "origin", .. moved.Keys.Select(t => $"+{t}:{t}")]);
            return new RenewResult(true, old.FullName, _log);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or JsonException)
        {
            _log.Add("stopped: " + e.Message);
            return new RenewResult(false, "", _log);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<(bool Ok, string Message)> DeleteOldAsync(ProjectInfo p, CancellationToken ct)
    {
        if (p.GitHub is not { } repo) return (false, "not a GitHub repository");
        var old = new GitHubRepoRef(repo.Owner, repo.Name + OldSuffix);
        try
        {
            using var was = await JsonAsync($"repos/{old.FullName}", ct);
            using var now = await JsonAsync($"repos/{repo.FullName}", ct);
            if (Text(was.RootElement, "name") != old.Name) return (false, $"{old.FullName} does not exist");
            if (Text(now.RootElement, "name") != repo.Name) return (false, $"{repo.FullName} does not exist: nothing deleted");
            var branch = Text(now.RootElement, "default_branch");
            var tips = await TipsAsync(p.Path, repo, ct);
            foreach (var name in (await TipsAsync(p.Path, old, ct)).Keys.Where(t => t.StartsWith("refs/tags/", StringComparison.Ordinal)))
                if (!tips.ContainsKey(name)) return (false, $"{name} is missing in {repo.FullName}: nothing deleted");
            if (!tips.TryGetValue("refs/heads/" + branch, out var tip) || !(await LocalTipsAsync(p.Path, ct)).ContainsValue(tip)) return (false, $"{branch} differs from this PC: nothing deleted");
            var copied = (await ReleasesAsync(repo, ct)).Select(r => r.Tag).ToHashSet(StringComparer.Ordinal);
            if ((await ReleasesAsync(old, ct)).FirstOrDefault(r => !copied.Contains(r.Tag)) is { } missing) return (false, $"release {missing.Tag} is missing in {repo.FullName}: nothing deleted");
            var r = await _gh(["repo", "delete", old.FullName, "--yes"], ct);
            return r.Ok ? (true, $"deleted {old.FullName}") : (false, r.StdErr.Contains("delete_repo", StringComparison.Ordinal)
                ? "GitHub needs your permission first: run  gh auth refresh -h github.com -s delete_repo"
                : r.StdErr.Trim());
        }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    private async Task VerifyAsync(ProjectInfo p, GitHubRepoRef repo, GitHubRepoRef fresh, string branch, List<Release> releases, Dictionary<string, string> moved, CancellationToken ct)
    {
        var before = await TipsAsync(p.Path, repo, ct);
        var after = await TipsAsync(p.Path, fresh, ct);
        foreach (var (name, sha) in before.Where(t => t.Key == "refs/heads/" + branch || t.Key.StartsWith("refs/tags/", StringComparison.Ordinal)))
            if (!after.TryGetValue(name, out var got) || got != moved.GetValueOrDefault(name, sha)) throw new InvalidOperationException($"{name} did not arrive in the clean copy");
        var copied = await ReleasesAsync(fresh, ct);
        foreach (var r in releases)
            if (copied.FirstOrDefault(c => c.Tag == r.Tag) is not { } c || !c.Assets.Order().SequenceEqual(r.Assets.Order())) throw new InvalidOperationException($"release {r.Tag} did not arrive complete");
        _log.Add("checked: branch, tags and release files are the same in the clean copy");
    }

    private async Task<bool> ExistsAsync(GitHubRepoRef repo, CancellationToken ct) =>
        await _gh(["api", $"repos/{repo.FullName}", "--jq", ".name"], ct) is { Ok: true } r && r.StdOut.Trim() == repo.Name;

    private async Task<bool> IsUnfinishedAsync(string path, GitHubRepoRef repo, GitHubRepoRef copy, bool isPublic, CancellationToken ct)
    {
        using var info = await JsonAsync($"repos/{copy.FullName}", ct);
        if (Text(info.RootElement, "visibility") == "public" != isPublic || (await ReleasesAsync(copy, ct)).Count > 0) return false;
        var tips = await TipsAsync(path, repo, ct);
        return (await TipsAsync(path, copy, ct)).All(t => t.Key.StartsWith("refs/heads/dependabot/", StringComparison.Ordinal) || tips.TryGetValue(t.Key, out var sha) && sha == t.Value);
    }

    private static async Task<Dictionary<string, string>> MovedTagsAsync(string path, Dictionary<string, string> remote, string branch, CancellationToken ct)
    {
        var moved = new Dictionary<string, string>(StringComparer.Ordinal);
        var head = "refs/heads/" + branch;
        string[] lines = [];
        foreach (var tag in remote.Keys.Where(t => t.StartsWith("refs/tags/", StringComparison.Ordinal)))
        {
            if ((await Git.RunAsync(path, ct, "merge-base", "--is-ancestor", tag + "^{commit}", head)).Ok) continue;
            if (lines.Length == 0) lines = (await Git.OutAsync(path, ct, "log", "--format=%H %at %s", head)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var wanted = (await Git.OutAsync(path, ct, "log", "-1", "--format=%at %s", tag)).Trim();
            var same = lines.Where(l => l[41..].Trim() == wanted).ToList();
            moved[tag] = same.Count == 1 ? same[0][..40] : "";
        }
        return moved;
    }

    private async Task<List<Release>> ReleasesAsync(GitHubRepoRef repo, CancellationToken ct)
    {
        using var doc = await JsonAsync($"repos/{repo.FullName}/releases?per_page=100", ct);
        return doc.RootElement.EnumerateArray().Select(r => new Release(Text(r, "tag_name"), Text(r, "name"), Text(r, "body"), Flag(r, "draft"), Flag(r, "prerelease"),
            r.GetProperty("assets").EnumerateArray().Select(a => $"{Text(a, "name")}:{Number(a, "size")}").ToList())).ToList();
    }

    private async Task<Dictionary<string, string>> TipsAsync(string path, GitHubRepoRef repo, CancellationToken ct)
    {
        var r = await Git.RunAsync(path, ct, "ls-remote", "--refs", _url(repo), "refs/heads/*", "refs/tags/*");
        if (!r.Ok) throw new InvalidOperationException("GitHub did not list the branches: " + r.StdErr.Trim());
        return Tips(r.StdOut, '\t');
    }

    private static async Task<Dictionary<string, string>> LocalTipsAsync(string path, CancellationToken ct) =>
        Tips(await Git.OutAsync(path, ct, "for-each-ref", "--format=%(objectname) %(refname)", "refs/heads", "refs/tags"), ' ');

    private static Dictionary<string, string> Tips(string text, char separator) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Trim().Split(separator, 2)).Where(x => x.Length == 2).ToDictionary(x => x[1], x => x[0], StringComparer.Ordinal);

    private static async Task PushAsync(string path, CancellationToken ct, params string[] args)
    {
        var r = await Git.RunAsync(path, ct, args);
        if (!r.Ok) throw new InvalidOperationException($"git {args[0]} failed: " + (r.StdOut + "\n" + r.StdErr).Trim());
    }

    private async Task<List<string>> LinesAsync(string path, string filter, CancellationToken ct) =>
        (await MustAsync(ct, "api", path, "--paginate", "--jq", filter)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private async Task<JsonDocument> JsonAsync(string path, CancellationToken ct) => JsonDocument.Parse(await MustAsync(ct, "api", path));

    private async Task<string> MustAsync(CancellationToken ct, params string[] args)
    {
        var r = await _gh(args, ct);
        return r.Ok ? r.StdOut : throw new InvalidOperationException($"gh {string.Join(' ', args.Take(4))}: {r.StdErr.Trim()}");
    }

    private static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static string Lower(JsonElement e, string name) => Flag(e, name) ? "true" : "false";
    private static long Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
