using System.Text;
using System.Text.RegularExpressions;

namespace Sanitization.Core;

public sealed record GitHubLeftovers(IReadOnlyList<string> Shas, string FetchUrl, bool IsPublic);

internal static partial class Leftovers
{
    public const string CacheCategory = "App leftover (cache, preview picture or autosave)";
    public const string SettingsCategory = "Saved personal settings of an app";
    public const string ProjectCategory = "Saved project that names your files";
    public const string RecordingCategory = "Recording name with date and time";
    public const string FolderCategory = "A folder path on someone's disk";
    public const string ScreenshotCategory = "Full-screen picture (look at it yourself)";
    public const string OldCommitsCategory = "Old commits GitHub still shows";
    public const string TimeZoneCategory = "Time zone in commit dates";
    public const string Origin = "github-old-commits";

    public const string CacheWhy = "Apps write these while you use them. They can show your screen, your videos or your work, and they are never needed in git.";
    public const string SettingsWhy = "The app saved this while you used it: your folders, recent files or window places. Keep the file on your PC and out of git.";
    public const string ProjectWhy = "A project you saved in the app. It lists the names of your own files and often when you worked on them.";
    public const string RecordingWhy = "The name of one of your recordings or screenshots. It shows what you recorded and exactly when.";
    public const string ScreenshotWhy = "As big as a whole screen, so it may show names, messages or other windows. Text in it was searched, but small or stylised text can be missed.";
    public const string TimeZoneWhy = "Every commit shows the clock offset of the PC it was made on, which narrows down where you live. A history clean-up changes it to UTC.";

    [GeneratedRegex(@"(?i)(?:^|/)(?:\.?cache|waveforms?|autosaves?)/.*\.(?:png|jpe?g|webp|bmp|gif|wav|mp3|m4a|mp4|mkv|mov|avi|webm|json|db|sqlite3?|dat|bin)$|(?:^|/)(?:thumbnails?|thumbs)/[^/]*[0-9a-f]{8}[^/]*\.(?:png|jpe?g|webp|bmp)$")]
    internal static partial Regex CachePath();

    [GeneratedRegex(@"(?i)(?<!\d)20\d{2}([.-]?)(?:0[1-9]|1[0-2])\1(?:0[1-9]|[12]\d|3[01])(?: - | at |[ _T-])(?:[01]\d|2[0-3])([.\-]?)[0-5]\d\2[0-5]\d(?:[^\\/:*?""<>|\r\n\d][^\\/:*?""<>|\r\n]{0,80}?|[.\d]{1,8}[^\\/:*?""<>|\r\n]{0,80}?)?\.(?:mp4|mkv|mov|avi|webm|m4v|png|jpe?g|webp|gif|wav|mp3|m4a|aac|heic)(?![A-Za-z0-9])")]
    internal static partial Regex RecordingName();

