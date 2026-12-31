using System.Text;
using Avalonia;
using Sanitization.TestGate;

Console.OutputEncoding = new UTF8Encoding(false);
var command = args.Length > 0 ? args[0].ToLowerInvariant() : "run";
string Root(int index)
{
    var start = args.Length > index && !args[index].StartsWith('-') ? Path.GetFullPath(args[index]) : Environment.CurrentDirectory;
    for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "build", "app.json")) || Directory.Exists(Path.Combine(d.FullName, ".git"))) return d.FullName;
    return start;
}
var forever = args.Contains("--forever", StringComparer.OrdinalIgnoreCase);
var mode = args.Contains("--release", StringComparer.OrdinalIgnoreCase) ? "release" : "dev";
var human = !Console.IsOutputRedirected && !Console.IsInputRedirected;
var limit = forever ? TimeSpan.MaxValue : TimeSpan.FromMinutes(8);

try
{
    switch (command)
    {
        case "host":
        {
            var root = Path.GetFullPath(args[1]);
            var how = args.Length > 2 ? args[2] : "dev";
            var left = how == "left";
            if (left) how = Gate.NotRun(root)?.Mode ?? "dev";
            var host = new Host(root, Checks.Parts(Checks.Load(root, how), left), how);
            OverlayApp.Host = host;
            AppBuilder.Configure<OverlayApp>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime([]);
            return OverlayApp.Result;
        }
        case "run":
        {
            var root = Root(1);
            Checks.Load(root, mode);
            return new Follower(root, Console.Out, limit, forever || human).Run(mode, human);
        }
        case "left":
            return new Follower(Root(1), Console.Out, limit, forever || human).Run("left", human);
        case "wait":
            return new Follower(Root(1), Console.Out, limit, true).Wait();
        case "github":
            return new GitHubResult(Root(1), Console.Out, limit).Wait();
        case "status":
            Follower.Status(Root(1), Console.Out);
            return 0;
        case "allow":
            Gate.Allow(Root(1));
            Console.WriteLine("ALLOWED  this project's tests may run again (its Stop and Pause are cleared)");
            return 0;
        default:
            Console.WriteLine("""
                test-gate: runs a project's tests and checks (build\app.json "checks") behind a small overlay on the SECOND screen.
                The overlay never takes focus. Pause freezes the tests at once; Play continues; Stop ends them and blocks new runs.

                  test-gate [run] [folder]   run the checks (dev mode), follow them for up to 8 minutes
                  test-gate wait [folder]    keep following a run that is still going or paused
                  test-gate left [folder]    wait until the game is closed, then run only the tests that were left out because of it
                  test-gate github [folder]  after a push: wait for the GitHub checks of this commit and name what failed
                  test-gate status           is Stop or Pause active? are tests left over? is a game open? which runs are going?
                  test-gate allow            clear Stop and Pause (only when the user says so)
                  --release                  run the checks of a release build    --forever   follow without the 8-minute limit

                Exit codes: 0 passed | 1 tests failed | 2 error | 4 STOPPED by the user: no tests this session, remind the user at the end
                            5 paused by the user or still running: work on, then run "test-gate wait"
                            6 the rest passed, but tests that open windows were NOT run because a game is open: run "test-gate left" later
                While a game is open: tests that open windows wait, the others use a quarter of the processor and make no sound.
                Games are found by themselves. Add or exclude one (a line "name" or "-name") in %LOCALAPPDATA%\TestGate\games.txt
                """);
            return command is "help" or "--help" or "-h" or "/?" ? 0 : Exit.Error;
    }
}
catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine("ERROR    " + e.Message);
    return Exit.Error;
}
