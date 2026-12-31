using System.Text.Json;

namespace Sanitization.TestGate;

public sealed class PastRun
{
    public double Seconds { get; set; }
    public int Count { get; set; }
}

public static class History
{
    public static string PathFor(string root) => Path.Combine(Gate.RunFolder(root), "history.json");

    public static Dictionary<string, PastRun> Load(string root)
    {
        try
        {
            if (File.Exists(PathFor(root)) && JsonSerializer.Deserialize(File.ReadAllText(PathFor(root)), GateJson.Default.DictionaryStringPastRun) is { } h) return h;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    public static void Save(string root, Dictionary<string, PastRun> history) =>
        Gate.Write(PathFor(root), JsonSerializer.Serialize(history, GateJson.Default.DictionaryStringPastRun));

    public static double Fraction(PastRun? past, double seconds, int counted, int total)
    {
        double? byCount = total > 0 ? Math.Min(1, counted / (double)total) : null;
        double? byTime = past is { Seconds: > 0 } ? Math.Min(0.97, seconds / past.Seconds) : null;
        return (byCount, byTime) switch
        {
            ({ } c, { } t) => (c + t) / 2,
            ({ } c, null) => c,
            (null, { } t) => t,
            _ => 0,
        };
    }

    public static int Percent(IReadOnlyList<PastRun?> parts, int done, double fraction)
    {
        if (parts.Count == 0) return 0;
        var known = parts.Where(p => p is { Seconds: > 0 }).Select(p => p!.Seconds).ToList();
        var usual = known.Count > 0 ? known.Average() : 1;
        double Weight(PastRun? p) => p is { Seconds: > 0 } ? p.Seconds : usual;
        var ready = parts.Take(done).Sum(Weight) + (done < parts.Count ? Weight(parts[done]) * fraction : 0);
        return (int)Math.Clamp(ready * 100 / parts.Sum(Weight), 0, done < parts.Count ? 99 : 100);
    }

    public static int SecondsLeft(IReadOnlyList<PastRun?> parts, int done, double seconds)
    {
        var rest = parts.Skip(done).ToList();
        if (rest.Count == 0) return 0;
        if (rest.Any(p => p is not { Seconds: > 0 })) return -1;
        return (int)Math.Ceiling(Math.Max(0, rest[0]!.Seconds - seconds) + rest.Skip(1).Sum(p => p!.Seconds));
    }

    public static string Say(int secondsLeft) => secondsLeft switch
    {
        < 0 => "",
        < 10 => "almost done",
        < 60 => "less than a minute left",
        _ => $"about {(int)Math.Round(secondsLeft / 60.0, MidpointRounding.AwayFromZero)} min left",
    };
}
