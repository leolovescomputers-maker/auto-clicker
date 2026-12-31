using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetKeyNameText(int lParam, StringBuilder name, int size);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
}

static class KeyInfo
{
    // Keys that share a scan code with the number pad and need the "extended" flag.
    public static bool IsExtended(Keys key)
    {
        switch (key)
        {
            case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
            case Keys.Home: case Keys.End: case Keys.PageUp: case Keys.PageDown:
            case Keys.Insert: case Keys.Delete: case Keys.Divide: case Keys.NumLock:
                return true;
        }
        return false;
    }

    public static byte Scan(Keys key) { return (byte)Native.MapVirtualKey((uint)key, 0); }

    public static string Name(Keys key)
    {
        StringBuilder name = new StringBuilder(64);
        int code = (Scan(key) << 16) | (IsExtended(key) ? 1 << 24 : 0);
        return Native.GetKeyNameText(code, name, name.Capacity) > 0 ? name.ToString() : key.ToString();
    }
}

// Remembers options between runs as simple name=value lines.
static class Settings
{
    public static string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoClicker", "settings.txt");

    public static Dictionary<string, string> Load()
    {
        Dictionary<string, string> values = new Dictionary<string, string>();
        try
        {
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) values[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
        }
        catch (IOException) { }                 // first run, or unreadable: use defaults
        catch (UnauthorizedAccessException) { }
        return values;
    }