    [GeneratedRegex(@"(?i)\.DVR\.(?:mp4|mkv|mov|png|jpe?g)$")]
    internal static partial Regex GameClip();

    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9])((?:last|recent|previous)[_-]?(?:import|export|open|opened|used|saved?|browsed?|project|input|output|source|target)?[_-]?(?:dir|directory|path|file|folder|import|export|project|document)s?(?:[_-]?(?:dir|path))?)[""']?\s*[:=>]\s*(?:\[\s*)?[""']?((?:[a-z]:[\\/]|\\\\|/home/|/users/|~/)[^""'<>\r\n]{2,260})")]
    private static partial Regex SavedPath();

    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9])([A-Za-z_-]{0,30}(?:geometry|window[_-]?(?:state|placement|bounds|position|rect)))[""']?\s*[:=]\s*[""']?([0-9a-f]{40,}|-?\d{1,5}(?:\s*,\s*-?\d{1,5}){3})(?![\d.])")]
    private static partial Regex SavedWindow();

    [GeneratedRegex(@"(?i)[""'](?:timeline|clips|tracks|media_?pool|assets)[""']\s*:")]
    private static partial Regex ProjectWord();

    [GeneratedRegex(@"(?i)[""']([^""'\r\n]{3,200}\.(?:mp4|mkv|mov|avi|webm|m4v|wav|mp3|m4a))[""']")]
    private static partial Regex MediaName();

    [GeneratedRegex(@"(?<![A-Za-z0-9_%])[A-Za-z]:(?:\\\\|\\|/)(?!(?i:windows|winnt|program|users|documents and settings|temp|tmp|path|foo|bar|some|example|dir|folder|file|my|your|test|app|repo|project|src|code|work|tools?|dev|data|build|git|msys|python|a|b|x)(?![a-z]{4}))[A-Za-z!_][^\\/""'<>|\r\n\t*?:%${}()]{2,60}(?:\\\\|\\|/)[^""'<>|\r\n\t*?:%${}()]{0,160}")]
    private static partial Regex DiskFolder();

    private static readonly HashSet<string> DataExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".conf", ".ini", ".cfg", ".config", ".xml", ".yaml", ".yml", ".toml", ".settings", ".dat", ".plist", ".reg", ".prefs", ".state", ".bak", "",
    };

    private static readonly HashSet<(int, int)> ScreenSizes =
    [
        (1280, 720), (1280, 800), (1366, 768), (1440, 900), (1536, 864), (1600, 900), (1680, 1050), (1920, 1080), (1920, 1200), (2048, 1152),
        (2560, 1080), (2560, 1440), (2560, 1600), (2880, 1800), (3440, 1440), (3840, 1080), (3840, 1600), (3840, 2160), (5120, 1440), (5120, 2880),
    ];

    internal static void AddRules(List<Rule> rules)
    {
        rules.Add(new Rule
        {
            Category = RecordingCategory, Regex = RecordingName(), Severity = Severity.Medium, Why = RecordingWhy, Generic = true,
            Validate = (m, _, _) => GameClip().IsMatch(m.Value) ? Verdict.Drop : Verdict.Keep,
            Replace = m => "recording" + Path.GetExtension(m.Value),
        });
        rules.Add(new Rule
        {
            Category = FolderCategory, Regex = DiskFolder(), Severity = Severity.Low, Generic = true,
            Why = "A fixed folder from one PC. It shows how that disk is laid out and works on no other PC.",
        });
    }

    internal static (string Category, string Why, string Sample)? Classify(string rel, string text)
    {
        if (!DataExtensions.Contains(Path.GetExtension(rel)) || text.Length > 2_000_000) return null;
        var found = new List<string>();
        foreach (Match m in SavedPath().Matches(text)) found.Add($"{m.Groups[1].Value} = {m.Groups[2].Value.TrimEnd(',', ' ')}");
        foreach (Match m in SavedWindow().Matches(text))
            found.Add($"{m.Groups[1].Value} = {(m.Groups[2].Length > 40 ? "(saved window place)" : m.Groups[2].Value)}");
        if (found.Count > 0) return (SettingsCategory, SettingsWhy, string.Join("; ", found.Distinct(StringComparer.OrdinalIgnoreCase).Take(6)));
        if (!ProjectWord().IsMatch(text)) return null;
        var names = MediaName().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
        return names.Count == 0 ? null : (ProjectCategory, ProjectWhy, string.Join("; ", names));
    }

    internal static (int Width, int Height)? PictureSize(byte[] d)
    {
        if (d.Length > 24 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47)
            return (d[16] << 24 | d[17] << 16 | d[18] << 8 | d[19], d[20] << 24 | d[21] << 16 | d[22] << 8 | d[23]);
        if (!PhotoLocation.IsJpeg(d)) return null;
        for (var i = 2; i + 9 < d.Length && d[i] == 0xFF;)
        {
            var marker = d[i + 1];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC)) return (d[i + 7] << 8 | d[i + 8], d[i + 5] << 8 | d[i + 6]);
            i += 2 + (d[i + 2] << 8 | d[i + 3]);
        }
        return null;
    }

    internal static bool IsScreenSized(byte[] d) => PictureSize(d) is { } s && ScreenSizes.Contains(s);
}

public sealed partial class Scanner
{
    public static readonly TimeSpan LeftoverTimeout = TimeSpan.FromMinutes(3);

    private void CheckLeftoverPath(string rel, FileState state, bool inTree, bool isLocal, bool isRemote)
    {
        if (inTree && state is not (FileState.Tracked or FileState.Untracked)) return;
        var cache = Leftovers.CachePath().IsMatch(rel);
        var recording = !cache && Leftovers.RecordingName().IsMatch(Path.GetFileName(rel)) && !Leftovers.GameClip().IsMatch(rel);
        if (!cache && !recording || Patterns.VendorPath().IsMatch(rel)) return;
        var f = AddWholeFile(rel, state, cache ? Leftovers.CacheCategory : Leftovers.RecordingCategory,
            Patterns.TestPath().IsMatch(rel) ? Severity.Low : Severity.Medium, cache ? Leftovers.CacheWhy : Leftovers.RecordingWhy, inTree);
        if (!inTree) MarkHistory(f, isLocal, isRemote);
    }

