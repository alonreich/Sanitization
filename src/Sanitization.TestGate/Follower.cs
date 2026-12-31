using System.Diagnostics;
using System.Text;

namespace Sanitization.TestGate;

public sealed class Follower(string root, TextWriter output, TimeSpan limit, bool waitThroughPause)
{
    public Func<string, string, int>? StartHost { get; init; }

    public int Run(string mode, bool human)
    {
        if (human && Gate.Stop(root) is not null)
        {
            Gate.Allow(root);
            output.WriteLine("ALLOWED  you started the tests yourself, so the earlier Stop is cleared");
        }
        if (Gate.Stop(root) is { } stop)
        {
            Gate.SetStopped(root);
            output.WriteLine(Gate.StopMessage(Gate.Stop(root) ?? stop));
            return Exit.Stopped;
        }
        if (mode == "left" && Gate.NotRun(root) is null)
        {
            output.WriteLine("NONE     no tests are left over for this project");
            return Exit.Passed;
        }
        if (mode == "left" && !Gate.Alive(Gate.Read(root)) && !GameIsOver()) return Exit.LeftOver;
        var state = Gate.Read(root);
        if (Gate.Alive(state))
            output.WriteLine($"ATTACH   tests for {state!.Project} are already running (started {state.StartedUtc.ToLocalTime():HH:mm}); following them");
        else
        {
            if (Gate.IsPaused(root)) Gate.SetPaused(root, false);
            var started = (StartHost ?? Launch)(root, mode);
            if (started <= 0) { output.WriteLine("ERROR    the test runner could not be started"); return Exit.Error; }
            var until = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < until && Gate.Read(root)?.Pid != started) Thread.Sleep(100);
        }
        return Follow(0);
    }

    public Func<Game?> FindGame { get; init; } = GameWatch.Find;

    public TimeSpan CalmAfterGame { get; init; } = TimeSpan.FromSeconds(20);

    private bool GameIsOver()
    {
        if (FindGame() is not { } game) return true;
        output.WriteLine($"PLAYING  {game.Name} is still open. Waiting until it is closed, then the left tests run.");
        output.Flush();
        var start = DateTime.UtcNow;
        DateTime? closed = null;
        while (true)
        {
            if (FindGame() is not null) closed = null;
            else if (DateTime.UtcNow - (closed ??= DateTime.UtcNow) >= CalmAfterGame) return true;
            if (Gate.Stop(root) is not null || DateTime.UtcNow - start > limit)
            {
                if (Gate.NotRun(root) is { } note) output.WriteLine(Gate.NotRunMessage(root, note));
                output.WriteLine($"END      exit={Exit.LeftOver} (the game is still open, nothing was run)");
                return false;
            }
            Thread.Sleep(CalmAfterGame < TimeSpan.FromSeconds(2) ? 50 : 2000);
        }
    }

    public int Wait()
    {
        if (Gate.Stop(root) is { } stop && !Gate.Alive(Gate.Read(root)))
        {
            output.WriteLine(Gate.StopMessage(stop));
            return Exit.Stopped;
        }
        var state = Gate.Read(root);
        if (state is null) { output.WriteLine("NONE     no test run was found for this project. Run developer_tools\\Run_Tests.cmd"); return Exit.Error; }
        if (!Gate.Alive(state) && !state.Final) { output.WriteLine("ERROR    the last test run ended without a result. Run developer_tools\\Run_Tests.cmd again"); return Exit.Error; }
        return Follow(0);
    }

    private int Follow(long offset)
    {
        var start = DateTime.UtcNow;
        var pausedShown = false;
        var lastPercent = -1;
        while (true)
        {
            offset = Print(offset);
            var s = Gate.Read(root);
            if (s is null) { Thread.Sleep(200); continue; }
            if (s.Final)
            {
                Print(offset);
                if (s.Phase == "stopped") output.WriteLine(Gate.StopMessage(Gate.Stop(root) ?? new StopNote { AtUtc = DateTime.UtcNow, UntilUtc = DateTime.UtcNow + Gate.StopLasts, Pending = [s.Project] }));
                else if (s.Failures.Count > 0) output.WriteLine("FAILURES " + string.Join(" | ", s.Failures.Take(20)));
                if (s.Phase != "stopped" && Gate.NotRun(root) is { } left) output.WriteLine(Gate.NotRunMessage(root, left));
                output.WriteLine(s.ExitCode == Exit.LeftOver ? $"END      exit={s.ExitCode} (everything that ran passed, but tests are LEFT: see NOT RUN)" : $"END      exit={s.ExitCode} ({s.Phase})");
                return s.ExitCode < 0 ? Exit.Error : s.ExitCode;
            }
            if (!Gate.Alive(s)) { output.WriteLine("ERROR    the test runner closed without a result"); return Exit.Error; }
            if (s.Phase == "paused")
            {
                if (!pausedShown)
                {
                    pausedShown = true;
                    output.WriteLine("""
                        PAUSED   The user paused the tests from the overlay (they are probably playing a game). The tests are frozen.
                        FOR AI AGENTS: do not start other tests or builds. Keep working on code that needs no tests,
                                       then run "developer_tools\Run_Tests.cmd wait" to wait until the user presses Play.
                        """);
                    if (!waitThroughPause) return Exit.Waiting;
                }
            }
            else pausedShown = false;
            if (s.Percent / 10 != lastPercent / 10 && s.Phase == "running")
            {
                lastPercent = s.Percent;
                output.WriteLine($"PROGRESS {s.Percent}% | check {s.CheckIndex}/{s.CheckCount} {s.Check} | passed={s.Passed} failed={s.Failed} skipped={s.Skipped}{(s.Total > 0 ? $" of {(s.TotalIsGuess ? "about " : "")}{s.Total}" : "")}");
            }
            if (DateTime.UtcNow - start > limit)
            {
                output.WriteLine($"""
                    WAITING  still {(s.Phase == "paused" ? "paused by the user" : "running")} after {(int)limit.TotalMinutes} minutes ({s.Percent}%).
                             Run "developer_tools\Run_Tests.cmd wait" to keep following it. Do not start the tests again.
                    """);
                return Exit.Waiting;
            }
            Thread.Sleep(300);
        }
    }

    private long Print(long offset)
    {
        var path = Gate.LogPath(root);
        if (!File.Exists(path)) return offset;
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length < offset) offset = 0;
            f.Seek(offset, SeekOrigin.Begin);
            using var r = new StreamReader(f, Encoding.UTF8);
            var text = r.ReadToEnd();
            var end = text.LastIndexOf('\n');
            if (end < 0) return offset;
            output.Write(text[..(end + 1)]);
            output.Flush();
            return offset + Encoding.UTF8.GetByteCount(text[..(end + 1)]);
        }
        catch (IOException) { return offset; }
    }

    public static int Launch(string root, string mode)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        foreach (var a in (string[])["host", root, mode]) info.ArgumentList.Add(a);
        Native.KeepOutputToMyself();
        using var p = Process.Start(info);
        return p?.Id ?? -1;
    }

    public static void Status(string root, TextWriter output)
    {
        var stop = Gate.Stop(root);
        output.WriteLine(stop is null ? "STOP     not active for this project: tests may run" : Gate.StopMessage(stop));
        output.WriteLine(Gate.IsPaused(root) ? "PAUSE    active for this project: its tests are frozen until the user presses Play" : "PAUSE    not active for this project");
        output.WriteLine(Gate.NotRun(root) is { } left ? Gate.NotRunMessage(root, left) : "LEFT     no tests are left over for this project");
        output.WriteLine(GameWatch.Find() is { } game ? $"GAME     {game.Name} is open: tests that open windows wait, the others run quietly" : "GAME     no game is open");
        foreach (var s in Gate.Running()) output.WriteLine($"RUNNING  {s.Project} | {s.Phase} | {s.Percent}% | check {s.CheckIndex}/{s.CheckCount} {s.Check}");
    }
}