    public static void Save(Dictionary<string, string> values)
    {
        try
        {
            List<string> lines = new List<string>();
            foreach (KeyValuePair<string, string> v in values) lines.Add(v.Key + "=" + v.Value);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllLines(FilePath, lines.ToArray());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

// Clicks, presses a key or jiggles the mouse on a background thread so the window and hotkey stay responsive.
class Clicker
{
    public int IntervalMs = 100;
    public int RandomMs;            // up to this much extra wait, chosen each time
    public int Button = 0;          // 0 left, 1 right, 2 middle
    public Keys Key = Keys.None;    // if set, press this key instead of clicking
    public int Jiggle;              // if above 0, move the mouse this many pixels and back instead
    public bool DoubleClick;
    public Keys[] Modifiers = new Keys[0];  // held down around each press
    public bool Hold;               // keep it held down until stopped
    public long Limit;              // 0 = until stopped
    public int DelaySeconds;        // wait this long before starting
    public long MaxMs;              // stop after this long, 0 = no time limit
    public Point? Position;         // null = wherever the cursor is
    public IntPtr OwnWindow;        // never click or type into our own window

    static readonly uint[] Down = { 0x0002, 0x0008, 0x0020 };
    static readonly uint[] Up = { 0x0004, 0x0010, 0x0040 };

    readonly ManualResetEvent stop = new ManualResetEvent(true);
    Thread thread;
    long count;
    volatile int secondsLeft;
    readonly Random random = new Random();

    public long Count { get { return Interlocked.Read(ref count); } }
    public bool Running { get { return thread != null && thread.IsAlive; } }

    public int SecondsLeft { get { return secondsLeft; } }

    public void Start()
    {
        if (Running) return;
        Interlocked.Exchange(ref count, 0);
        secondsLeft = DelaySeconds;
        stop.Reset();
        thread = new Thread(Run);
        thread.IsBackground = true;
        thread.Start();
    }

    public void Stop()
    {
        stop.Set();
        if (thread != null) thread.Join(1000);
    }

    void Run()
    {
        Native.timeBeginPeriod(1);
        try
        {
            while (secondsLeft > 0)
            {
                if (stop.WaitOne(1000)) return;
                secondsLeft--;
            }
            if (Hold) { RunHold(); return; }
            Stopwatch clock = Stopwatch.StartNew();
            long next = 0;
            while (MaxMs == 0 || clock.ElapsedMilliseconds < MaxMs)
            {
                if (Jiggle > 0 ? JiggleOnce() : Key != Keys.None ? PressOnce() : ClickOnce())
                {
                    long done = Interlocked.Increment(ref count);
                    if (Limit > 0 && done >= Limit) return;
                }
                // Schedule from the clock so delays don't add up; don't burst to catch up.
                next = Math.Max(next + IntervalMs + random.Next(RandomMs + 1), clock.ElapsedMilliseconds);
                int wait = (int)Math.Max(1, next - clock.ElapsedMilliseconds);
                if (MaxMs > 0) wait = (int)Math.Max(1, Math.Min(wait, MaxMs - clock.ElapsedMilliseconds));
                if (stop.WaitOne(wait)) return;
            }
        }
        finally { Native.timeEndPeriod(1); }
    }

    void RunHold()
    {
        Stopwatch clock = Stopwatch.StartNew();
        bool down = false;
        long repeatAt = 0;
        if (Key == Keys.None && Position.HasValue) Native.SetCursorPos(Position.Value.X, Position.Value.Y);
        try
        {
            do
            {
                bool own = OnOwnWindow();
                if (own && down)
                {
                    // Let go over our own window so Stop can be clicked.
                    Send(false);
                    SendModifiers(false);
                    down = false;
                }
                else if (!own && !down)
                {
                    SendModifiers(true);
                    Send(true);
                    down = true;
                    Interlocked.Exchange(ref count, 1);
                    repeatAt = clock.ElapsedMilliseconds + 500;
                }
                else if (down && Key != Keys.None && clock.ElapsedMilliseconds >= repeatAt)
                {
                    Send(true); // repeat like a real held key
                    repeatAt = clock.ElapsedMilliseconds + 33;
                }
            } while ((MaxMs == 0 || clock.ElapsedMilliseconds < MaxMs) && !stop.WaitOne(10));
        }
        finally { if (down) { Send(false); SendModifiers(false); } }
    }

    bool OnOwnWindow()
    {
        if (Key != Keys.None) return Native.GetForegroundWindow() == OwnWindow;
        Native.POINT p;
        return !Native.GetCursorPos(out p) || Native.GetAncestor(Native.WindowFromPoint(p), 2) == OwnWindow;
    }

    void Send(bool down)
    {
        if (Key != Keys.None) SendKey(Key, down);
        else Native.mouse_event(down ? Down[Button] : Up[Button], 0, 0, 0, UIntPtr.Zero);
    }

    void SendModifiers(bool down)
    {
        foreach (Keys m in Modifiers) SendKey(m, down);
    }

    static void SendKey(Keys key, bool down)
    {
        uint flags = (KeyInfo.IsExtended(key) ? 1u : 0u) | (down ? 0u : 2u);
        Native.keybd_event((byte)key, KeyInfo.Scan(key), flags, UIntPtr.Zero);
    }

    bool JiggleOnce()
    {
        Native.POINT start, moved, now;
        if (!Native.GetCursorPos(out start)) return false;
        // Move away from the right edge so there is always room.
        int right = Screen.FromPoint(new Point(start.X, start.Y)).Bounds.Right;
        int dx = start.X + Jiggle * 2 >= right ? -Jiggle : Jiggle;
        // Real mouse input, unlike SetCursorPos, counts as activity.
        Native.mouse_event(0x0001, dx, 0, 0, UIntPtr.Zero);
        Thread.Sleep(20);
        Native.GetCursorPos(out moved);
        Thread.Sleep(50);
        Native.GetCursorPos(out now);
        // Put the cursor back, unless the user is moving it.
        if (now.X == moved.X && now.Y == moved.Y) Native.SetCursorPos(start.X, start.Y);
        return true;
    }

    bool PressOnce()
    {
        if (Native.GetForegroundWindow() == OwnWindow) return false;
        int times = DoubleClick ? 2 : 1;
        // Hold the key briefly: many games miss a press that is released at once.
        int hold = Math.Min(20, IntervalMs / (times * 2));
        byte vk = (byte)Key, scan = KeyInfo.Scan(Key);
        uint ext = KeyInfo.IsExtended(Key) ? 1u : 0u;
        SendModifiers(true);
        for (int i = 0; i < times; i++)
        {
            if (i > 0 && hold > 0) Thread.Sleep(hold);
            Native.keybd_event(vk, scan, ext, UIntPtr.Zero);
            if (hold > 0) Thread.Sleep(hold);
            Native.keybd_event(vk, scan, ext | 2, UIntPtr.Zero);
        }
        SendModifiers(false);
        return true;
    }

    bool ClickOnce()
    {
        if (Position.HasValue) Native.SetCursorPos(Position.Value.X, Position.Value.Y);
        Native.POINT p;
        if (!Native.GetCursorPos(out p)) return false;
        if (Native.GetAncestor(Native.WindowFromPoint(p), 2) == OwnWindow) return false;
        SendModifiers(true);
        for (int i = 0; i < (DoubleClick ? 2 : 1); i++)
        {
            Native.mouse_event(Down[Button], 0, 0, 0, UIntPtr.Zero);
            Native.mouse_event(Up[Button], 0, 0, 0, UIntPtr.Zero);
        }
        SendModifiers(false);
        return true;
    }
}

partial class MainForm : Form
{
    const int HotkeyId = 1;
    const int Rows = 13;
    const int OptionsHeight = Rows * 34 + 8;
    const int WM_HOTKEY = 0x0312;

    readonly Clicker clicker = new Clicker();
    readonly NumericUpDown interval = Num(1, 3600000, 100);
    readonly ComboBox mode = Combo("Mouse", "Keyboard", "Jiggler");
    readonly Label targetLabel = new Label();
    readonly Button keyButton = new Button();
    readonly NumericUpDown jiggle = Num(1, 200, 5);
    readonly NumericUpDown jiggleSeconds = Num(1, 3600, 30);
    readonly NumericUpDown randomMs = Num(0, 60000, 0);
    readonly CheckBox ctrl = new CheckBox { Text = "Ctrl" };
    readonly CheckBox shift = new CheckBox { Text = "Shift" };
    readonly CheckBox alt = new CheckBox { Text = "Alt" };
    readonly NumericUpDown startDelay = Num(0, 3600, 0);
    readonly CheckBox timed = new CheckBox { Text = "Time limit" };
    readonly NumericUpDown minutes = Num(1, 1440, 10);
    readonly CheckBox dark = new CheckBox { Text = "Dark" };
    readonly CheckBox onTop = new CheckBox { Text = "On top", Checked = true };
    readonly CheckBox sound = new CheckBox { Text = "Beep" };
    readonly CheckBox classic = new CheckBox();             // which interface to show
    readonly ComboBox screen = Combo("Green", "Amber", "Blue"); // modern screen color
    readonly Button modernButton = new Button();
    readonly Label viewLabel = new Label();
    ModernView modern;
    Size classicSize;
    readonly Label unitLabel = new Label();
    readonly Label pixelsLabel = new Label();
    readonly ComboBox button = Combo("Left", "Right", "Middle");
    readonly ComboBox type = Combo("Single", "Double", "Hold");
    readonly ComboBox hotkey = Combo("F6", "F7", "F8", "F9", "F10");
    readonly CheckBox limited = new CheckBox();
    readonly NumericUpDown limit = Num(1, 1000000000, 100);
    readonly CheckBox useFixed = new CheckBox();
    readonly NumericUpDown posX = Num(-100000, 100000, 0);
    readonly NumericUpDown posY = Num(-100000, 100000, 0);
    readonly Button pick = new Button();
    readonly Button toggle = new Button();
    readonly Label status = new Label();
    readonly Panel options = new Panel();
    readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer pickTimer = new System.Windows.Forms.Timer();
    int pickSeconds;
    bool wasRunning;
    bool hotkeyOk;
    bool capturing;
    Keys key = Keys.Space;

    bool KeyMode { get { return mode.SelectedIndex == 1; } }
    bool JiggleMode { get { return mode.SelectedIndex == 2; } }
    bool HoldMode { get { return type.SelectedIndex == 2 && !JiggleMode; } }
    string Noun
    {
        get
        {
            if (clicker.Count == 1) return JiggleMode ? " jiggle" : KeyMode ? " press" : " click";
            return JiggleMode ? " jiggles" : KeyMode ? " presses" : " clicks";
        }
    }

    static NumericUpDown Num(int min, int max, int value)
    {
        return new NumericUpDown { Minimum = min, Maximum = max, Value = value };
    }

    static ComboBox Combo(params string[] items)
    {
        ComboBox c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        c.Items.AddRange(items);
        c.SelectedIndex = 0;
        c.DrawItem += DrawItem;
        return c;
    }

    void Put(Control c, int x, int y, int w, int h)
    {
        c.SetBounds(x, y, w, h);
        options.Controls.Add(c);
    }

    void PutLabel(string text, int x, int y, int w)
    {
        Label l = new Label { Text = text, TextAlign = ContentAlignment.MiddleLeft };
        Put(l, x, y, w, 24);
    }

    public MainForm()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9);
        Text = "Auto Clicker v2.1";
        ClientSize = new Size(330, OptionsHeight + 100);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        options.SetBounds(0, 8, 330, OptionsHeight - 40); // the last row sits below, on the form
        Controls.Add(options);

        PutLabel("Auto-click", 16, 4, 110);
        Put(mode, 130, 4, 90, 24);
        targetLabel.TextAlign = ContentAlignment.MiddleLeft;
        Put(targetLabel, 16, 38, 110, 24);
        Put(button, 130, 38, 90, 24);
        Put(keyButton, 129, 37, 184, 26);
        Put(jiggle, 130, 38, 90, 24);
        pixelsLabel.Text = "pixels";
        pixelsLabel.TextAlign = ContentAlignment.MiddleLeft;
        Put(pixelsLabel, 226, 38, 90, 24);
        PutLabel("Press type", 16, 72, 110);
        Put(type, 130, 72, 90, 24);
        PutLabel("Repeat every", 16, 106, 110);
        Put(interval, 130, 106, 90, 24);
        Put(jiggleSeconds, 130, 106, 90, 24);
        unitLabel.TextAlign = ContentAlignment.MiddleLeft;
        Put(unitLabel, 226, 106, 90, 24);
        PutLabel("Start/stop key", 16, 140, 110);
        Put(hotkey, 130, 140, 90, 24);
        limited.Text = "Stop after";
        Put(limited, 18, 174, 110, 24);
        Put(limit, 130, 174, 90, 24);
        PutLabel("times", 226, 174, 90);
        useFixed.Text = "Fixed spot";
        Put(useFixed, 18, 208, 110, 24);
        Put(posX, 130, 208, 60, 24);
        Put(posY, 194, 208, 60, 24);
        pick.Text = "Pick";
        Put(pick, 260, 207, 54, 26);
        PutLabel("Random extra", 16, 242, 110);
        Put(randomMs, 130, 242, 90, 24);
        PutLabel("ms", 226, 242, 90);
        PutLabel("Together with", 16, 276, 110);
        Put(ctrl, 132, 276, 54, 24);
        Put(shift, 190, 276, 58, 24);
        Put(alt, 252, 276, 54, 24);
        PutLabel("Start delay", 16, 310, 110);
        Put(startDelay, 130, 310, 90, 24);
        PutLabel("seconds", 226, 310, 90);
        Put(timed, 18, 344, 110, 24);
        Put(minutes, 130, 344, 90, 24);
        PutLabel("minutes", 226, 344, 90);
        PutLabel("App options", 16, 378, 110);
        Put(dark, 132, 378, 54, 24);
        Put(onTop, 190, 378, 64, 24);
        Put(sound, 256, 378, 58, 24);
        // Outside the panel, so it still works while the options are locked.
        viewLabel.Text = "Interface";
        viewLabel.TextAlign = ContentAlignment.MiddleLeft;
        viewLabel.SetBounds(16, 420, 110, 24);
        Controls.Add(viewLabel);
        modernButton.Text = "Switch to modern";
        modernButton.SetBounds(129, 419, 184, 26);
        Controls.Add(modernButton);

        toggle.SetBounds(16, OptionsHeight + 16, 298, 42);
        toggle.Font = new Font("Segoe UI", 11, FontStyle.Bold);
        Controls.Add(toggle);
        status.SetBounds(16, OptionsHeight + 64, 298, 28);
        status.TextAlign = ContentAlignment.MiddleCenter;
        Controls.Add(status);

        LoadSettings();
        TopMost = onTop.Checked;

        toggle.Click += delegate { Toggle(); };
        mode.SelectedIndexChanged += delegate { StopCapture(); UpdateEnabled(); };
        keyButton.Click += delegate { StartCapture(); };
        keyButton.LostFocus += delegate { if (capturing && classic.Checked) StopCapture(); };
        modernButton.Click += delegate { classic.Checked = false; };
        classic.CheckedChanged += delegate { ApplyView(); };
        Deactivate += delegate { StopCapture(); };
        type.SelectedIndexChanged += delegate { UpdateEnabled(); };
        hotkey.SelectedIndexChanged += delegate { BindHotkey(); };
        limited.CheckedChanged += delegate { UpdateEnabled(); };
        timed.CheckedChanged += delegate { UpdateEnabled(); };
        dark.CheckedChanged += delegate { ApplyTheme(); };
        onTop.CheckedChanged += delegate { TopMost = onTop.Checked; };
        useFixed.CheckedChanged += delegate { UpdateEnabled(); };
        pick.Click += delegate { StartPick(); };
        pickTimer.Interval = 1000;
        pickTimer.Tick += delegate { PickTick(); };
        refresh.Interval = 100;
        refresh.Tick += delegate { RefreshState(); };
        refresh.Start();
        UpdateEnabled();
        ApplyTheme();
        ResumeLayout(false);
        PerformAutoScale();
        classicSize = ClientSize;
        modern = new ModernView(this);
        Controls.Add(modern);
        ApplyView();
    }

    void ApplyTheme()
    {
        bool on = dark.Checked;
        Color text = on ? Color.FromArgb(235, 235, 235) : SystemColors.ControlText;
        Color field = on ? Color.FromArgb(51, 51, 51) : SystemColors.Window;
        BackColor = on ? Color.FromArgb(32, 32, 32) : SystemColors.Control;
        ForeColor = text;
        List<Control> all = new List<Control>();
        foreach (Control c in options.Controls) all.Add(c);
        all.Add(toggle);
        all.Add(modernButton);
        foreach (Control c in all)
        {
            Button b = c as Button;
            ComboBox list = c as ComboBox;
            if (b != null)
            {
                b.FlatStyle = on ? FlatStyle.Flat : FlatStyle.Standard;
                b.BackColor = on ? field : SystemColors.Control;
                b.ForeColor = text;
                b.UseVisualStyleBackColor = !on;
            }
            else if (list != null || c is NumericUpDown)
            {
                if (list != null)
                {
                    list.FlatStyle = on ? FlatStyle.Flat : FlatStyle.Standard;
                    list.DrawMode = on ? DrawMode.OwnerDrawFixed : DrawMode.Normal; // Windows ignores the dark color
                }
                c.BackColor = field;
                c.ForeColor = text;
            }
        }
        if (IsHandleCreated) ApplyTitleBar();
    }

    static void DrawItem(object sender, DrawItemEventArgs e)
    {
        ComboBox list = (ComboBox)sender;
        bool picked = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
        using (SolidBrush b = new SolidBrush(picked ? Color.FromArgb(80, 80, 80) : list.BackColor)) e.Graphics.FillRectangle(b, e.Bounds);
        if (e.Index >= 0)
            TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(), list.Font, e.Bounds,
                list.Enabled ? list.ForeColor : Color.Gray, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
    }

    void ApplyTitleBar()
    {
        int on = dark.Checked || !classic.Checked ? 1 : 0;
        try { Native.DwmSetWindowAttribute(Handle, 20, ref on, 4); } // ignored by older Windows
        catch (DllNotFoundException) { }
    }

    void UpdateEnabled()
    {
        targetLabel.Text = JiggleMode ? "Move by" : KeyMode ? "Key" : "Mouse button";
        button.Visible = !KeyMode && !JiggleMode;
        jiggle.Visible = pixelsLabel.Visible = jiggleSeconds.Visible = JiggleMode;
        interval.Visible = !JiggleMode;
        unitLabel.Text = JiggleMode ? "seconds" : "ms";
        type.Enabled = ctrl.Enabled = shift.Enabled = alt.Enabled = !JiggleMode;
        keyButton.Visible = KeyMode;
        keyButton.Text = capturing ? "Press a key..." : KeyInfo.Name(key) + "  (change)";
        minutes.Enabled = timed.Checked;
        interval.Enabled = randomMs.Enabled = limited.Enabled = !HoldMode;
        limit.Enabled = limited.Checked && !HoldMode;
        useFixed.Enabled = !KeyMode && !JiggleMode;
        posX.Enabled = posY.Enabled = pick.Enabled = useFixed.Checked && !KeyMode && !JiggleMode;
    }

    // Bad or missing values are ignored, which leaves the default in place.
    void LoadSettings()
    {
        Dictionary<string, string> s = Settings.Load();
        foreach (KeyValuePair<string, ComboBox> c in Combos())
        {
            string text;
            if (s.TryGetValue(c.Key, out text) && c.Value.Items.Contains(text)) c.Value.SelectedItem = text;
        }
        foreach (KeyValuePair<string, NumericUpDown> n in Numbers())
        {
            string text; int value;
            if (s.TryGetValue(n.Key, out text) && int.TryParse(text, out value)
                && value >= n.Value.Minimum && value <= n.Value.Maximum) n.Value.Value = value;
        }
        string v; int k;
        if (s.TryGetValue("key", out v) && int.TryParse(v, out k) && k > 0 && k < 255) key = (Keys)k;
        foreach (KeyValuePair<string, CheckBox> c in Checks())
            if (s.TryGetValue(c.Key, out v)) c.Value.Checked = v == "True";
    }

    void SaveSettings()
    {
        Dictionary<string, string> s = new Dictionary<string, string>();
        foreach (KeyValuePair<string, ComboBox> c in Combos()) s[c.Key] = c.Value.Text;
        foreach (KeyValuePair<string, NumericUpDown> n in Numbers()) s[n.Key] = ((int)n.Value.Value).ToString();
        s["key"] = ((int)key).ToString();
        foreach (KeyValuePair<string, CheckBox> c in Checks()) s[c.Key] = c.Value.Checked.ToString();
        Settings.Save(s);
    }

    Dictionary<string, ComboBox> Combos()
    {
        Dictionary<string, ComboBox> d = new Dictionary<string, ComboBox>();
        d["mode"] = mode; d["button"] = button; d["type"] = type; d["hotkey"] = hotkey; d["screen"] = screen;
        return d;
    }

    Dictionary<string, CheckBox> Checks()
    {
        Dictionary<string, CheckBox> d = new Dictionary<string, CheckBox>();
        d["limited"] = limited; d["fixedSpot"] = useFixed;
        d["ctrl"] = ctrl; d["shift"] = shift; d["alt"] = alt; d["timed"] = timed; d["dark"] = dark; d["onTop"] = onTop; d["sound"] = sound; d["classic"] = classic;
        return d;
    }

    Dictionary<string, NumericUpDown> Numbers()
    {
        Dictionary<string, NumericUpDown> d = new Dictionary<string, NumericUpDown>();
        d["intervalMs"] = interval; d["limit"] = limit; d["x"] = posX; d["y"] = posY;
        d["jigglePixels"] = jiggle; d["jiggleSeconds"] = jiggleSeconds;
        d["randomMs"] = randomMs; d["startDelay"] = startDelay; d["minutes"] = minutes;
        return d;
    }

    // Both interfaces drive the same controls. The modern one just draws them differently.
    void ApplyView()
    {
        bool old = classic.Checked;
        modern.CommitEdit();
        if (capturing) StopCapture();
        options.Visible = toggle.Visible = status.Visible = modernButton.Visible = viewLabel.Visible = old;
        modern.Visible = !old;
        ClientSize = old ? classicSize : modern.Size;
        if (!IsHandleCreated) return;
        ApplyTitleBar();
        // The two windows differ in size, so make sure this one is still on the screen.
        Rectangle area = Screen.FromControl(this).WorkingArea;
        Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)), Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
    }

    void StartCapture()
    {
        capturing = true;
        UpdateEnabled();
    }

    void StartPick()
    {
        pickSeconds = 3;
        status.Text = "Point at the spot... 3";
        pickTimer.Start();
    }

    void StopCapture()
    {
        capturing = false;
        UpdateEnabled();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!capturing) return base.ProcessCmdKey(ref msg, keyData);
        Keys pressed = keyData & Keys.KeyCode;
        if (pressed != Keys.LWin && pressed != Keys.RWin) key = pressed;
        StopCapture();
        return true;
    }

    void PickTick()
    {
        if (--pickSeconds > 0)
        {
            status.Text = "Point at the spot... " + pickSeconds;
            return;
        }
        pickTimer.Stop();
        Point p = Cursor.Position;
        posX.Value = p.X;
        posY.Value = p.Y;
        status.Text = "Spot saved: " + p.X + ", " + p.Y;
    }

    void Toggle()
    {
        if (clicker.Running)
        {
            clicker.Stop();
        }
        else
        {
            pickTimer.Stop();
            modern.CommitEdit();
            StopCapture();
            if (KeyMode && key.ToString() == hotkey.Text)
            {
                status.Text = hotkey.Text + " is the start/stop key, pick another";
                return;
            }
            clicker.Key = KeyMode ? key : Keys.None;
            clicker.Jiggle = JiggleMode ? (int)jiggle.Value : 0;
            clicker.IntervalMs = JiggleMode ? (int)jiggleSeconds.Value * 1000 : (int)interval.Value;
            clicker.RandomMs = (int)randomMs.Value;
            clicker.DelaySeconds = (int)startDelay.Value;
            clicker.MaxMs = timed.Checked ? (long)minutes.Value * 60000 : 0;
            clicker.Button = button.SelectedIndex;
            clicker.DoubleClick = type.SelectedIndex == 1;
            clicker.Hold = HoldMode;
            List<Keys> together = new List<Keys>();
            uint mods = 0;
            if (ctrl.Checked) { together.Add(Keys.LControlKey); mods |= 2; }
            if (shift.Checked) { together.Add(Keys.LShiftKey); mods |= 4; }
            if (alt.Checked) { together.Add(Keys.LMenu); mods |= 1; }
            clicker.Modifiers = together.ToArray();
            // While we hold Ctrl, F6 arrives as Ctrl+F6, so listen for that too.
            Native.UnregisterHotKey(Handle, HotkeyId + 1);
            if (mods != 0 && !JiggleMode) Native.RegisterHotKey(Handle, HotkeyId + 1, 0x4000 | mods, HotkeyCode);
            clicker.Limit = limited.Checked ? (long)limit.Value : 0;
            clicker.Position = useFixed.Checked ? new Point((int)posX.Value, (int)posY.Value) : (Point?)null;
            clicker.OwnWindow = Handle;
            clicker.Start();
            wasRunning = true;
            Beep(880);
        }
        RefreshState();
    }

    // High beep for start, low for stop. Console.Beep blocks, so use another thread.
    void Beep(int pitch)
    {
        if (sound.Checked) ThreadPool.QueueUserWorkItem(delegate { Console.Beep(pitch, 120); });
    }

    void RefreshState()
    {
        bool running = clicker.Running;
        options.Enabled = !running;
        string key = hotkeyOk ? " (" + hotkey.Text + ")" : "";
        toggle.Text = (running ? "Stop" : "Start") + key;
        if (running && clicker.SecondsLeft > 0) status.Text = "Starting in " + clicker.SecondsLeft + "...";
        else if (running && KeyMode && clicker.Count == 0 && Native.GetForegroundWindow() == Handle)
            status.Text = "Now click the window you want keys sent to";
        else if (running && HoldMode) status.Text = "Holding down...";
        else if (running) status.Text = (JiggleMode ? "Jiggling... " : KeyMode ? "Pressing... " : "Clicking... ") + clicker.Count;
        else if (wasRunning && HoldMode) status.Text = "Stopped holding";
        else if (wasRunning) status.Text = "Stopped after " + clicker.Count + Noun;
        if (wasRunning && !running)
        {
            Native.UnregisterHotKey(Handle, HotkeyId + 1);
            Beep(440);
        }
        wasRunning = running;
        if (modern != null) modern.Poll();
    }

    uint HotkeyCode { get { return (uint)(Keys)Enum.Parse(typeof(Keys), hotkey.Text); } }

    void BindHotkey()
    {
        Native.UnregisterHotKey(Handle, HotkeyId);
        hotkeyOk = Native.RegisterHotKey(Handle, HotkeyId, 0x4000, HotkeyCode); // no auto-repeat
        status.Text = hotkeyOk ? "Ready" : hotkey.Text + " is used by another app, pick another key";
        RefreshState();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBar();
        BindHotkey();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            if (capturing) status.Text = hotkey.Text + " is the start/stop key, pick another";
            else Toggle();
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        clicker.Stop();
        SaveSettings();
        Native.UnregisterHotKey(Handle, HotkeyId);
        base.OnFormClosing(e);
    }
}

