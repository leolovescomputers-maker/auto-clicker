using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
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

class MainForm : Form
{
    const int HotkeyId = 1;
    const int Rows = 12;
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
    string Noun { get { return JiggleMode ? " jiggles" : KeyMode ? " presses" : " clicks"; } }

    static NumericUpDown Num(int min, int max, int value)
    {
        return new NumericUpDown { Minimum = min, Maximum = max, Value = value };
    }

    static ComboBox Combo(params string[] items)
    {
        ComboBox c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        c.Items.AddRange(items);
        c.SelectedIndex = 0;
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
        Text = "Auto Clicker v1.9";
        ClientSize = new Size(330, OptionsHeight + 100);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        options.SetBounds(0, 8, 330, OptionsHeight);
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
        keyButton.Click += delegate
        {
            capturing = true;
            keyButton.Text = "Press a key...";
        };
        Deactivate += delegate { StopCapture(); };
        type.SelectedIndexChanged += delegate { UpdateEnabled(); };
        hotkey.SelectedIndexChanged += delegate { BindHotkey(); };
        limited.CheckedChanged += delegate { UpdateEnabled(); };
        timed.CheckedChanged += delegate { UpdateEnabled(); };
        dark.CheckedChanged += delegate { ApplyTheme(); };
        onTop.CheckedChanged += delegate { TopMost = onTop.Checked; };
        useFixed.CheckedChanged += delegate { UpdateEnabled(); };
        pick.Click += delegate
        {
            pickSeconds = 3;
            status.Text = "Point at the spot... 3";
            pickTimer.Start();
        };
        pickTimer.Interval = 1000;
        pickTimer.Tick += delegate { PickTick(); };
        refresh.Interval = 100;
        refresh.Tick += delegate { RefreshState(); };
        refresh.Start();
        UpdateEnabled();
        ApplyTheme();
        ResumeLayout(false);
        PerformAutoScale();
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
                if (list != null) list.FlatStyle = on ? FlatStyle.Flat : FlatStyle.Standard;
                c.BackColor = field;
                c.ForeColor = text;
            }
        }
        if (IsHandleCreated) ApplyTitleBar();
    }

    void ApplyTitleBar()
    {
        int on = dark.Checked ? 1 : 0;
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
        posX.Enabled = posY.Enabled = pick.Enabled = useFixed.Checked && useFixed.Enabled;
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
        d["mode"] = mode; d["button"] = button; d["type"] = type; d["hotkey"] = hotkey;
        return d;
    }

    Dictionary<string, CheckBox> Checks()
    {
        Dictionary<string, CheckBox> d = new Dictionary<string, CheckBox>();
        d["limited"] = limited; d["fixedSpot"] = useFixed;
        d["ctrl"] = ctrl; d["shift"] = shift; d["alt"] = alt; d["timed"] = timed; d["dark"] = dark; d["onTop"] = onTop; d["sound"] = sound;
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
