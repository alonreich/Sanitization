using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sanitization.TestGate;

public sealed record WindowTests(string What, List<string> Only, List<string> Skip);

public sealed record Part(Check Check, bool OpensWindows, List<string> Extra)
{
    public string Title => OpensWindows && Extra.Count > 0 ? Check.Title + " (tests that open windows)" : Check.Title;

    public List<string> Command
    {
        get
        {
            var run = new List<string>(Check.Run);
            var at = run.IndexOf("--");
            run.InsertRange(at < 0 ? run.Count : at, Extra);
            return run;
        }
    }
}

public sealed record Check(string Title, List<string> Run, WindowTests? Windows = null)
{
    public bool IsDotnetTest => Run.Count >= 2 && Run[0].Equals("dotnet", StringComparison.OrdinalIgnoreCase) && Run[1].Equals("test", StringComparison.OrdinalIgnoreCase)
        && !Run.Any(a => a is "--project" or "--solution" or "--test-modules");
}

public static class Checks
{
    public static string ConfigPath(string root) => Path.Combine(root, "build", "app.json");

    public static List<Part> Parts(IEnumerable<Check> checks, bool onlyWindows)
    {
        var first = new List<Part>();
        var last = new List<Part>();
        foreach (var c in checks)
        {
            if (c.Windows is not { } w) { first.Add(new Part(c, false, [])); continue; }
            if (w.Only.Count > 0) first.Add(new Part(c, false, w.Skip));
            last.Add(new Part(c, true, w.Only));
        }
        return onlyWindows ? last : [.. first, .. last];
    }

    private static List<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(a => a.GetString() ?? "").ToList() : [];

    private static WindowTests? Windows(JsonElement check, string title)
    {
        if (!check.TryGetProperty("windows", out var w) || w.ValueKind != JsonValueKind.Object) return null;
        var (only, skip) = (Strings(w, "only"), Strings(w, "skip"));
        if ((only.Count > 0) != (skip.Count > 0)) throw new InvalidOperationException($"build\\app.json, check \"{title}\": \"windows\" needs both \"only\" and \"skip\", or neither when the whole check opens windows");
        return new WindowTests(w.TryGetProperty("what", out var t) ? t.GetString() ?? title : title, only, skip);
    }

    public static List<Check> Load(string root, string mode)
    {
        var path = ConfigPath(root);
        if (!File.Exists(path)) throw new InvalidOperationException("build\\app.json was not found, so there is no list of tests to run");
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var list = new List<Check>();
        if (!doc.RootElement.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Array) return list;
        foreach (var c in checks.EnumerateArray())
        {
            var when = c.TryGetProperty("when", out var w) ? w.GetString() ?? "always" : "always";
            var applies = when switch { "dev" => mode == "dev", "release" => mode == "release", "devrun" or "ci" => false, _ => true };
            if (!applies || !c.TryGetProperty("run", out var run)) continue;
            var title = c.TryGetProperty("title", out var t) ? t.GetString() ?? "Check" : "Check";
            list.Add(new Check(title, run.EnumerateArray().Select(a => (a.GetString() ?? "").Replace("{repo}", root, StringComparison.Ordinal).Replace("{version}", "0.0.1", StringComparison.Ordinal)).ToList(), Windows(c, title)));
        }
        return list;
    }
}

public sealed partial class OutputParser
{
    public int Passed { get; private set; }
    public int Failed { get; private set; }
    public int Skipped { get; private set; }
    public string Current { get; private set; } = "";
    public List<string> Failures { get; } = [];
    private int _detail = -1;

    [GeneratedRegex(@"^\s*(Passed|Failed|Skipped)\s+(\S.*?)\s+\[[^\]]*\]\s*$")]
    private static partial Regex Dotnet();

    [GeneratedRegex(@"^(\S.*?) \((\S+)\)(?: \.\.\.| -).*?(ok|FAIL|ERROR|skipped.*)$")]
    private static partial Regex Unittest();