// The computer-themed interface: a monitor with a terminal readout above panels of settings.
partial class MainForm
{
    class ModernView : Control
    {
        const int W = 440, H = 626, RowHeight = 30;

        class Hit
        {
            public RectangleF Area;
            public Action Click;
            public Action<int> Wheel;
            public bool Repeat;     // keep going while the button is held
            public bool OnRelease;
        }

        static readonly Color Back = Color.FromArgb(14, 17, 22);
        static readonly Color Card = Color.FromArgb(23, 27, 34);
        static readonly Color Field = Color.FromArgb(33, 39, 48);
        static readonly Color Line = Color.FromArgb(48, 56, 68);
        static readonly Color Ink = Color.FromArgb(230, 237, 243);
        static readonly Color Dim = Color.FromArgb(145, 155, 167);
        static readonly Color Faint = Color.FromArgb(84, 93, 105);

        readonly MainForm f;
        readonly float scale;
        readonly List<Hit> hits = new List<Hit>();
        readonly Font mono = new Font("Consolas", 13, GraphicsUnit.Pixel);
        readonly Font monoSmall = new Font("Consolas", 10, GraphicsUnit.Pixel);
        readonly Font ui = new Font("Segoe UI", 12.5f, GraphicsUnit.Pixel);
        readonly Font uiBold = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font big = new Font("Consolas", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly TextBox editor = new TextBox();
        readonly System.Windows.Forms.Timer repeat = new System.Windows.Forms.Timer();
        NumericUpDown editing;
        PointF mouse = new PointF(-1, -1);
        Hit held;
        int wheel;                  // scrolling not used yet; touchpads send small amounts
        string shown = "";
        Graphics g;

        public ModernView(MainForm form)
        {
            f = form;
            using (Graphics desktop = Graphics.FromHwnd(IntPtr.Zero)) scale = FitScale(desktop.DpiX / 96f, Screen.PrimaryScreen.WorkingArea.Height - (f.Height - f.ClientSize.Height));
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
            Size = new Size((int)(W * scale), (int)(H * scale));
            BackColor = Back;
            editor.Visible = false;
            editor.BorderStyle = BorderStyle.None;
            editor.TextAlign = HorizontalAlignment.Center;
            editor.BackColor = Field;
            editor.ForeColor = Ink;
            editor.MaxLength = 10;
            editor.Font = new Font("Consolas", 13 * scale, GraphicsUnit.Pixel);
            editor.LostFocus += delegate { CommitEdit(); };
            editor.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) editing = null;
                if (e.KeyCode != Keys.Enter && e.KeyCode != Keys.Escape) return;
                e.SuppressKeyPress = true;
                CommitEdit();
                Focus();
            };
            Controls.Add(editor);
            repeat.Tick += delegate
            {
                repeat.Interval = 60;
                if (held != null) held.Click();
                Invalidate();
            };
        }

