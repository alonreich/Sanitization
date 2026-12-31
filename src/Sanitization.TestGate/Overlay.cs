using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Sanitization.TestGate;

public sealed class OverlayApp : Application
{
    public static Host? Host { get; set; }

    public static int Result { get; private set; } = Exit.Error;

    public override void Initialize()
    {
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Host is { } host)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new Overlay(host);
            window.Show();
            new Thread(() =>
            {
                Result = host.Run();
                Dispatcher.UIThread.Post(() => window.Finish(Result, () => desktop.Shutdown(Result)));
            }) { IsBackground = true }.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }
}

public sealed class Overlay : Window
{
    private static readonly IBrush Surface = Brush.Parse("#1e293b");
    private static readonly IBrush Panel = Brush.Parse("#273548");
    private static readonly IBrush Muted = Brush.Parse("#94a3b8");
    private static readonly IBrush Text = Brush.Parse("#e2e8f0");
    private static readonly IBrush Accent = Brush.Parse("#60a5fa");
    private static readonly IBrush Good = Brush.Parse("#4ade80");
    private static readonly IBrush Bad = Brush.Parse("#f87171");
    private static readonly IBrush Warn = Brush.Parse("#fbbf24");

    private readonly Host _host;
    private readonly TextBlock _title = Label(17, FontWeight.Bold);
    private readonly TextBlock _status = Label(13, FontWeight.SemiBold);
    private readonly TextBlock _check = Label(13);
    private readonly TextBlock _current = Label(12);
    private readonly TextBlock _counts = Label(13, FontWeight.SemiBold);
    private readonly TextBlock _percent = Label(22, FontWeight.Bold);
    private readonly TextBlock _failures = Label(12);
    private readonly TextBlock _left = Label(12);
    private readonly TextBlock _notRun = Label(12);
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100, Height = 14, Foreground = Accent, Background = Panel };
    private readonly Button _pause = Action("⏸  Pause");
    private readonly Button _stop = Action("⏹  Stop");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly OverlaySettings _settings;
    private readonly Button _mute = new() { FontSize = 18, Padding = new Thickness(8, 4), Background = Brush.Parse("#273548"), Foreground = Brush.Parse("#e2e8f0"), Focusable = false, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 90, Focusable = false };
    private readonly TextBlock _volumeText = Label(11);
    private readonly AutoResetEvent _audioWake = new(false);
    private volatile bool _done;
    private bool _placed;
    private int _slot;
    private Game? _movedFor;
    private PixelPoint? _home;
    private bool _moving;
    private bool _strip;

    public Overlay(Host host)
    {
        _host = host;
        _settings = OverlaySettings.Load(host.State.Root);
        Title = "Tests - " + host.State.Project;
        Width = _settings.Width;
        MinWidth = OverlaySettings.MinWidth;
        MinHeight = OverlaySettings.MinHeight;
        if (_settings.Height is { } savedHeight) { Height = savedHeight; SizeToContent = SizeToContent.Manual; }
        else SizeToContent = SizeToContent.Height;
        CanResize = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowDecorations = Avalonia.Controls.WindowDecorations.BorderOnly;
        Background = Surface;
        _failures.Foreground = Bad;
        _failures.MaxLines = 4;
        _current.Foreground = Muted;
        _check.Foreground = Text;
        _pause.Click += (_, _) => Gate.SetPaused(host.State.Root, !Gate.IsPaused(host.State.Root));
        _stop.Click += (_, _) => { Gate.SetStopped(host.State.Root); host.RequestStop(); };
        _title.Text = "Tests  ·  " + host.State.Project;
        _title.TextWrapping = TextWrapping.NoWrap;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.HorizontalAlignment = HorizontalAlignment.Center;
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.Margin = new Thickness(44, 0);
        _title.IsHitTestVisible = false;
        _left.Foreground = Muted;
        _left.HorizontalAlignment = HorizontalAlignment.Right;
        _notRun.Foreground = Warn;
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,*"), Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(_pause);
        Grid.SetColumn(_stop, 2);
        buttons.Children.Add(_stop);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _status.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_status);
        var numbers = new StackPanel { Children = { _percent, _left } };
        _percent.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(numbers, 1);
        header.Children.Add(numbers);
        var strip = TitleBar();
        _volume.Value = _settings.Volume;
        ToolTip.SetTip(_volume, "Volume of the sound the tests make (only theirs, not the rest of the PC).");
        ToolTip.SetTip(_mute, "Mute or unmute the sound the tests make.");
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty) return;
            _settings.Volume = (int)Math.Round(_volume.Value);
            if (_settings.Volume > 0 && _settings.Muted && e.OldValue is double old && old < _volume.Value) _settings.Muted = false;
            AudioChanged();
        };
        _mute.Click += (_, _) => { _settings.Muted = !_settings.Muted; AudioChanged(); };
        var sound = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), Margin = new Thickness(16, 0, 12, 0) };
        sound.Children.Add(_volume);
        _volumeText.Foreground = Muted;
        _volumeText.HorizontalAlignment = HorizontalAlignment.Center;
        _volumeText.Margin = new Thickness(0, 4, 0, 4);
        Grid.SetRow(_volumeText, 1);
        sound.Children.Add(_volumeText);
        Grid.SetRow(_mute, 2);
        sound.Children.Add(_mute);
        var main = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                header, _bar, _counts, _check, _current, _notRun, _failures, buttons,
                new TextBlock { Text = "Pause freezes this project's tests at once. Stop ends them; the AI agent then works without tests and reminds you at the end. Other projects are not affected.", FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap },
            },
        };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        body.Children.Add(new ScrollViewer { Content = main, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Grid.SetColumn(sound, 1);
        body.Children.Add(sound);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        layout.Children.Add(strip);
        Grid.SetRow(body, 1);
        layout.Children.Add(body);
        var frame = new Border
        {
            BorderBrush = Brush.Parse("#475569"), BorderThickness = new Thickness(1), Margin = new Thickness(3),
            Child = new Border { BorderBrush = Brush.Parse("#334155"), BorderThickness = new Thickness(1), Margin = new Thickness(2), Padding = new Thickness(14, 0, 14, 14), Child = layout },
        };
        var root = new Grid();
        root.Children.Add(new Border { BorderBrush = Accent, BorderThickness = new Thickness(0, 4, 0, 0), Child = frame });
        foreach (var handle in ResizeHandles()) root.Children.Add(handle);
        Content = root;
        ShowSound();
        Place();
        KeepOffTheGame();
        Opened += (_, _) => { Native.NoActivate(TryGetPlatformHandle()?.Handle ?? 0); _placed = true; };
        PositionChanged += (_, e) =>
        {
            if (!_placed || _moving || _strip) return;
            _home = null;
            _movedFor = _host.Game;
            if (_slot != 0) return;
            _settings.X = e.Point.X;
            _settings.Y = e.Point.Y;
            _settings.Save(_host.State.Root);
        };
        Resized += (_, e) =>
        {
            if (!_placed || _strip || e.Reason != WindowResizeReason.User) return;
            _settings.Width = e.ClientSize.Width;
            _settings.Height = e.ClientSize.Height;
            _settings.Save(_host.State.Root);
        };
        Closed += (_, _) => { _done = true; _audioWake.Set(); };
        new Thread(AudioLoop) { IsBackground = true, Name = "test-audio" }.Start();
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    private Border TitleBar()
    {
        var idle = Brush.Parse("#334155");
        var hover = Brush.Parse("#41536d");
        var row = new Grid();
        row.Children.Add(Dots(HorizontalAlignment.Left));
        row.Children.Add(_title);
        row.Children.Add(Dots(HorizontalAlignment.Right));
        var bar = new Border
        {
            Height = 40, Margin = new Thickness(-14, 0, -14, 10), Background = idle, BorderBrush = Brush.Parse("#475569"), BorderThickness = new Thickness(0, 0, 0, 1),
            Cursor = new Cursor(StandardCursorType.SizeAll), Child = row,
        };
        ToolTip.SetTip(bar, "Drag anywhere on this bar to move the window. Drag any edge or corner to resize it. Place, size and screen are remembered.");
        bar.PointerEntered += (_, _) => bar.Background = hover;
        bar.PointerExited += (_, _) => bar.Background = idle;
        bar.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        return bar;
    }

    private static TextBlock Dots(HorizontalAlignment side) => new()
    {
        Text = "⣿", FontSize = 20, Foreground = Muted, Margin = new Thickness(12, 0), HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };

    private IEnumerable<Control> ResizeHandles()
    {
        const double edge = 7, corner = 18;
        var idle = Brush.Parse("#00000000");
        var hover = Brush.Parse("#5560a5fa");
        Control Handle(WindowEdge to, StandardCursorType cursor, HorizontalAlignment h, VerticalAlignment v, double width, double height, string? glyph = null)
        {
            var b = new Border { Background = idle, Cursor = new Cursor(cursor), HorizontalAlignment = h, VerticalAlignment = v, ZIndex = 10 };
            if (!double.IsNaN(width)) b.Width = width;
            if (!double.IsNaN(height)) b.Height = height;
            if (glyph is not null) b.Child = new TextBlock { Text = glyph, FontSize = 13, Foreground = Muted, HorizontalAlignment = h, VerticalAlignment = v, Margin = new Thickness(1, 0, 1, -2) };
            b.PointerEntered += (_, _) => b.Background = hover;
            b.PointerExited += (_, _) => b.Background = idle;
            b.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginResizeDrag(to, e); };
            return b;
        }
        yield return Handle(WindowEdge.West, StandardCursorType.LeftSide, HorizontalAlignment.Left, VerticalAlignment.Stretch, edge, double.NaN);
        yield return Handle(WindowEdge.East, StandardCursorType.RightSide, HorizontalAlignment.Right, VerticalAlignment.Stretch, edge, double.NaN);
        yield return Handle(WindowEdge.North, StandardCursorType.TopSide, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, edge);
        yield return Handle(WindowEdge.South, StandardCursorType.BottomSide, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, edge);
        yield return Handle(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Top, edge, edge);
        yield return Handle(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, HorizontalAlignment.Right, VerticalAlignment.Top, edge, edge);
        yield return Handle(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Bottom, corner, corner, "◣");
        yield return Handle(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, HorizontalAlignment.Right, VerticalAlignment.Bottom, corner, corner, "◢");
    }

    private static TextBlock Label(double size, FontWeight weight = FontWeight.Normal) =>
        new() { FontSize = size, FontWeight = weight, Foreground = Text, TextWrapping = TextWrapping.Wrap };

    private static Button Action(string text) => new()
    {
        Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
        FontSize = 15, FontWeight = FontWeight.SemiBold, Padding = new Thickness(0, 9), Background = Panel, Foreground = Text, Focusable = false,
    };

    private void Place()
    {
        var all = Screens.All;
        var target = all.FirstOrDefault(s => !s.IsPrimary) ?? Screens.Primary ?? all.FirstOrDefault();
        if (target is null) return;
        var secondary = !target.IsPrimary;
        Topmost = secondary;
        var slot = Math.Max(0, Gate.Running(withFailedWindows: true).Count(r => r.Pid != Environment.ProcessId));
        _slot = slot;
        if (_settings.X is { } x && _settings.Y is { } y && all.Any(sc => sc.WorkingArea.Contains(new PixelPoint(x + 40, y + 20))))
        {
            var here = all.First(sc => sc.WorkingArea.Contains(new PixelPoint(x + 40, y + 20)));
            Topmost = !here.IsPrimary;
            Width = Math.Min(Width, Math.Max(OverlaySettings.MinWidth, (here.WorkingArea.Right - x) / here.Scaling));
            var step = (int)(((_settings.Height ?? 330) + 16) * here.Scaling);
            Position = new PixelPoint(x, Math.Max(here.WorkingArea.Y, y - slot * step));
            return;
        }
        var scale = target.Scaling;
        var area = target.WorkingArea;
        Width = Math.Min(Width, Math.Max(OverlaySettings.MinWidth, area.Width / scale - 32));
        var width = (int)(Width * scale);
        var height = (int)(330 * scale);
        var margin = (int)(16 * scale);
        Position = new PixelPoint(area.Right - width - margin, Math.Max(area.Y, area.Bottom - height - margin - slot * (height + margin)));
    }

    private void KeepOffTheGame()
    {
        if (_strip) return;
        var game = _host.Game;
        if (game is null)
        {
            _movedFor = null;
            if (_home is not { } home) return;
            _home = null;
            MoveTo(home);
            return;
        }
        if (_movedFor?.Pid == game.Pid || Screens.All.Count < 2) return;
        var place = GameWatch.Place(game);
        var gameScreen = (place is { } m ? Screens.All.FirstOrDefault(s => s.Bounds.Contains(new PixelPoint(m.X, m.Y))) : null) ?? Screens.Primary;
        var here = Screens.All.FirstOrDefault(s => s.WorkingArea.Contains(new PixelPoint(Position.X + 40, Position.Y + 20)));
        if (gameScreen is null || here is null || here.Bounds != gameScreen.Bounds) return;
        var other = Screens.All.First(s => s.Bounds != gameScreen.Bounds);
        _home ??= Position;
        _movedFor = game;
        var area = other.WorkingArea;
        var height = (int)((Bounds.Height > 0 ? Bounds.Height : _settings.Height ?? 330) * other.Scaling);
        var margin = (int)(16 * other.Scaling);
        MoveTo(new PixelPoint(Math.Max(area.X, area.Right - (int)(Width * other.Scaling) - margin), Math.Max(area.Y, area.Bottom - (height + margin) * (_slot + 1))));
    }

    private void MoveTo(PixelPoint to)
    {
        _moving = true;
        Position = to;
        Topmost = Screens.All.FirstOrDefault(s => s.WorkingArea.Contains(new PixelPoint(to.X + 40, to.Y + 20))) is { IsPrimary: false };
        Dispatcher.UIThread.Post(() => _moving = false, DispatcherPriority.Background);
    }

    private void AudioChanged()
    {
        _settings.Save(_host.State.Root);
        ShowSound();
        _audioWake.Set();
    }

    private void ShowSound()
    {
        var playing = _host.Game is not null;
        _mute.Content = playing || _settings.Muted || _settings.Volume == 0 ? "🔇" : "🔊";
        _volumeText.Text = playing ? "game" : _settings.Muted ? "muted" : _settings.Volume + "%";
    }

    private void AudioLoop()
    {
        TestAudio.InitThread();
        while (!_done)
        {
            try { TestAudio.Apply(_host.TestProcesses(), _settings.Volume, _settings.Muted || _host.Game is not null); }
            catch (Exception) when (!_done) { }
            _audioWake.WaitOne(_host.Game is null ? 1000 : 250);
        }
    }

    private void Refresh()
    {
        KeepOffTheGame();
        ShowSound();
        var s = _host.State;
        var paused = s.Phase == "paused";
        _bar.Value = s.Percent;
        _bar.IsIndeterminate = s.Percent == 0 && s.Total == 0 && !paused && !s.Final;
        _bar.Foreground = paused ? Warn : s.Failed > 0 ? Bad : Accent;
        _percent.Text = s.Percent + "%";
        _status.Text = s.Phase switch
        {
            "paused" => "PAUSED  ·  press Play to continue",
            "running" or "starting" => s.Game.Length > 0 ? $"RUNNING QUIETLY  ·  {s.Game} is open" : "RUNNING",
            _ => s.Phase.ToUpperInvariant(),
        };
        _status.Foreground = paused ? Warn : s.Failed > 0 ? Bad : Accent;
        _check.Text = s.CheckCount > 0 ? $"Check {s.CheckIndex} of {s.CheckCount}:  {s.Check}" : "Preparing...";
        _current.Text = s.Current.Length > 0 ? "Now: " + s.Current : " ";
        var left = s.Total > 0 ? Math.Max(0, s.Total - s.Passed - s.Failed - s.Skipped) : -1;
        _counts.Text = $"✔ {s.Passed} passed    ✖ {s.Failed} failed    ↷ {s.Skipped} skipped" + (left >= 0 ? $"    ⧗ {(s.TotalIsGuess ? "about " : "")}{left} left" : "");
        _failures.Text = s.Failures.Count > 0 ? "Failed: " + string.Join(", ", s.Failures.TakeLast(4).Select(f => f.Length > 60 ? f[^60..] : f)) : "";
        _failures.IsVisible = s.Failures.Count > 0;
        _left.Text = paused || s.Final ? "" : History.Say(s.SecondsLeft);
        _notRun.IsVisible = s.NotRun > 0;
        _notRun.Text = $"⏳ {s.NotRun} waiting until you finish playing (they open windows)";
        _pause.Content = paused ? "▶  Play" : "⏸  Pause";
        _pause.Background = paused ? Brush.Parse("#14532d") : Panel;
    }

    public void Finish(int result, Action close)
    {
        Refresh();
        _timer.Stop();
        _pause.IsEnabled = false;
        _stop.IsEnabled = false;
        _done = true;
        _audioWake.Set();
        _bar.Foreground = result == Exit.Passed ? Good : result is Exit.Stopped or Exit.LeftOver ? Warn : Bad;
        _status.Foreground = _bar.Foreground;
        _status.Text = result switch
        {
            Exit.Passed => "ALL PASSED  ·  closing in a few seconds",
            Exit.LeftOver => "THE REST PASSED  ·  the AI agent knows which tests wait for the end of your game",
            Exit.Stopped => "STOPPED by you  ·  the AI agent will work without tests",
            Exit.Failed => "SOME TESTS FAILED  ·  the AI agent sees the list",
            _ => "COULD NOT RUN  ·  the AI agent sees why",
        };
        if (result is Exit.Failed or Exit.Error) DispatcherTimer.RunOnce(() => Shrink(result, close), TimeSpan.FromSeconds(12));
        else DispatcherTimer.RunOnce(close, TimeSpan.FromSeconds(result == Exit.Passed ? 5 : 12));
    }

    public static string StripText(RunState s, int result) =>
        result == Exit.Failed
            ? $"✖  {s.Project}:  {(s.Failed > 0 ? $"{s.Failed} failed" : "a check failed")}{(s.Failures.Count > 0 ? "  ·  " + s.Failures[^1] : "")}"
            : $"✖  {s.Project}:  the tests could not run";

    private void Shrink(int result, Action close)
    {
        _strip = true;
        _timer.Stop();
        var state = _host.State;
        var text = Label(13, FontWeight.SemiBold);
        text.Text = StripText(state, result);
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.VerticalAlignment = VerticalAlignment.Center;
        var hint = Label(11);
        hint.Text = "click to close";
        hint.Foreground = Muted;
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(14, 0, 0, 0);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(text);
        Grid.SetColumn(hint, 1);
        row.Children.Add(hint);
        var strip = new Border { Background = Surface, BorderBrush = Bad, BorderThickness = new Thickness(4, 1, 1, 1), Padding = new Thickness(12, 0), Cursor = new Cursor(StandardCursorType.Hand), Child = row };
        ToolTip.SetTip(strip, string.Join("\n", state.Failures.TakeLast(12)));
        strip.PointerPressed += (_, _) => close();
        SizeToContent = SizeToContent.Manual;
        MinWidth = 0;
        MinHeight = 0;
        Content = strip;
        Width = Math.Min(Width, 560);
        Height = 40;
        var watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        watch.Tick += (_, _) => { if (Gate.Read(state.Root) is { } now && now.Pid != Environment.ProcessId) { watch.Stop(); close(); } };
        watch.Start();
    }
}