    private void CheckLeftoverText(string text, string rel, FileState state, bool inTree, bool isLocal, bool isRemote)
    {
        if (inTree && state is not (FileState.Tracked or FileState.Untracked)) return;
        if (Patterns.VendorPath().IsMatch(rel) || Leftovers.Classify(rel, text) is not { } hit || rules.IsIgnored(rel)) return;
        var f = AddWholeFile(rel, state, hit.Category, Patterns.TestPath().IsMatch(rel) ? Severity.Low : Severity.Medium, hit.Why, inTree);
        lock (f) f.Snippet ??= hit.Sample;
        if (!inTree) MarkHistory(f, isLocal, isRemote);
    }

    private void CheckScreenshot(byte[] data, string rel, FileState state, bool inTree, bool isLocal, bool isRemote)
    {
        if (inTree && state is not (FileState.Tracked or FileState.Untracked) || !Leftovers.IsScreenSized(data)) return;
        if (_findings.ContainsKey(WholeFileKey(rel)) && !inTree && _findings[WholeFileKey(rel)].Category != Leftovers.ScreenshotCategory) return;
        var f = AddWholeFile(rel, state, Leftovers.ScreenshotCategory, Severity.Low, Leftovers.ScreenshotWhy, inTree, inspectable: false);
        if (!inTree) MarkHistory(f, isLocal, isRemote);
    }

    private static string WholeFileKey(string rel) => $"{(int)FindingKind.WholeFile}|{rel}|{rel}";

    private void AddTimeZone(string isoDate, string commit, bool isLocal, bool isRemote)
    {
        if (isoDate.Length < 6 || isoDate[^1] == 'Z') return;
        var zone = isoDate[^6..].Replace(":", "");
        if (zone[0] is not ('+' or '-') || zone.EndsWith("0000", StringComparison.Ordinal) || rules.IsIgnored(zone)) return;
        var f = _findings.GetOrAdd($"{(int)FindingKind.CommitIdentity}||{zone}", _ => new Finding
        {
            ProjectPath = _p.Path, Kind = FindingKind.CommitIdentity, Severity = Severity.Low, Category = Leftovers.TimeZoneCategory,
            Why = Leftovers.TimeZoneWhy, Value = zone, SuggestedReplacement = "+0000", Replacement = "+0000",
        });
        lock (f) { f.InLocalHistory |= isLocal; f.OnRemote |= isRemote; f.CommitMessages.Add(commit); }
    }