        // Follow Windows scaling, but never be taller than the screen.
        static float FitScale(float wanted, int room)
        {
            return Math.Min(wanted, room / (float)H);
        }

        Color Accent
        {
            get
            {
                if (f.screen.SelectedIndex == 1) return Color.FromArgb(255, 184, 48);
                if (f.screen.SelectedIndex == 2) return Color.FromArgb(88, 200, 255);
                return Color.FromArgb(74, 246, 138);
            }
        }

        // Repaint only when something on screen has changed.
        public void Poll()
        {
            if (!Visible) return;
            string now = f.status.Text + f.toggle.Text + f.keyButton.Text + f.clicker.Running + Blink;
            if (now == shown) return;
            shown = now;
            Invalidate();
        }

        static bool Blink { get { return Environment.TickCount / 500 % 2 == 0; } }

        // ---- Editing a number by typing ----

        void Edit(NumericUpDown n, RectangleF r)
        {
            CommitEdit();
            editing = n;
            editor.Text = ((int)n.Value).ToString();
            int h = editor.PreferredHeight;
            editor.SetBounds((int)((r.X + 3) * scale), (int)((r.Y + r.Height / 2) * scale) - h / 2, (int)((r.Width - 6) * scale), h);
            editor.Visible = true;
            editor.Focus();
            editor.SelectAll();
        }

