using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MyMusicLibrary;

public sealed class MainForm : Form
{
    public const string WindowTitle = "NYXORA";

    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;

    private readonly string _root;
    private readonly string _stateFile;
    private readonly string _webDataDir;
    private readonly WebView2 _web = new();
    private readonly Icon _appIcon;
    private LocalServer? _server;
    private NotifyIcon? _tray;
    private bool _mini;
    private bool _pin;
    private bool _full;
    private bool _startFull;
    private bool _forceClose;
    private Rectangle _normalBounds = Rectangle.Empty;
    private FormWindowState _normalState = FormWindowState.Normal;
    private bool _started;

    public MainForm()
    {
        _root = AppContext.BaseDirectory;
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var local = Path.Combine(roaming, "NYXORA");
        var legacy = Path.Combine(roaming, "MyMusicLibrary");
        try
        {
            if (!Directory.Exists(local) && Directory.Exists(legacy))
                Directory.Move(legacy, local);
        }
        catch { }
        Directory.CreateDirectory(local);
        _stateFile = Path.Combine(local, "window.json");
        _webDataDir = Path.Combine(local, "WebView2");

        _appIcon = LoadIcon();

        Text = WindowTitle;
        Icon = _appIcon;
        BackColor = Color.FromArgb(5, 6, 10);
        ForeColor = Color.White;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = MinWindowSize;
        Size = DefaultWindowSize;
        KeyPreview = true;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(5, 6, 10);
        Controls.Add(_web);

        RestoreBoundsFromState();
        BuildTray();

        Load += OnLoaded;
        Shown += (_, _) => _web.Focus();
        FormClosing += OnFormClosing;
    }

    // ------------------------------------------------------------------ setup