    private async Task ScanGitHubLeftoversAsync(CancellationToken ct)
    {
        if (_ctx.LeftoverSource is null && _p.GitHub is null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(LeftoverTimeout);
        var temp = Path.Combine(Path.GetTempPath(), "sanitization-leftovers-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = _ctx.LeftoverSource ?? GitHubService.LeftoversAsync;
            if (await source(_p, cts.Token) is not { } found)
            {
                _p.LeftoverCheck = "not-checked";
                return;
            }
            var visible = SplitLines(await Git.TryOutAsync(_p.Path, cts.Token, "rev-list", "--remotes", "--tags")).ToHashSet(StringComparer.Ordinal);
            var candidates = found.Shas.Where(s => !visible.Contains(s)).Distinct(StringComparer.Ordinal).ToList();
            _p.LeftoverCheck = "ok";
            if (candidates.Count == 0) return;
            await ScanOldCommitsAsync(candidates, found, temp, cts.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _p.LeftoverCheck = "not-checked";
            lock (_lock) _p.Notes.Add("The check for old commits on GitHub did not finish: " + (e is OperationCanceledException ? "it took too long." : e.Message));
        }
        finally
        {
            DeleteTemp(temp);
        }
    }

    private async Task ScanOldCommitsAsync(List<string> candidates, GitHubLeftovers found, string temp, CancellationToken ct)
    {
        Directory.CreateDirectory(temp);
        await Git.OutAsync(temp, ct, "init", "-q", "--bare");
        var objects = (await Git.OutAsync(_p.Path, ct, "rev-parse", "--path-format=absolute", "--git-path", "objects")).Trim();
        await File.WriteAllTextAsync(Path.Combine(temp, "objects", "info", "alternates"), objects.Replace('\\', '/') + "\n", ct);
        var tips = SplitLines(await Git.TryOutAsync(_p.Path, ct, "for-each-ref", "--format=%(objectname)", "refs/remotes", "refs/tags")).Distinct().ToList();
        if (tips.Count > 0)
            await Git.RunWithInputAsync(temp, Encoding.ASCII.GetBytes(string.Concat(tips.Select((s, i) => $"create refs/known/{i} {s}\n"))), ct, "update-ref", "--stdin");
        await Git.OutAsync(temp, ct, "remote", "add", "origin", found.FetchUrl);

        var fetched = 0;
        var gone = 0;
        foreach (var chunk in candidates.Chunk(40))
        {
            if (await FetchAsync(temp, chunk, ct)) { fetched += chunk.Length; continue; }
            foreach (var sha in chunk)
                if (await FetchAsync(temp, [sha], ct)) fetched++; else gone++;
        }
        if (fetched == 0)
        {
            var reachable = await Git.RunEnvAsync(temp, Quiet, null, ct, "ls-remote", "--heads", "origin");
            if (!reachable.Ok) _p.LeftoverCheck = "not-checked";
            return;
        }
        foreach (var key in (string[])["remote.origin.promisor", "remote.origin.partialclonefilter", "extensions.partialClone"])
            await Git.RunAsync(temp, ct, "config", "--unset", key);

        string[] range = ["--remotes", "--not", "--glob=refs/known/*"];
        var commits = SplitLines(await Git.OutAsync(temp, ct, ["rev-list", .. range])).ToList();
        if (commits.Count == 0) return;
        var old = new Scanner(rules) { _p = new ProjectInfo { Name = _p.Name, Path = temp, IsGit = true }, _ctx = _ctx };
        await old.ScanCommitsAsync(ct, range, zones: true);
        await old.ScanObjectsAsync([], ParseObjects(await Git.OutAsync(temp, ct, ["rev-list", "--objects", "--missing=allow-any", .. range])), null, ct);

        var onBranches = _findings.Values.Where(f => f.OnRemote).Select(f => f.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var worst = Severity.Low;
        foreach (var g in old._findings.Values.Where(f => !onBranches.Contains(f.Value))
                     .GroupBy(f => f.Kind == FindingKind.WholeFile ? f.Category : f.Value, StringComparer.OrdinalIgnoreCase))
        {
            var items = g.OrderBy(f => f.Severity).ThenBy(f => f.RelativePath, StringComparer.Ordinal).ToList();
            var first = items[0];
            var whole = first.Kind == FindingKind.WholeFile;
            var value = whole ? string.Join(", ", items.Take(4).Select(f => f.Value)) + (items.Count > 4 ? $", … ({items.Count} files)" : "") : first.Value;
            var row = NewOldCommitRow(first.Kind, first.Severity, first.Category, first.Why, value, first.RelativePath);
            row.Snippet = whole ? string.Join("; ", items.Select(f => f.Snippet).Where(s => !string.IsNullOrEmpty(s)).Distinct().Take(4)) : first.Snippet;
            row.HistoryVersions = items.Sum(f => f.HistoryVersions);
            foreach (var c in items.SelectMany(f => f.CommitMessages)) row.CommitMessages.Add(c);
            if (row.Severity < worst) worst = row.Severity;
            _findings[Leftovers.Origin + "|" + row.Key] = row;
        }
        _p.LeftoverCheck = "found";
        _p.OldCommitsOnGitHub = commits.Count;
        var summary = NewOldCommitRow(FindingKind.WholeFile, worst == Severity.Low ? Severity.Low : worst < Severity.High ? Severity.High : worst, Leftovers.OldCommitsCategory,
            $"They belong to no branch any more (force-push, deleted branch or pull request), so a normal scan and every clone miss them. {(found.IsPublic ? "Anyone" : "The repo is private, so only people with access")} can open them by link, and GitHub's activity page lists them.",
            $"{commits.Count} commit(s)", "");
        summary.Snippet = string.Join(", ", commits.Take(5).Select(c => _p.GitHub is { } g ? $"{g.Url}/commit/{c}" : c)) + (commits.Count > 5 ? ", …" : "");
        _findings[Leftovers.Origin + "|" + summary.Key] = summary;
    }

    private Finding NewOldCommitRow(FindingKind kind, Severity severity, string category, string why, string value, string rel) => new()
    {
        ProjectPath = _p.Path, Kind = kind, Severity = severity, Category = category, Why = why, Value = value, RelativePath = rel,
        Origin = Leftovers.Origin, Inspectable = false,
    };

    private static readonly Dictionary<string, string> Quiet = new() { ["GCM_INTERACTIVE"] = "never", ["GIT_TERMINAL_PROMPT"] = "0" };

    private static async Task<bool> FetchAsync(string repo, IReadOnlyList<string> shas, CancellationToken ct) =>
        (await Git.RunEnvAsync(repo, Quiet, null, ct, ["fetch", "-q", "--no-tags", "--no-auto-gc", $"--filter=blob:limit={ImageText.MaxBytes}", "origin",
            .. shas.Select(s => $"+{s}:refs/remotes/old/{s}")])).Ok;

    private static void DeleteTemp(string temp)
    {
        if (!Directory.Exists(temp)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(temp, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