        public void CommitEdit()
        {
            NumericUpDown n = editing;
            editing = null;
            long value;
            if (n != null && long.TryParse(editor.Text, out value)) SetValue(n, value);
            if (editor.Visible) editor.Visible = false;
            Invalidate();
        }

        static void SetValue(NumericUpDown n, decimal value)
        {
            n.Value = Math.Max(n.Minimum, Math.Min(n.Maximum, value));
        }

        void Step(NumericUpDown n, int direction)
        {
            decimal step = 1;
            if (n == f.interval || n == f.randomMs || n == f.limit)
            {
                decimal v = direction > 0 ? n.Value : n.Value - 1; // same steps going up and down
                step = v < 20 ? 1 : v < 200 ? 10 : v < 2000 ? 100 : 1000;
            }
            SetValue(n, n.Value + step * direction);
        }

        // ---- Mouse ----

        Hit Find(PointF p)
        {
            for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Area.Contains(p)) return hits[i];
            return null;
        }

        PointF Logical(MouseEventArgs e) { return new PointF(e.X / scale, e.Y / scale); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            Hit before = Find(mouse);
            mouse = Logical(e);
            Hit now = Find(mouse);
            Cursor = now != null ? Cursors.Hand : Cursors.Default;
            if (before != now) Invalidate();
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            mouse = new PointF(-1, -1);
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            CommitEdit();
            if (f.capturing) f.StopCapture();
            held = Find(Logical(e));
            if (held != null && !held.OnRelease)
            {
                held.Click();
                if (held.Repeat)
                {
                    repeat.Interval = 400;
                    repeat.Start();
                }
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            repeat.Stop();
            Hit h = held;
            held = null;
            if (h != null && h.OnRelease && h.Area.Contains(Logical(e))) h.Click();
            Invalidate();
        }

        // Another window took the mouse mid-press, so the release will never arrive.
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;
            repeat.Stop();
            if (held != null && held.Repeat) held = null;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            Hit h = Find(Logical(e));
            if (h != null && h.Wheel != null)
            {
                if (Math.Sign(e.Delta) != Math.Sign(wheel)) wheel = 0;
                wheel += e.Delta;
                if (editing != null) CommitEdit();
                for (; Math.Abs(wheel) >= 120; wheel -= 120 * Math.Sign(wheel)) h.Wheel(Math.Sign(wheel));
                Invalidate();
            }
            base.OnMouseWheel(e);
        }

        Hit Add(RectangleF r, Action click)
        {
            Hit h = new Hit { Area = r, Click = click };
            hits.Add(h);
            return h;
        }

        // ---- Drawing helpers ----

        static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void Box(RectangleF r, float radius, Color fill, Color border)
        {
            using (GraphicsPath p = Round(r, radius))
            using (SolidBrush b = new SolidBrush(fill))
            using (Pen pen = new Pen(border))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }

        void Write(string text, Font font, Color color, RectangleF r, StringAlignment align)
        {
            using (SolidBrush b = new SolidBrush(color))
            using (StringFormat s = new StringFormat(StringFormatFlags.NoWrap))
            {
                s.Alignment = align;
                s.LineAlignment = StringAlignment.Center;
                s.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(text, font, b, r, s);
            }
        }

        static Color Mix(Color a, Color b, float amount)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * amount), (int)(a.G + (b.G - a.G) * amount), (int)(a.B + (b.B - a.B) * amount));
        }

        // A keyboard-key style button that can be lit up.
        void Key(RectangleF r, string text, bool lit, bool enabled)
        {
            bool hover = enabled && r.Contains(mouse);
            Color fill = lit ? Mix(Card, Accent, enabled ? 0.24f : 0.08f) : hover ? Line : Field;
            Color border = lit ? Mix(Line, Accent, enabled ? 0.9f : 0.3f) : Line;
            Box(r, 5, fill, border);
            Write(text, lit ? uiBold : ui, !enabled ? Faint : lit ? Accent : Ink, r, StringAlignment.Center);
        }

        void Label(string text, float y, bool enabled)
        {
            Write(text, ui, enabled ? Ink : Faint, new RectangleF(30, y, 116, RowHeight), StringAlignment.Near);
        }

        void Choices(ComboBox c, float y)
        {
            int n = c.Items.Count;
            float w = (264f - 4 * (n - 1)) / n;
            for (int i = 0; i < n; i++)
            {
                int index = i;
                RectangleF r = new RectangleF(146 + i * (w + 4), y + 3, w, 24);
                Key(r, c.Items[i].ToString(), c.SelectedIndex == i, c.Enabled);
                if (c.Enabled) Add(r, delegate { c.SelectedIndex = index; });
            }
        }

        void Number(NumericUpDown n, RectangleF r)
        {
            Box(r, 5, n.Enabled ? Field : Card, editing == n ? Accent : Line);
            if (editing != n) Write(((int)n.Value).ToString(), mono, n.Enabled ? Ink : Faint, r, StringAlignment.Center);
            if (n.Enabled) Add(r, delegate { Edit(n, r); }).Wheel = delegate(int d) { Step(n, d); };
        }

        void Stepper(NumericUpDown n, float y, string unit)
        {
            RectangleF less = new RectangleF(146, y + 3, 28, 24);
            RectangleF more = new RectangleF(256, y + 3, 28, 24);
            Key(less, "\u2212", false, n.Enabled);
            Number(n, new RectangleF(178, y + 3, 74, 24));
            Key(more, "+", false, n.Enabled);
            Write(unit, ui, n.Enabled ? Dim : Faint, new RectangleF(290, y, 76, RowHeight), StringAlignment.Near);
            if (!n.Enabled) return;
            Add(less, delegate { Step(n, -1); }).Repeat = true;
            Add(more, delegate { Step(n, 1); }).Repeat = true;
        }

        void Switch(CheckBox c, float y)
        {
            RectangleF r = new RectangleF(374, y + 6, 36, 18);
            Color on = c.Enabled ? Accent : Mix(Card, Accent, 0.3f);
            Box(r, 9, c.Checked ? Mix(Card, on, 0.45f) : Field, c.Checked ? on : Line);
            using (SolidBrush b = new SolidBrush(!c.Enabled ? Faint : c.Checked ? Accent : Dim))
                g.FillEllipse(b, c.Checked ? r.Right - 15 : r.X + 3, r.Y + 3, 12, 12);
            if (c.Enabled) Add(new RectangleF(368, y, 48, RowHeight), delegate { c.Checked = !c.Checked; });
        }

        void Chip(CheckBox c, RectangleF r, string text)
        {
            Key(r, text, c.Checked, c.Enabled);
            if (c.Enabled) Add(r, delegate { c.Checked = !c.Checked; });
        }

        // ---- The screen ----

        protected override void OnPaint(PaintEventArgs e)
        {
            g = e.Graphics;
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            hits.Clear();
            bool running = f.clicker.Running;

            Monitor(running);
            Tabs();

            Box(new RectangleF(16, 192, 408, 134), 8, Card, Line);
            float y = 199;
            if (f.JiggleMode)
            {
                Label("Move by", y, true); Stepper(f.jiggle, y, "pixels"); y += RowHeight;
                Label("Repeat every", y, true); Stepper(f.jiggleSeconds, y, "seconds"); y += RowHeight;
                Write("Nudges the pointer and puts it straight back,", ui, Dim, new RectangleF(30, y, 380, RowHeight), StringAlignment.Near); y += 20;
                Write("so your PC does not go idle. It never clicks.", ui, Dim, new RectangleF(30, y, 380, RowHeight), StringAlignment.Near);
            }
            else
            {
                if (f.KeyMode)
                {
                    Label("Key", y, true);
                    RectangleF r = new RectangleF(146, y + 3, 264, 24);
                    Key(r, f.capturing ? "Press a key..." : KeyInfo.Name(f.key) + "   (click to change)", f.capturing, f.keyButton.Enabled);
                    if (f.keyButton.Enabled) Add(r, f.StartCapture);
                }
                else
                {
                    Label("Button", y, true); Choices(f.button, y);
                }
                y += RowHeight;
                Label("Press type", y, true); Choices(f.type, y); y += RowHeight;
                Label("Repeat every", y, f.interval.Enabled); Stepper(f.interval, y, "ms"); y += RowHeight;
                if (f.KeyMode)
                    Write("Keys go to whichever window is active.", ui, Dim, new RectangleF(30, y, 380, RowHeight), StringAlignment.Near);
                else
                {
                    Label("Fixed spot", y, f.useFixed.Enabled);
                    Number(f.posX, new RectangleF(146, y + 3, 66, 24));
                    Number(f.posY, new RectangleF(216, y + 3, 66, 24));
                    RectangleF r = new RectangleF(290, y + 3, 66, 24);
                    Key(r, "Pick", false, f.pick.Enabled);
                    if (f.pick.Enabled) Add(r, f.StartPick);
                    Switch(f.useFixed, y);
                }
            }

            Box(new RectangleF(16, 334, 408, 194), 8, Card, Line);
            y = 341;
            Label("Together with", y, f.ctrl.Enabled);
            Chip(f.ctrl, new RectangleF(146, y + 3, 85, 24), "Ctrl");
            Chip(f.shift, new RectangleF(235, y + 3, 85, 24), "Shift");
            Chip(f.alt, new RectangleF(325, y + 3, 85, 24), "Alt"); y += RowHeight;
            Label("Random extra", y, f.randomMs.Enabled); Stepper(f.randomMs, y, "ms"); y += RowHeight;
            Label("Start delay", y, true); Stepper(f.startDelay, y, "seconds"); y += RowHeight;
            Label("Stop after", y, f.limited.Enabled); Stepper(f.limit, y, "times"); Switch(f.limited, y); y += RowHeight;
            Label("Time limit", y, true); Stepper(f.minutes, y, "minutes"); Switch(f.timed, y); y += RowHeight;
            Label("Start/stop key", y, true); Choices(f.hotkey, y);

            StartButton(running);
            Footer();
        }

        void Monitor(bool running)
        {
            Box(new RectangleF(16, 12, 408, 124), 10, Color.FromArgb(42, 48, 58), Color.FromArgb(66, 75, 89));
            RectangleF glass = new RectangleF(26, 21, 388, 96);
            Color dark = Mix(Color.FromArgb(4, 7, 8), Accent, 0.06f);
            Box(glass, 6, dark, Mix(dark, Accent, 0.35f));
            using (Pen scan = new Pen(Color.FromArgb(14, Accent)))
                for (float line = glass.Y + 3; line < glass.Bottom - 2; line += 3) g.DrawLine(scan, glass.X + 3, line, glass.Right - 3, line);

            Color soft = Mix(dark, Accent, 0.62f);
            string cursor = Blink ? "\u2588" : "";
            // Long settings wrap onto a second line instead of being cut off.
            string extras = Extras().Trim(), more = "";
            if (extras.Length > 44)
            {
                int cut = extras.LastIndexOf(' ', 44);
                more = extras.Substring(cut + 1);
                extras = extras.Substring(0, cut);
            }
            float step = more == "" ? 21.5f : 17.5f;
            RectangleF text = new RectangleF(34, more == "" ? 26 : 24, 372, 21);
            Write("C:\\> " + Command(), mono, Accent, text, StringAlignment.Near); text.Y += step;
            Write("     " + extras, mono, soft, text, StringAlignment.Near); text.Y += step;
            if (more != "") { Write("     " + more, mono, soft, text, StringAlignment.Near); text.Y += step; }
            Write("     " + Speed(), mono, soft, text, StringAlignment.Near); text.Y += step;
            Write("> " + f.status.Text + " " + cursor, mono, Accent, text, StringAlignment.Near);

            Write("AUTO CLICKER 2.1", monoSmall, Dim, new RectangleF(16, 118, 408, 17), StringAlignment.Center);
            Color led = running ? Accent : Color.FromArgb(96, 105, 118);
            using (SolidBrush glow = new SolidBrush(Color.FromArgb(running ? 70 : 0, Accent))) g.FillEllipse(glow, 398, 121, 12, 12);
            using (SolidBrush b = new SolidBrush(led)) g.FillEllipse(b, 401, 124, 6, 6);
        }

        // What the current settings would look like as a typed command.
        string Command()
        {
            string press = " /" + f.type.Text.ToLower();
            if (f.JiggleMode) return "jiggler.exe /move:" + f.jiggle.Value + "px";
            if (f.KeyMode) return "keyboard.exe /key:" + KeyInfo.Name(f.key).Replace(" ", "") + press;
            return "mouse.exe /" + f.button.Text.ToLower() + press;
        }

        string Extras()
        {
            string s = "";
            if (!f.JiggleMode)
            {
                if (f.ctrl.Checked) s += "/ctrl ";
                if (f.shift.Checked) s += "/shift ";
                if (f.alt.Checked) s += "/alt ";
                if (!f.KeyMode && f.useFixed.Checked) s += "/at:" + f.posX.Value + "," + f.posY.Value + " ";
            }
            if (f.randomMs.Value > 0 && !f.HoldMode) s += "/random:" + f.randomMs.Value + " ";
            if (f.startDelay.Value > 0) s += "/delay:" + f.startDelay.Value + "s ";
            if (f.limited.Checked && !f.HoldMode) s += "/stop:" + f.limit.Value + " ";
            if (f.timed.Checked) s += "/time:" + f.minutes.Value + "m ";
            return s == "" ? "no extras" : s;
        }

        string Speed()
        {
            if (f.HoldMode) return "held down until stopped";
            if (f.JiggleMode) return "every " + f.jiggleSeconds.Value + " seconds";
            double each = (double)f.interval.Value + (double)f.randomMs.Value / 2;
            string rate = each <= 1000 ? (1000 / each).ToString("0.#") + " per second" : each <= 60000 ? (60000 / each).ToString("0.#") + " per minute" : (3600000 / each).ToString("0.#") + " per hour";
            return "every " + f.interval.Value + " ms, about " + rate;
        }

        void Tabs()
        {
            string[] names = { "Mouse", "Keyboard", "Jiggler" };
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                RectangleF r = new RectangleF(16 + i * 137.3f, 144, 133.3f, 40);
                bool lit = f.mode.SelectedIndex == i;
                Key(r, "", lit, f.mode.Enabled);
                Color c = lit ? Accent : f.mode.Enabled ? Ink : Faint;
                Write(names[i], lit ? uiBold : ui, c, new RectangleF(r.X + 48, r.Y, 84, 40), StringAlignment.Near);
                using (Pen p = new Pen(c, 1.5f)) Icon(i, r.X + 20, r.Y + 11, p);
                if (f.mode.Enabled) Add(r, delegate { f.mode.SelectedIndex = index; });
            }
        }

        void Icon(int kind, float x, float y, Pen p)
        {
            if (kind == 0) // mouse
            {
                using (GraphicsPath body = Round(new RectangleF(x + 4, y, 13, 18), 6)) g.DrawPath(p, body);
                g.DrawLine(p, x + 10.5f, y + 3, x + 10.5f, y + 7);
            }
            else if (kind == 1) // keyboard
            {
                using (GraphicsPath body = Round(new RectangleF(x, y + 3, 22, 13), 2.5f)) g.DrawPath(p, body);
                for (int k = 0; k < 4; k++) g.DrawLine(p, x + 3.5f + k * 4.2f, y + 7, x + 5.3f + k * 4.2f, y + 7);
                g.DrawLine(p, x + 6, y + 12, x + 16, y + 12);
            }
            else // screen with a wave
            {
                using (GraphicsPath body = Round(new RectangleF(x, y, 22, 14), 2)) g.DrawPath(p, body);
                g.DrawLine(p, x + 7, y + 18, x + 15, y + 18);
                g.DrawBezier(p, x + 4, y + 7, x + 9, y - 1, x + 13, y + 15, x + 18, y + 7);
            }
        }

        void StartButton(bool running)
        {
            RectangleF r = new RectangleF(16, 536, 408, 46);
            Color face = running ? Color.FromArgb(255, 107, 107) : Accent;
            bool down = held != null && held.Area == r;
            if (r.Contains(mouse)) face = Mix(face, Color.White, 0.18f);
            // Two layers, like the side and top of a keycap.
            Box(r, 9, Mix(face, Color.Black, 0.45f), Mix(face, Color.Black, 0.45f));
            RectangleF top = new RectangleF(r.X, r.Y + (down ? 3 : 0), r.Width, r.Height - (down ? 3 : 5));
            Box(top, 9, face, face);
            Color ink = Color.FromArgb(10, 16, 14);
            Write(f.toggle.Text.ToUpper(), big, ink, new RectangleF(top.X + 14, top.Y, top.Width - 14, top.Height), StringAlignment.Center);
            float cy = top.Y + top.Height / 2;
            using (SolidBrush b = new SolidBrush(ink))
            {
                if (running) g.FillRectangle(b, 142, cy - 7, 14, 14);
                else g.FillPolygon(b, new PointF[] { new PointF(142, cy - 8), new PointF(156, cy), new PointF(142, cy + 8) });
            }
            Add(r, f.Toggle).OnRelease = true;
        }

        void Footer()
        {
            Chip(f.onTop, new RectangleF(16, 592, 99, 24), "On top");
            Chip(f.sound, new RectangleF(119, 592, 99, 24), "Beep");
            RectangleF color = new RectangleF(222, 592, 99, 24), old = new RectangleF(325, 592, 99, 24);
            Key(color, "    " + f.screen.Text, false, true);
            using (SolidBrush b = new SolidBrush(Accent)) g.FillEllipse(b, color.X + 16, color.Y + 8, 8, 8);
            Add(color, delegate { f.screen.SelectedIndex = (f.screen.SelectedIndex + 1) % 3; });
            Key(old, "Classic view", false, true);
            Add(old, delegate { f.classic.Checked = true; }).OnRelease = true;
        }
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        Native.SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