    [GeneratedRegex(@"^(not ok|ok) \d+ (?:- )?(.*?)(\s+#\s*(SKIP|TODO).*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Tap();

    [GeneratedRegex(@"^(\S+::\S+)\s+(PASSED|FAILED|ERROR|SKIPPED|XFAIL|XPASS)")]
    private static partial Regex Pytest();

    [GeneratedRegex(@"^\s*[✔✓√]\s+(.*?)(\s+\(\d.*\))?$")]
    private static partial Regex NodeOk();

    [GeneratedRegex(@"^\s*[✖✗×]\s+(.*?)(\s+\(\d.*\))?$")]
    private static partial Regex NodeFail();

    [GeneratedRegex(@"^(ok|FAIL)\s+(\S.*)$")]
    private static partial Regex Plain();

    [GeneratedRegex(@"^(?:PASS|FAIL)\s+(\S+)\s+(\d+) passed(?:, (\d+) failed)?")]
    private static partial Regex PerFile();

    [GeneratedRegex(@"^(failed|skipped) ([\w+`]+(?:\.[\w+`]+)+(?:\(.*\))?)(\s+\(\d.*\))?$")]
    private static partial Regex Platform();

    [GeneratedRegex(@"^\s+(failed|succeeded|skipped): (\d+)$")]
    private static partial Regex PlatformSummary();

    private bool _summary;
    private int _platformFailed;
    private int _platformSkipped;

    private bool FeedPlatform(string line, ref string? important)
    {
        if (line.StartsWith("Test run summary:", StringComparison.Ordinal)) { _summary = true; return false; }
        Match m;
        if (_summary && (m = PlatformSummary().Match(line)).Success)
        {
            var n = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            switch (m.Groups[1].Value)
            {
                case "succeeded": Passed += n; break;
                case "failed": Failed += Math.Max(0, n - _platformFailed); _platformFailed = 0; break;
                default: Skipped += Math.Max(0, n - _platformSkipped); _platformSkipped = 0; _summary = false; break;
            }
            return true;
        }
        if (!(m = Platform().Match(line)).Success) return false;
        var name = m.Groups[2].Value;
        Current = Group(name);
        if (m.Groups[1].Value == "failed") { _platformFailed++; return Count("Failed", name, ref important); }
        _platformSkipped++;
        return Count("Skipped", name, ref important);
    }

    public bool Feed(string line, out string? important)
    {
        important = null;
        var m = Dotnet().Match(line);
        if (m.Success)
        {
            _detail = -1;
            var name = m.Groups[2].Value;
            Current = Group(name);
            return Count(m.Groups[1].Value, name, ref important);
        }
        if ((m = Unittest().Match(line)).Success)
        {
            Current = m.Groups[2].Value;
            var r = m.Groups[3].Value;
            var full = m.Groups[2].Value.EndsWith("." + m.Groups[1].Value, StringComparison.Ordinal) ? m.Groups[2].Value : $"{m.Groups[2].Value}.{m.Groups[1].Value}";
            Current = OutputParser.Group(full);
            return Count(r == "ok" ? "Passed" : r.StartsWith("skipped", StringComparison.Ordinal) ? "Skipped" : "Failed", full, ref important);
        }
        if ((m = Pytest().Match(line)).Success)
        {
            Current = m.Groups[1].Value.Split("::")[0];
            var r = m.Groups[2].Value;
            return Count(r is "PASSED" or "XFAIL" ? "Passed" : r == "SKIPPED" ? "Skipped" : "Failed", m.Groups[1].Value, ref important);
        }
        if ((m = Tap().Match(line)).Success)
        {
            Current = m.Groups[2].Value;
            return Count(m.Groups[3].Success ? "Skipped" : m.Groups[1].Value.Equals("ok", StringComparison.OrdinalIgnoreCase) ? "Passed" : "Failed", m.Groups[2].Value, ref important);
        }
        if ((m = NodeOk().Match(line)).Success) { Current = m.Groups[1].Value; return Count("Passed", m.Groups[1].Value, ref important); }
        if ((m = NodeFail().Match(line)).Success) { Current = m.Groups[1].Value; return Count("Failed", m.Groups[1].Value, ref important); }
        if ((m = PerFile().Match(line)).Success)
        {
            Current = m.Groups[1].Value;
            Passed += int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (line.StartsWith("PASS", StringComparison.Ordinal)) return true;
            var failed = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
            Count("Failed", Current, ref important);
            Failed += Math.Max(0, failed - 1);
            return true;
        }
        if ((m = Plain().Match(line)).Success) { Current = m.Groups[2].Value; return Count(m.Groups[1].Value == "ok" ? "Passed" : "Failed", m.Groups[2].Value, ref important); }
        if (FeedPlatform(line, ref important)) return true;
        if (_detail >= 0 && _detail < 12 && line.Trim().Length > 0)
        {
            _detail++;
            important = "      " + line.Trim();
        }
        return false;
    }

    private bool Count(string result, string name, ref string? important)
    {
        switch (result)
        {
            case "Passed": Passed++; break;
            case "Skipped": Skipped++; break;
            default:
                Failed++;
                if (Failures.Count < 50) Failures.Add(name);
                important = "  FAILED " + name;
                _detail = 0;
                break;
        }
        return true;
    }

    public static string Group(string testName)
    {
        var paren = testName.IndexOf('(');
        var plain = paren > 0 ? testName[..paren] : testName;
        var dot = plain.LastIndexOf('.');
        return dot > 0 ? plain[..dot] : plain;
    }

    public static List<string> ListedNames(IEnumerable<string> listOutput) =>
        listOutput.Where(l => l.StartsWith("  ", StringComparison.Ordinal)).Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.Contains(" -> ", StringComparison.Ordinal) && !l.Contains('\\') && !l.Contains(": ", StringComparison.Ordinal) && (char.IsLetter(l[0]) || l[0] == '_') && !l.EndsWith("(s)", StringComparison.Ordinal))
            .Distinct().ToList();

    public static int CountListed(IEnumerable<string> listOutput)
    {
        var count = 0;
        var started = false;
        foreach (var line in listOutput)
        {
            if (line.Contains("The following Tests are available", StringComparison.OrdinalIgnoreCase)) { started = true; continue; }
            if (started && line.StartsWith("    ", StringComparison.Ordinal) && line.Trim().Length > 0) count++;
        }
        return count;
    }
}
