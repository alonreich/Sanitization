using System.Diagnostics;
using System.Text;

namespace Sanitization.TestGate;

public sealed class Host
{
    private readonly string _root;
    private readonly List<Part> _parts;
    private readonly string _mode;
    private readonly Dictionary<string, PastRun> _history;
    private readonly List<PastRun?> _past;
    private readonly Stopwatch _clock = new();
    private readonly HashSet<string> _focusSeen = [];
    private volatile Game? _game;
    private volatile bool _windowsPart;
    private volatile bool _gameCameUp;
    private readonly object _gate = new();
    private readonly StreamWriter _log;
    private readonly StreamWriter _full;
    private nint _job;
    private volatile bool _frozen;
    private volatile bool _stopRequested;
    private int _done;
    private bool _logsClosed;

    public RunState State { get; }

    public Game? Game => _game;

    public Host(string root, List<Part> parts, string mode)
    {
        _root = root;
        _parts = parts;
        _mode = mode;
        _history = History.Load(root);
        _past = parts.Select(p => _history.GetValueOrDefault(p.Title)).ToList();
        _game = GameWatch.Find();
        Directory.CreateDirectory(Gate.RunFolder(root));
        _log = new StreamWriter(new FileStream(Gate.LogPath(root), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        _full = new StreamWriter(new FileStream(Gate.FullLogPath(root), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        State = new RunState
        {
            Project = Path.GetFileName(root.TrimEnd('\\', '/')), Root = root, Pid = Environment.ProcessId, CheckCount = parts.Count, StartedUtc = DateTime.UtcNow, Game = _game?.Name ?? "",
        };
        Save();
    }

    public void Log(string line)
    {
        lock (_gate)
        {
            if (_logsClosed) return;
            _log.WriteLine(line);
            _full.WriteLine(line);
        }
    }

    private void Save()
    {
        lock (_gate) Gate.Save(State);
    }

    public void RequestStop() => _stopRequested = true;

    public List<uint> TestProcesses() => Native.Members(_job);

    public int Run()
    {
        Log($"START    {State.Project}: {_parts.Count} check(s). Overlay on the second screen; tests run at low priority.");
        _job = Native.NewJob();
        if (_game is { } open) Quiet(open);
        new Thread(Watch) { IsBackground = true }.Start();
        new Thread(WatchGame) { IsBackground = true }.Start();
        var notRun = new NotRunNote { AtUtc = DateTime.UtcNow, Mode = _mode };
        var exit = Exit.Passed;
        try
        {
            for (var i = 0; i < _parts.Count && !_stopRequested; i++)
            {
                var part = _parts[i];
                if (part.OpensWindows && _game is { } playing) { LeaveOut(part, playing, notRun, i); continue; }
                State.CheckIndex = i + 1;
                State.Check = part.Title;
                State.Current = "";
                Save();
                Log($"CHECK    {i + 1}/{_parts.Count} {part.Title}");
                var before = (State.Passed, State.Failed, State.Skipped, State.Failures);
                _gameCameUp = false;
                _windowsPart = part.OpensWindows;
                _clock.Restart();
                var code = part.Check.IsDotnetTest ? DotnetTest(part) : Generic(part);
                _windowsPart = false;
                _clock.Stop();
                if (_stopRequested) break;
                if (_gameCameUp)
                {
                    (State.Passed, State.Failed, State.Skipped, State.Failures) = before;
                    LeaveOut(part, _game ?? new Game("a game", 0), notRun, i);
                    continue;
                }
                Log(code == 0 ? $"OK       {part.Title}" : $"FAILED   {part.Title} (exit {code})");
                if (code != 0) exit = Exit.Failed;
                else if (_game is null)
                {
                    _history[part.Title] = new PastRun { Seconds = _clock.Elapsed.TotalSeconds, Count = State.Passed + State.Failed + State.Skipped - _before };
                    History.Save(_root, _history);
                }
                _done = i + 1;
                Progress();
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log("ERROR    " + e.Message);
            exit = Exit.Error;
        }
        if (_stopRequested)
        {
            Native.Kill(_job);
            Gate.SetStopped(State.Root);
            exit = Exit.Stopped;
        }
        else if (exit != Exit.Error)
        {
            Gate.SetNotRun(_root, notRun);
            if (exit == Exit.Passed && notRun.Groups.Count > 0) exit = Exit.LeftOver;
        }
        State.SecondsLeft = 0;
        State.Phase = exit switch { Exit.Passed => "passed", Exit.LeftOver => "leftover", Exit.Failed => "failed", Exit.Stopped => "stopped", _ => "error" };
        State.ExitCode = exit;
        State.EndedUtc = DateTime.UtcNow;
        if (exit is Exit.Passed or Exit.LeftOver) State.Percent = 100;
        Log($"RESULT   {(exit == Exit.LeftOver ? "PASSED, BUT SOME NOT RUN" : State.Phase.ToUpperInvariant())} | passed={State.Passed} | failed={State.Failed} | skipped={State.Skipped}{(notRun.Groups.Count > 0 ? $" | NOT RUN={State.NotRun}" : "")} | seconds={(int)(State.EndedUtc.Value - State.StartedUtc).TotalSeconds}");
        lock (_gate)
        {
            _logsClosed = true;
            _log.Dispose();
            _full.Dispose();
        }
        Save();
        return exit;
    }

    public static bool InheritedBuildSetting(string key) =>
        key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) || key.Equals("DOTNET_HOST_PATH", StringComparison.OrdinalIgnoreCase)
        || key.Equals("VSTEST_HOST_DEBUG", StringComparison.OrdinalIgnoreCase) || key.StartsWith("_MSBUILD", StringComparison.OrdinalIgnoreCase);

    public static TimeSpan HangLimit() =>
        int.TryParse(Environment.GetEnvironmentVariable("TESTGATE_HANG_MINUTES"), out var m) && m > 0 ? TimeSpan.FromMinutes(m) : TimeSpan.FromMinutes(10);

    private void LeaveOut(Part part, Game game, NotRunNote note, int index)
    {
        State.CheckIndex = index + 1;
        State.Check = part.Title;
        State.Current = "listing the tests that wait for the end of the game";
        Save();
        var names = new List<string>();
        if (part.Extra.Count > 0)
        {
            var lines = new List<string>();
            var list = part.Command;
            list.Add("--list-tests");
            if (part.Check.IsDotnetTest && !list.Contains("--no-build")) list.Add("--no-build");
            if (Execute(list, lines.Add) == 0) names = OutputParser.ListedNames(lines);
        }
        note.Game = game.Name;
        note.Groups.Add(new NotRunGroup { Check = part.Check.Title, What = part.Check.Windows?.What ?? part.Title, Tests = names });
        State.NotRun += Math.Max(1, names.Count);
        Log($"LEFT     {part.Title}: not run, because {game.Name} is open");
        _done = index + 1;
        Progress();
    }

    private void Quiet(Game? game)
    {
        Native.SetCores(_job, game is not null);
        Log(game is null ? "GAME     closed: the tests use the whole processor and their sound again" : $"GAME     {game.Name} is open: the tests use a quarter of the processor, make no sound, and tests that open windows wait");
    }

    private void WatchGame()
    {
        while (!State.Final)
        {
            Thread.Sleep(1000);
            if (State.Final) return;
            var now = GameWatch.Find();
            var changed = now?.Pid != _game?.Pid;
            _game = now;
            State.Game = now?.Name ?? "";
            if (changed) Quiet(now);
            Progress();
        }
    }

    private void NoticeFocus(ref uint last)
    {
        var pid = Native.FocusedProcess();
        if (pid == last) return;
        last = pid;
        if (pid == 0 || _windowsPart || !Native.Members(_job).Contains(pid)) return;
        string name;
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { name = "a test program"; }
        if (_focusSeen.Add(State.Check + name))
            Log($"FOCUS    {name} took the keyboard focus during \"{State.Check}\" (near: {State.Current}). This test must be listed under \"windows\" in build\\app.json, so it waits while the user plays.");
    }

    private void Watch()
    {
        uint focused = 0;
        for (var round = 0; !State.Final; round++)
        {
            NoticeFocus(ref focused);
            if (_windowsPart && _game is not null) _gameCameUp = true;
            if (_gameCameUp && _windowsPart) Native.Kill(_job);
            if (round % 4 != 0) { Thread.Sleep(50); continue; }
            if (Gate.Stop(State.Root) is not null && !_stopRequested) { _stopRequested = true; Log("STOP     the user pressed Stop"); }
            if (_stopRequested) Native.Kill(_job);
            var paused = Gate.IsPaused(State.Root);
            if (paused != _frozen)
            {
                _frozen = paused;
                Native.Freeze(_job, paused);
                if (paused) _clock.Stop();
                else if (State.Check.Length > 0) _clock.Start();
                State.Phase = paused ? "paused" : "running";
                Log(paused ? $"PAUSED   by the user at {DateTime.Now:HH:mm}. The tests are frozen until they press Play." : $"RESUMED  at {DateTime.Now:HH:mm}");
                Save();
            }
            Thread.Sleep(50);
        }
    }

    private void Progress()
    {
        if (State.Final) return;
        var done = _done;
        var seconds = _clock.Elapsed.TotalSeconds;
        var fraction = done < _past.Count ? History.Fraction(_past[done], seconds, State.Passed + State.Failed + State.Skipped - _before, State.Total) : 0;
        State.Percent = History.Percent(_past, done, fraction);
        State.SecondsLeft = State.Game.Length > 0 ? -1 : History.SecondsLeft(_past, done, seconds);
        Save();
    }

    private int _before;

    private static readonly HashSet<string> TestOnlyWithValue = new(StringComparer.OrdinalIgnoreCase) { "--filter", "--logger", "-l", "--settings", "-s", "--collect", "--results-directory", "-d", "--diag", "--blame-hang-timeout", "--blame-crash-dump-type", "--blame-hang-dump-type", "--test-adapter-path", "-a" };

    public static List<string> BuildArgs(IReadOnlyList<string> testArgs)
    {
        var result = new List<string>();
        for (var i = 0; i < testArgs.Count; i++)
        {
            var a = testArgs[i];
            if (a == "--") break;
            if (TestOnlyWithValue.Contains(a)) { i++; continue; }
            if (a.StartsWith("--blame", StringComparison.OrdinalIgnoreCase) || a.Equals("--no-build", StringComparison.OrdinalIgnoreCase) || a.Equals("--list-tests", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(a);
        }
        return result;
    }

    private int DotnetTest(Part part)
    {
        var check = part.Check;
        var common = BuildArgs(check.Run.Skip(2).ToList());
        State.Current = "building";
        Save();
        var build = new List<string> { "dotnet", "build" };
        build.AddRange(common);
        if (!common.Contains("--nologo")) build.Add("--nologo");
        var code = Execute(build, null);
        if (code != 0 || _stopRequested) return code;
        var list = new List<string> { "dotnet", "test" };
        list.AddRange(common);
        list.AddRange(part.Extra);
        list.AddRange(["--no-build", "--list-tests"]);
        var lines = new List<string>();
        State.Current = "counting tests";
        Save();
        Execute(list, lines.Add);
        _before = State.Passed + State.Failed + State.Skipped;
        State.TotalIsGuess = false;
        State.Total = OutputParser.CountListed(lines);
        Log($"TOTAL    {State.Total} test(s) in this check");
        var run = part.Command;
        if (!run.Contains("--no-build")) run.Add("--no-build");
        run.AddRange(["--logger", "console;verbosity=normal"]);
        return Execute(run, null, parse: true);
    }

    private int Generic(Part part)
    {
        _before = State.Passed + State.Failed + State.Skipped;
        State.Total = _history.GetValueOrDefault(part.Title)?.Count ?? 0;
        State.TotalIsGuess = true;
        return Execute(part.Command, null, parse: true);
    }

    private int Execute(List<string> command, Action<string>? collect, bool parse = false)
    {
        var info = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in command.Skip(1)) info.ArgumentList.Add(a);
        foreach (var key in info.Environment.Keys.Where(InheritedBuildSetting).ToList()) info.Environment.Remove(key);
        info.Environment["TESTGATE"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        using var p = Process.Start(info) ?? throw new InvalidOperationException("could not start " + command[0]);
        Native.Assign(_job, p.Handle);
        p.StandardInput.Close();
        var parser = new OutputParser();
        var basePassed = State.Passed;
        var baseFailed = State.Failed;
        var baseSkipped = State.Skipped;
        var tail = new Queue<string>();
        var lastOutput = DateTime.UtcNow;
        void Line(string? line)
        {
            if (line is null) return;
            lastOutput = DateTime.UtcNow;
            lock (_gate)
            {
                _full.WriteLine(line);
                tail.Enqueue(line);
                if (tail.Count > 30) tail.Dequeue();
            }
            collect?.Invoke(line);
            if (!parse) return;
            bool counted;
            string? important;
            lock (parser) counted = parser.Feed(line, out important);
            if (important is not null) lock (_gate) _log.WriteLine(important);
            if (!counted) return;
            State.Passed = basePassed + parser.Passed;
            State.Failed = baseFailed + parser.Failed;
            State.Skipped = baseSkipped + parser.Skipped;
            State.Current = parser.Current;
            if (parser.Failures.Count > 0) State.Failures = [.. State.Failures.Union(parser.Failures).Take(50)];
            Progress();
        }
        p.OutputDataReceived += (_, e) => Line(e.Data);
        p.ErrorDataReceived += (_, e) => Line(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        var limit = HangLimit();
        while (!p.WaitForExit(1000))
        {
            if (_frozen) { lastOutput = DateTime.UtcNow; continue; }
            if (DateTime.UtcNow - lastOutput < limit) continue;
            var last = string.IsNullOrEmpty(State.Current) ? "(no test name seen)" : State.Current;
            var message = $"HUNG     no output for {(int)limit.TotalMinutes} minutes; stopped. Last test seen: {last}";
            Log(message);
            State.Failures = [.. State.Failures.Append($"HUNG after {last}: no output for {(int)limit.TotalMinutes} minutes").Take(50)];
            State.Failed++;
            Native.Kill(_job);
            p.WaitForExit();
            return 1;
        }
        p.WaitForExit();
        if (_stopRequested || _gameCameUp && _windowsPart) return -1;
        if (p.ExitCode != 0 && parser.Failed == 0)
            lock (_gate)
            {
                _log.WriteLine($"  OUTPUT   last lines of \"{string.Join(' ', command)}\" (full log: {Gate.FullLogPath(_root)}):");
                foreach (var t in tail) _log.WriteLine("      " + t);
            }
        return p.ExitCode;
    }
}