    private static double DpiScale()
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            return Math.Max(1.0, g.DpiX / 96.0);
        }
        catch { return 1.0; }
    }

    private static Size MinWindowSize
    {
        get
        {
            var s = DpiScale();
            return new Size((int)Math.Round(1120 * s), (int)Math.Round(700 * s));
        }
    }

    private static Size DefaultWindowSize
    {
        get
        {
            var s = DpiScale();
            var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            return new Size(
                Math.Min((int)Math.Round(1440 * s), wa.Width - 60),
                Math.Min((int)Math.Round(900 * s), wa.Height - 60));
        }
    }

    private Icon LoadIcon()
    {
        try
        {
            var ico = Path.Combine(_root, "app.ico");
            if (File.Exists(ico)) return new Icon(ico);
        }
        catch { }

        try
        {
            var exe = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (exe is not null) return exe;
        }
        catch { }

        return SystemIcons.Application;
    }

    private async void OnLoaded(object? sender, EventArgs e)
    {
        if (_started) return;
        _started = true;

        try
        {
            _server = new LocalServer(_root);
            _server.Start();

            var env = await CoreWebView2Environment.CreateAsync(
                null,
                _webDataDir,
                new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.IsStatusBarEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsPinchZoomEnabled = false;

            core.WebMessageReceived += OnWebMessage;
            core.NavigationCompleted += async (_, args) =>
            {
                if (args.IsSuccess) await PushStateAsync();
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                try { Process.Start(new ProcessStartInfo(args.Uri) { UseShellExecute = true }); } catch { }
            };
            core.DownloadStarting += (_, args) => args.Cancel = true;

            TopMost = _pin;
            if (_startFull)
                EnterFullscreen();
            else if (_normalState == FormWindowState.Maximized)
                WindowState = FormWindowState.Maximized;

            core.Navigate(_server.Url);
            _tray!.Text = WindowTitle;

            var shot = Environment.GetEnvironmentVariable("MML_SHOT");
            if (!string.IsNullOrWhiteSpace(shot)) await CaptureForDebugAsync(core, shot);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "NYXORA could not start.\r\n\r\n" + ex.Message,
                WindowTitle,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            _forceClose = true;
            Close();
        }
    }

    private async Task CaptureForDebugAsync(CoreWebView2 core, string path)
    {
        try
        {
            await Task.Delay(3000);

            var js = Environment.GetEnvironmentVariable("MML_SHOT_JS");
            var jsResult = "";
            if (!string.IsNullOrWhiteSpace(js))
            {
                jsResult = await core.ExecuteScriptAsync(js);
                await Task.Delay(2600);
            }

            var title = await core.ExecuteScriptAsync("document.title + '|' + (window.__mmlerr || '')");
            File.WriteAllText(path + ".txt", title + "\r\nJS: " + jsResult);

            await using (var fs = File.Create(path))
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
        }
        catch { }

        _forceClose = true;
        BeginInvoke(Close);
    }

    private void BuildTray()
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false };
        menu.Items.Add("Show window", null, (_, _) => BringBack());
        menu.Items.Add("Mini player", null, (_, _) => { BringBack(); SetMini(true); });
        menu.Items.Add("Theater view", null, (_, _) => { BringBack(); HostCommand("theater"); });
        menu.Items.Add("Fullscreen (F11)", null, (_, _) => { BringBack(); ToggleFullscreen(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Play / pause", null, (_, _) => HostCommand("toggle"));
        menu.Items.Add("Next track", null, (_, _) => HostCommand("next"));
        menu.Items.Add("Previous track", null, (_, _) => HostCommand("prev"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open songs folder", null, (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_server?.MediaDir ?? Path.Combine(_root, "media")}\"") { UseShellExecute = true }); } catch { }
        });
        menu.Items.Add("Exit", null, (_, _) => { _forceClose = true; Close(); });

        _tray = new NotifyIcon
        {
            Icon = _appIcon,
            Text = WindowTitle,
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => BringBack();
    }

    private void BringBack()
    {
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;

        Show();
        Activate();
        TopMost = false;
        TopMost = _full || _pin || _mini;
        _web.Focus();
    }

    private void HostCommand(string cmd)
    {
        if (_web.CoreWebView2 is null) return;
        _ = _web.CoreWebView2.ExecuteScriptAsync(
            "window.__mmlHostCmd && window.__mmlHostCmd(" + JsonValue.Create(cmd).ToJsonString() + ")");
    }

    // ------------------------------------------------------------------ web messages

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? type = null;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            if (doc.RootElement.TryGetProperty("t", out var t)) type = t.GetString();
        }
        catch { }

        switch (type)
        {
            case "min":
                WindowState = FormWindowState.Minimized;
                break;
            case "max-toggle":
                if (_full)
                {
                    ExitFullscreen();
                    break;
                }
                WindowState = WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal
                    : FormWindowState.Maximized;
                PushState();
                break;
            case "full-toggle":
                ToggleFullscreen();
                break;
            case "close":
                _forceClose = true;
                Close();
                break;
            case "pin-toggle":
                _pin = !_pin;
                TopMost = _mini || _pin;
                PushState();
                break;
            case "mini-toggle":
                SetMini(!_mini);
                break;
        }
    }

    private string StateJson()
        => "{\"mini\":" + B(_mini) + ",\"pin\":" + B(_pin)
            + ",\"max\":" + B(!_full && WindowState == FormWindowState.Maximized)
            + ",\"full\":" + B(_full) + "}";

    private static string B(bool v) => v ? "true" : "false";

    private void PushState() => _ = PushStateAsync();

    private async Task PushStateAsync()
    {
        if (_web.CoreWebView2 is null) return;
        try
        {
            await _web.CoreWebView2.ExecuteScriptAsync(
                "window.__hostState && window.__hostState(" + StateJson() + ")");
        }
        catch { }
    }

    // ------------------------------------------------------------------ mini player

    private void SetMini(bool on)
    {
        if (on == _mini)
        {
            PushState();
            return;
        }

        if (on)
        {
            if (_full)
            {
                _full = false;
                TopMost = _pin;
                MinimumSize = MinWindowSize;
                if (_normalBounds.Width > 200 && _normalBounds.Height > 200)
                {
                    Bounds = _normalBounds;
                    if (_normalState == FormWindowState.Maximized)
                        WindowState = FormWindowState.Maximized;
                }
            }

            _normalState = WindowState == FormWindowState.Normal ? FormWindowState.Normal : FormWindowState.Maximized;
            _normalBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;

            _mini = true;
            WindowState = FormWindowState.Normal;

            var scale = DeviceDpi / 96.0;
            var miniSize = new Size((int)Math.Round(484 * scale), (int)Math.Round(182 * scale));
            MinimumSize = miniSize;
            TopMost = true;

            var area = Screen.FromControl(this).WorkingArea;
            Size = miniSize;
            Location = new Point(area.Right - Width - 28, area.Bottom - Height - 28);
        }
        else
        {
            _mini = false;
            MinimumSize = MinWindowSize;
            TopMost = _pin;

            if (_normalBounds.Width > 200 && _normalBounds.Height > 200)
            {
                Bounds = _normalBounds;
                if (_normalState == FormWindowState.Maximized)
                    WindowState = FormWindowState.Maximized;
            }
        }

        PushState();
        Activate();
    }

    // ------------------------------------------------------------------ fullscreen

    private void ToggleFullscreen()
    {
        if (_full) ExitFullscreen();
        else EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_full || _mini) return;

        if (WindowState == FormWindowState.Normal) _normalBounds = Bounds;
        _normalState = WindowState == FormWindowState.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;

        _full = true;
        WindowState = FormWindowState.Normal;
        MinimumSize = Size.Empty;
        TopMost = true;
        var b = Screen.FromControl(this).Bounds;
        Bounds = b;
        try
        {
            // A borderless form that still owns WS_THICKFRAME keeps thin invisible
            // resize borders, so the client area would stop ~8px short of the screen
            // edges. Grow the window by that padding so the page covers the monitor.
            var cr = RectangleToScreen(ClientRectangle);
            if (cr != b)
            {
                Bounds = new Rectangle(
                    Bounds.X - (cr.X - b.X),
                    Bounds.Y - (cr.Y - b.Y),
                    b.Width + (Bounds.Width - cr.Width),
                    b.Height + (Bounds.Height - cr.Height));
            }
        }
        catch { }
        try { TryRoundCorners(); } catch { }

        PushState();
        Activate();
    }

    private void ExitFullscreen()
    {
        if (!_full) return;

        _full = false;
        TopMost = _mini || _pin;
        MinimumSize = MinWindowSize;
        if (_normalBounds.Width > 200 && _normalBounds.Height > 200)
        {
            Bounds = _normalBounds;
            if (_normalState == FormWindowState.Maximized)
                WindowState = FormWindowState.Maximized;
        }

        PushState();
        Activate();
    }

    // ------------------------------------------------------------------ window chrome

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TryRoundCorners();
    }

    private void TryRoundCorners()
    {
        try
        {
            if (Environment.OSVersion.Version.Build < 22000) return;
            var pref = _full ? 1 : 2; // DWMWCP_DONOTROUND in fullscreen, DWMWCP_ROUND otherwise
            DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
            var dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
        }
        catch { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized && !_mini && IsHandleCreated && !IsDisposed)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (WindowState == FormWindowState.Minimized && !_mini) SetMini(true);
                }));
            }
            catch { }
        }
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (m.Msg == WM_GETMINMAXINFO)
        {
            var screen = Screen.FromHandle(Handle);
            var wa = screen.WorkingArea;
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(m.LParam);
            mmi.ptMaxPosition.X = wa.Left - screen.Bounds.Left;
            mmi.ptMaxPosition.Y = wa.Top - screen.Bounds.Top;
            mmi.ptMaxSize.X = wa.Width;
            mmi.ptMaxSize.Y = wa.Height;
            Marshal.StructureToPtr(mmi, m.LParam, false);
            m.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref m);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ------------------------------------------------------------------ state

    private void RestoreBoundsFromState()
    {
        try
        {
            if (File.Exists(_stateFile))
            {
                var json = JsonNode.Parse(File.ReadAllText(_stateFile)) as JsonObject;
                if (json is not null)
                {
                    var x = json["x"]?.GetValue<int>() ?? 0;
                    var y = json["y"]?.GetValue<int>() ?? 0;
                    var w = json["w"]?.GetValue<int>() ?? 0;
                    var h = json["h"]?.GetValue<int>() ?? 0;
                    _pin = json["pin"]?.GetValue<bool>() ?? false;
                    _startFull = json["full"]?.GetValue<bool>() ?? false;

                    if (w >= 1000 && h >= 640)
                    {
                        var rect = new Rectangle(x, y, w, h);
                        if (IsOnScreen(rect))
                        {
                            Bounds = rect;
                            _normalBounds = rect;
                            if (json["max"]?.GetValue<bool>() == true)
                                _normalState = FormWindowState.Maximized;
                        }
                    }
                }
            }
        }
        catch { }

        if (_normalBounds == Rectangle.Empty)
        {
            // First run: fill the desktop instead of opening in a small window.
            var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            Bounds = new Rectangle(wa.Left, wa.Top, Math.Max(MinWindowSize.Width, wa.Width - 40), Math.Max(MinWindowSize.Height, wa.Height - 40));
            _normalBounds = Bounds;
            _normalState = FormWindowState.Maximized;
        }
    }

    private static bool IsOnScreen(Rectangle r)
    {
        foreach (var screen in Screen.AllScreens)
        {
            var inter = Rectangle.Intersect(screen.WorkingArea, r);
            if (inter.Width > 200 && inter.Height > 150) return true;
        }
        return false;
    }

    private void SaveState()
    {
        try
        {
            var b = (!_mini && !_full && WindowState == FormWindowState.Normal) ? Bounds : _normalBounds;
            if (b.Width < 200 || b.Height < 200) b = _normalBounds;
            var json = new JsonObject
            {
                ["x"] = b.X,
                ["y"] = b.Y,
                ["w"] = b.Width,
                ["h"] = b.Height,
                ["max"] = _full
                    ? _normalState == FormWindowState.Maximized
                    : (WindowState == FormWindowState.Maximized || (_mini && _normalState == FormWindowState.Maximized)),
                ["pin"] = _pin,
                ["full"] = _full
            };
            File.WriteAllText(_stateFile, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        SaveState();

        try { _tray?.Dispose(); } catch { }
        try { _server?.Dispose(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _tray?.Dispose(); } catch { }
            try { _server?.Dispose(); } catch { }
            try { _web.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
