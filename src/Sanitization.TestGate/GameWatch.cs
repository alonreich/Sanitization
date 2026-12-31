using System.Diagnostics;

namespace Sanitization.TestGate;

public sealed record Game(string Name, int Pid);

public static class GameWatch
{
    private static readonly string[] Known = ["FortniteClient-Win64-Shipping", "cs2", "VALORANT-Win64-Shipping", "League of Legends", "r5apex", "r5apex_dx12", "RocketLeague", "GTA5", "GTA5_Enhanced", "Overwatch"];
    private static readonly string[] Endings = ["-Win64-Shipping", "-WinGDK-Shipping"];
    private static readonly string[] GameFolders = [@"\steamapps\common\", @"\Epic Games\", @"\XboxGames\", @"\Riot Games\", @"\GOG Galaxy\Games\", @"\GOG Games\", @"\EA Games\", @"\Ubisoft Game Launcher\games\"];
    private static readonly string[] NotGames = [@"\Epic Games\Launcher\", @"\Epic Games\Epic Online Services\", @"\Epic Games\DirectXRedist\", @"\Epic Games\UE_", @"\Riot Games\Riot Client\", @"\steamapps\common\wallpaper_engine\", @"\steamapps\common\SteamVR\", @"\steamapps\common\Steamworks Shared\"];

    private static readonly Dictionary<(int, string), string?> Paths = [];

    public static string ListPath => Path.Combine(Gate.Home, "games.txt");

    public static string[] UserList()
    {
        try { return File.Exists(ListPath) ? File.ReadAllLines(ListPath).Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToArray() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string Plain(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    public static bool ByName(string process, string[] userList)
    {
        if (userList.Any(l => l[0] == '-' && Plain(l[1..].Trim()).Equals(process, StringComparison.OrdinalIgnoreCase))) return false;
        return Known.Contains(process, StringComparer.OrdinalIgnoreCase) || Endings.Any(e => process.Contains(e, StringComparison.OrdinalIgnoreCase))
            || userList.Any(l => Plain(l).Equals(process, StringComparison.OrdinalIgnoreCase));
    }

    public static bool ByFolder(string process, string? path, string[] userList) =>
        path is not null && !userList.Any(l => l[0] == '-' && Plain(l[1..].Trim()).Equals(process, StringComparison.OrdinalIgnoreCase))
        && GameFolders.Any(f => path.Contains(f, StringComparison.OrdinalIgnoreCase)) && !NotGames.Any(f => path.Contains(f, StringComparison.OrdinalIgnoreCase));

    public static string Friendly(string process)
    {
        if (process.StartsWith("FortniteClient", StringComparison.OrdinalIgnoreCase)) return "Fortnite";
        foreach (var e in Endings)
            if (process.IndexOf(e, StringComparison.OrdinalIgnoreCase) is > 0 and var at) return process[..at];
        return process;
    }

    public static Game? Find()
    {
        var user = UserList();
        Game? found = null;
        lock (Paths)
        {
            var seen = new HashSet<(int, string)>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        var key = (p.Id, p.ProcessName);
                        seen.Add(key);
                        if (found is not null) continue;
                        if (ByName(key.ProcessName, user)) { found = new Game(Friendly(key.ProcessName), key.Id); continue; }
                        if (!Paths.TryGetValue(key, out var path)) Paths[key] = path = Native.ProcessPath(key.Id);
                        if (ByFolder(key.ProcessName, path, user) && p.MainWindowHandle != 0) found = new Game(Friendly(key.ProcessName), key.Id);
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            foreach (var old in Paths.Keys.Where(k => !seen.Contains(k)).ToList()) Paths.Remove(old);
        }
        return found;
    }

    public static (int X, int Y)? Place(Game game)
    {
        try
        {
            using var p = Process.GetProcessById(game.Pid);
            return Native.Middle(p.MainWindowHandle);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }
}
