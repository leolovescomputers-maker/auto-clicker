using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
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
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
}

// Clicks on a background thread so the window and hotkey stay responsive.
class Clicker
{
    public int IntervalMs = 100;
    public int Button = 0;          // 0 left, 1 right, 2 middle
    public bool DoubleClick;
    public long Limit;              // 0 = until stopped
    public Point? Position;         // null = wherever the cursor is
    public IntPtr OwnWindow;        // never click our own window

    static readonly uint[] Down = { 0x0002, 0x0008, 0x0020 };
    static readonly uint[] Up = { 0x0004, 0x0010, 0x0040 };

    readonly ManualResetEvent stop = new ManualResetEvent(true);
    Thread thread;
    long count;

    public long Count { get { return Interlocked.Read(ref count); } }
    public bool Running { get { return thread != null && thread.IsAlive; } }

    public void Start()
    {
        if (Running) return;
        Interlocked.Exchange(ref count, 0);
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
            Stopwatch clock = Stopwatch.StartNew();
            long next = 0;
            while (true)
            {
                if (ClickOnce())
                {
                    long done = Interlocked.Increment(ref count);
                    if (Limit > 0 && done >= Limit) return;
                }
                // Schedule from the clock so delays don't add up; don't burst to catch up.
                next = Math.Max(next + IntervalMs, clock.ElapsedMilliseconds);
                int wait = (int)Math.Max(1, next - clock.ElapsedMilliseconds);
                if (stop.WaitOne(wait)) return;
            }
        }
        finally { Native.timeEndPeriod(1); }
    }

    bool ClickOnce()
    {
        if (Position.HasValue) Native.SetCursorPos(Position.Value.X, Position.Value.Y);
        Native.POINT p;
        if (!Native.GetCursorPos(out p)) return false;
        if (Native.GetAncestor(Native.WindowFromPoint(p), 2) == OwnWindow) return false;
        for (int i = 0; i < (DoubleClick ? 2 : 1); i++)
        {
            Native.mouse_event(Down[Button], 0, 0, 0, UIntPtr.Zero);
            Native.mouse_event(Up[Button], 0, 0, 0, UIntPtr.Zero);
        }
        return true;
    }
}

class MainForm : Form
{
    const int HotkeyId = 1;
    const int WM_HOTKEY = 0x0312;

    readonly Clicker clicker = new Clicker();
    readonly NumericUpDown interval = Num(1, 3600000, 100);
    readonly ComboBox button = Combo("Left", "Right", "Middle");
    readonly ComboBox type = Combo("Single", "Double");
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
        Text = "Auto Clicker";
        ClientSize = new Size(330, 312);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;

        options.SetBounds(0, 8, 330, 212);
        Controls.Add(options);

        PutLabel("Click every", 16, 4, 110);
        Put(interval, 130, 4, 90, 24);
        PutLabel("ms", 226, 4, 90);
        PutLabel("Mouse button", 16, 38, 110);
        Put(button, 130, 38, 90, 24);
        PutLabel("Click type", 16, 72, 110);
        Put(type, 130, 72, 90, 24);
        PutLabel("Start/stop key", 16, 106, 110);
        Put(hotkey, 130, 106, 90, 24);
        limited.Text = "Stop after";
        Put(limited, 18, 140, 110, 24);
        Put(limit, 130, 140, 90, 24);
        PutLabel("clicks", 226, 140, 90);
        useFixed.Text = "Fixed spot";
        Put(useFixed, 18, 174, 110, 24);
        Put(posX, 130, 174, 60, 24);
        Put(posY, 194, 174, 60, 24);
        pick.Text = "Pick";
        Put(pick, 260, 173, 54, 26);

        toggle.SetBounds(16, 228, 298, 42);
        toggle.Font = new Font("Segoe UI", 11, FontStyle.Bold);
        Controls.Add(toggle);
        status.SetBounds(16, 276, 298, 28);
        status.TextAlign = ContentAlignment.MiddleCenter;
        Controls.Add(status);

        toggle.Click += delegate { Toggle(); };
        hotkey.SelectedIndexChanged += delegate { BindHotkey(); };
        limited.CheckedChanged += delegate { UpdateEnabled(); };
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
        ResumeLayout(false);
        PerformAutoScale();
    }

    void UpdateEnabled()
    {
        limit.Enabled = limited.Checked;
        posX.Enabled = posY.Enabled = pick.Enabled = useFixed.Checked;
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
            clicker.IntervalMs = (int)interval.Value;
            clicker.Button = button.SelectedIndex;
            clicker.DoubleClick = type.SelectedIndex == 1;
            clicker.Limit = limited.Checked ? (long)limit.Value : 0;
            clicker.Position = useFixed.Checked ? new Point((int)posX.Value, (int)posY.Value) : (Point?)null;
            clicker.OwnWindow = Handle;
            clicker.Start();
            wasRunning = true;
        }
        RefreshState();
    }

    void RefreshState()
    {
        bool running = clicker.Running;
        options.Enabled = !running;
        string key = hotkeyOk ? " (" + hotkey.Text + ")" : "";
        toggle.Text = (running ? "Stop" : "Start") + key;
        if (running) status.Text = "Clicking... " + clicker.Count;
        else if (wasRunning) status.Text = "Stopped after " + clicker.Count + " clicks";
        wasRunning = running;
    }

    void BindHotkey()
    {
        Native.UnregisterHotKey(Handle, HotkeyId);
        uint vk = (uint)(Keys)Enum.Parse(typeof(Keys), hotkey.Text);
        hotkeyOk = Native.RegisterHotKey(Handle, HotkeyId, 0x4000, vk); // no auto-repeat
        status.Text = hotkeyOk ? "Ready" : hotkey.Text + " is used by another app, pick another key";
        RefreshState();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BindHotkey();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) Toggle();
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        clicker.Stop();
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
