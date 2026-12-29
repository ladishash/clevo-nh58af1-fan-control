// The main window: live temperatures and fan speeds, the profiles, and a fan curve you edit with the mouse.
// It only shows readings and changes settings; the service (or the tray, without the service) drives the fans.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClevoFanControl
{
    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(243, 244, 247), Card = Color.White, Border = Color.FromArgb(218, 221, 227);
        public static readonly Color Text = Color.FromArgb(32, 35, 42), Muted = Color.FromArgb(100, 106, 118);
        public static readonly Color Cpu = Color.FromArgb(0, 103, 192), Gpu = Color.FromArgb(58, 135, 0), Danger = Color.FromArgb(196, 43, 28);
        public static readonly Color Selected = Color.FromArgb(217, 233, 250);

        /// <summary>Same limits as the tray icon.</summary>
        public static Color Heat(int temp)
        {
            return temp >= 85 ? Danger : temp >= 70 ? Color.FromArgb(190, 105, 0) : Color.FromArgb(30, 130, 65);
        }
    }

    static class Ui
    {
        public static Label MakeLabel(string text, int x, int y, int w, bool bold)
        {
            var l = new Label { Text = text, Bounds = new Rectangle(x, y, w, 18), ForeColor = bold ? Theme.Text : Theme.Muted, UseMnemonic = false, AutoEllipsis = true };
            if (bold) l.Font = new Font("Segoe UI Semibold", 9f);
            return l;
        }

        public static void Flatten(ButtonBase b)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = Theme.Card;
            b.FlatAppearance.BorderColor = Theme.Border;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 241, 247);
            b.FlatAppearance.MouseDownBackColor = Theme.Selected;
        }

        public static Button MakeButton(string text, int x, int y, int w)
        {
            var b = new Button { Text = text, Bounds = new Rectangle(x, y, w, 28) };
            Flatten(b);
            return b;
        }
    }

    /// <summary>What the window can ask the tray app to do.</summary>
    class WindowActions
    {
        public Action<Action<Config>> Change;
        public Action ToggleStartup, Exit, OpenCpu, OpenSettings, Update;
    }

    class MainWindow : Form
    {
        readonly WindowActions actions;
        readonly ReadingCard cpuCard, gpuCard;
        readonly FanBars bars;
        readonly Dictionary<Mode, RadioButton> profiles = new Dictionary<Mode, RadioButton>();
        readonly RadioButton tabCpu, tabGpu;
        readonly CurveEditor editor;
        readonly NumericUpDown cpuSafety, gpuSafety;
        readonly CheckBox onTop, startup;
        readonly Label hint, status, updateText;
        readonly Button update;
        readonly ToolTip tips = new ToolTip();
        Config cfg = new Config();
        Reading last;
        bool loading, updateOn;

        public MainWindow(WindowActions actions)
        {
            this.actions = actions;
            Text = "Clevo Fan Control";
            Icon = FanIcon.Create();
            Font = new Font("Segoe UI", 9f);
            BackColor = Theme.Back; ForeColor = Theme.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None; // the app isn't DPI-aware: Windows scales the whole window
            ClientSize = new Size(680, 640);
            DoubleBuffered = true;

            cpuCard = new ReadingCard { Title = "CPU", Accent = Theme.Cpu, Bounds = new Rectangle(14, 14, 160, 116) };
            gpuCard = new ReadingCard { Title = "GPU", Accent = Theme.Gpu, Bounds = new Rectangle(184, 14, 160, 116) };
            bars = new FanBars { Bounds = new Rectangle(354, 14, 312, 116) };
            Controls.AddRange(new Control[] { cpuCard, gpuCard, bars });

            // Profiles
            var profileCard = new CardPanel { Bounds = new Rectangle(14, 140, 652, 52) };
            profileCard.Controls.Add(Ui.MakeLabel("Profile", 14, 17, 60, true));
            AddProfile(profileCard, Mode.Curve, "Custom curve", 80, "The fans follow the curve below");
            AddProfile(profileCard, Mode.Auto, "Clevo default", 221, "Clevo's firmware controls the fans");
            AddProfile(profileCard, Mode.Half, "50% speed", 362, "Both fans at 50%, and 100% at the safety temperature");
            AddProfile(profileCard, Mode.Max, "Maximum", 503, "Both fans at 100%");
            Controls.Add(profileCard);

            // Fan curve
            var curveCard = new CardPanel { Bounds = new Rectangle(14, 202, 652, 352) };
            curveCard.Controls.Add(Ui.MakeLabel("Fan curve", 14, 16, 72, true));
            tabCpu = MakeToggle("CPU", 90, 10, 64, Theme.Cpu);
            tabGpu = MakeToggle("GPU", 158, 10, 64, Theme.Gpu);
            tabCpu.Checked = true;
            tabCpu.CheckedChanged += delegate { ShowCurve(); };
            hint = Ui.MakeLabel("", 232, 16, 406, false);
            hint.TextAlign = ContentAlignment.TopRight;
            editor = new CurveEditor { Bounds = new Rectangle(8, 44, 636, 262), AccessibleName = "Fan curve" };
            editor.Changed += delegate
            {
                bool cpu = tabCpu.Checked;
                var pts = editor.Points.ToList();
                actions.Change(c => { if (cpu) c.CpuCurve = pts; else c.GpuCurve = pts; });
            };
            curveCard.Controls.AddRange(new Control[] { tabCpu, tabGpu, hint, editor });
            curveCard.Controls.Add(Ui.MakeLabel("CPU safety temp", 14, 320, 98, false));
            cpuSafety = MakeSafety(114, "CPU");
            curveCard.Controls.Add(Ui.MakeLabel("°C", 168, 320, 24, false));
            curveCard.Controls.Add(Ui.MakeLabel("GPU safety temp", 206, 320, 98, false));
            gpuSafety = MakeSafety(306, "GPU");
            curveCard.Controls.Add(Ui.MakeLabel("°C", 360, 320, 24, false));
            curveCard.Controls.AddRange(new Control[] { cpuSafety, gpuSafety });
            var reset = Ui.MakeButton("Reset this curve", 518, 314, 120);
            reset.Click += delegate
            {
                bool cpu = tabCpu.Checked;
                if (MessageBox.Show(this, "Put the " + (cpu ? "CPU" : "GPU") + " fan back on the default curve?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                actions.Change(c => { if (cpu) c.CpuCurve = new Config().CpuCurve; else c.GpuCurve = new Config().GpuCurve; });
            };
            curveCard.Controls.Add(reset);
            Controls.Add(curveCard);

            // Bottom row
            onTop = new CheckBox { Text = "Always on top", Bounds = new Rectangle(18, 568, 110, 24) };
            onTop.CheckedChanged += delegate { TopMost = onTop.Checked; };
            startup = new CheckBox { Text = "Start with Windows", Bounds = new Rectangle(134, 568, 140, 24), AutoCheck = false };
            startup.Click += delegate { actions.ToggleStartup(); };
            var cpuButton = Ui.MakeButton("CPU clock && voltage...", 300, 565, 160);
            cpuButton.Click += delegate { actions.OpenCpu(); };
            var settings = Ui.MakeButton("Settings...", 468, 565, 94);
            settings.Click += delegate { actions.OpenSettings(); };
            var exit = Ui.MakeButton("Exit", 572, 565, 94);
            exit.Click += delegate { actions.Exit(); };
            tips.SetToolTip(exit, "Closes the window and the tray icon");
            status = Ui.MakeLabel("", 16, 608, 650, false);
            Controls.AddRange(new Control[] { onTop, startup, cpuButton, settings, exit, status });
            updateText = Ui.MakeLabel("Update available", 440, 608, 124, false);
            updateText.TextAlign = ContentAlignment.TopRight;
            updateText.ForeColor = Theme.Cpu;
            update = Ui.MakeButton("Update", 572, 602, 94);
            update.Click += delegate { actions.Update(); };
            updateText.Visible = update.Visible = false;
            Controls.AddRange(new Control[] { updateText, update });

            ShowCurve();
        }

        // -------------------------------------------------------------- building blocks
        static RadioButton MakeToggle(string text, int x, int y, int w, Color accent)
        {
            var r = new RadioButton { Text = text, Bounds = new Rectangle(x, y, w, 28), Appearance = Appearance.Button, TextAlign = ContentAlignment.MiddleCenter };
            Ui.Flatten(r);
            r.FlatAppearance.CheckedBackColor = Theme.Selected;
            r.CheckedChanged += delegate
            {
                r.FlatAppearance.BorderColor = r.Checked ? accent : Theme.Border;
                r.ForeColor = r.Checked ? accent : Theme.Text;
            };
            return r;
        }

        void AddProfile(Control parent, Mode mode, string text, int x, string tip)
        {
            var r = MakeToggle(text, x, 12, 135, Theme.Cpu);
            r.CheckedChanged += delegate { if (r.Checked && !loading) actions.Change(c => c.Mode = mode); };
            tips.SetToolTip(r, tip);
            profiles[mode] = r;
            parent.Controls.Add(r);
        }

        NumericUpDown MakeSafety(int x, string which)
        {
            var n = new NumericUpDown
            {
                Bounds = new Rectangle(x, 317, 50, 24), Minimum = Config.MinEmergency, Maximum = Config.MaxEmergency,
                Value = new Config().CpuEmergencyTemp, AccessibleName = which + " safety temperature",
            };
            tips.SetToolTip(n, "At this temperature the " + which + " fan goes to 100%, whatever the curve says");
            n.ValueChanged += delegate
            {
                if (loading) return;
                int v = (int)n.Value;
                actions.Change(c => { if (which == "CPU") c.CpuEmergencyTemp = v; else c.GpuEmergencyTemp = v; });
            };
            return n;
        }

        // -------------------------------------------------------------- data in
        /// <summary>Shows the settings. Called whenever they change, here or in the settings file.</summary>
        public void ShowConfig(Config c, bool startsWithWindows)
        {
            cfg = c;
            loading = true;
            try
            {
                profiles[c.Mode].Checked = true;
                cpuSafety.Value = c.CpuEmergencyTemp;
                gpuSafety.Value = c.GpuEmergencyTemp;
                startup.Checked = startsWithWindows;
            }
            finally { loading = false; }
            ShowCurve();
        }

        public void ShowReading(Reading r, int maxCpu, int maxGpu)
        {
            last = r;
            cpuCard.Set(r.CpuTemp, maxCpu, Dchu.RawToPct(r.CpuDuty));
            gpuCard.Set(r.GpuTemp, maxGpu, Dchu.RawToPct(r.GpuDuty));
            bars.Set(Dchu.RawToPct(r.CpuDuty), Dchu.RawToPct(r.GpuDuty));
            editor.SetTemp(tabCpu.Checked ? r.CpuTemp : r.GpuTemp);
        }

        public void ShowStatus(string text, bool error)
        {
            if (status.Text != text) status.Text = text;
            status.ForeColor = error ? Theme.Danger : Theme.Muted;
        }

        /// <summary>Shows the update text and button, or hides them when version is null.</summary>
        public void ShowUpdate(Version version)
        {
            bool on = version != null;
            if (on == updateOn) return;
            updateOn = on;
            updateText.Visible = update.Visible = on;
            status.Width = on ? 420 : 650;
            status.Height = on ? 32 : 18; // the text wraps in the narrower space
            status.Top = on ? 600 : 608;
            if (on) tips.SetToolTip(update, "Install version " + version);
        }

        void ShowCurve()
        {
            bool cpu = tabCpu.Checked;
            editor.Accent = cpu ? Theme.Cpu : Theme.Gpu;
            editor.SetCurve(cpu ? cfg.CpuCurve : cfg.GpuCurve, cpu ? cfg.CpuEmergencyTemp : cfg.GpuEmergencyTemp, cfg.Mode == Mode.Curve, cpu ? "CPU" : "GPU");
            editor.SetTemp(cpu ? last.CpuTemp : last.GpuTemp);
            hint.Text = cfg.Mode == Mode.Curve ? "Drag points  ·  double-click to add  ·  right-click to remove"
                                               : "Not in use: pick Custom curve to run it";
        }

        // -------------------------------------------------------------- window behaviour
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        public void Open()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            SetForegroundWindow(Handle);
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // X only hides the window: without the service, the tray is what controls the fans.
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tips.Dispose();
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ cards
    class CardPanel : Panel
    {
        public CardPanel() { BackColor = Theme.Card; DoubleBuffered = true; }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }

        protected static void DrawText(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, s, f, r, c, flags | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    class ReadingCard : CardPanel
    {
        public string Title;
        public Color Accent;
        int temp, max, fan;
        readonly Font big = new Font("Segoe UI Light", 27f), bold = new Font("Segoe UI Semibold", 10f);

        public void Set(int t, int m, int f)
        {
            if (t == temp && m == max && f == fan) return;
            temp = t; max = m; fan = f;
            AccessibleName = Title + " " + t + " °C, fan " + f + "%";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            using (var b = new SolidBrush(Accent)) g.FillRectangle(b, 0, 0, Width, 3);
            DrawText(g, Title, bold, Accent, new Rectangle(14, 12, 60, 20), TextFormatFlags.Left);
            DrawText(g, "max " + max + "°", Font, Theme.Muted, new Rectangle(66, 14, Width - 80, 18), TextFormatFlags.Right);
            DrawText(g, temp + "°", big, Theme.Heat(temp), new Rectangle(10, 32, Width - 20, 50), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            DrawText(g, "Fan speed", Font, Theme.Muted, new Rectangle(14, 90, 80, 18), TextFormatFlags.Left);
            DrawText(g, fan + "%", bold, Theme.Text, new Rectangle(70, 88, Width - 84, 20), TextFormatFlags.Right);
        }

        protected override void Dispose(bool disposing) { if (disposing) { big.Dispose(); bold.Dispose(); } base.Dispose(disposing); }
    }

    class FanBars : CardPanel
    {
        int cpu, gpu;
        readonly Font bold = new Font("Segoe UI Semibold", 10f);

        public void Set(int c, int g)
        {
            if (c == cpu && g == gpu) return;
            cpu = c; gpu = g;
            AccessibleName = "CPU fan " + c + "%, GPU fan " + g + "%";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            DrawText(g, "Fan speeds", bold, Theme.Text, new Rectangle(14, 12, 150, 20), TextFormatFlags.Left);
            FanIcon.Draw(g, new RectangleF(Width - 38, 9, 26, 26), Theme.Muted);
            Bar(g, "CPU", cpu, Theme.Cpu, 48);
            Bar(g, "GPU", gpu, Theme.Gpu, 80);
        }

        void Bar(Graphics g, string name, int pct, Color c, int y)
        {
            DrawText(g, name, Font, Theme.Muted, new Rectangle(14, y, 34, 18), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            var r = new Rectangle(52, y + 3, Width - 52 - 58, 12);
            using (var b = new SolidBrush(Color.FromArgb(230, 232, 237))) g.FillRectangle(b, r);
            using (var b = new SolidBrush(c)) g.FillRectangle(b, r.X, r.Y, r.Width * Math.Min(100, pct) / 100, r.Height);
            DrawText(g, pct + "%", Font, Theme.Text, new Rectangle(Width - 54, y, 40, 18), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }

        protected override void Dispose(bool disposing) { if (disposing) bold.Dispose(); base.Dispose(disposing); }
    }

    static class FanIcon
    {
        public static Icon Create()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp)) Draw(g, new RectangleF(0, 0, 32, 32), Theme.Cpu);
                return Icon.FromHandle(bmp.GetHicon()); // made once, for as long as the app runs
            }
        }

        public static void Draw(Graphics g, RectangleF r, Color c)
        {
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(r.X + r.Width / 2, r.Y + r.Height / 2);
            g.ScaleTransform(r.Width / 32f, r.Height / 32f);
            using (var pen = new Pen(c, 2f))
            using (var b = new SolidBrush(c))
            {
                g.DrawEllipse(pen, -15, -15, 30, 30);
                for (int i = 0; i < 5; i++)
                {
                    using (var blade = new GraphicsPath())
                    {
                        blade.AddBezier(0, -2, -5, -6, -4, -12, 2, -12.5f);
                        blade.AddBezier(2, -12.5f, 6, -11, 5, -5, 0, -2);
                        g.FillPath(b, blade);
                    }
                    g.RotateTransform(72);
                }
                g.FillEllipse(b, -3.5f, -3.5f, 7, 7);
            }
            g.Restore(state);
        }
    }

    // ------------------------------------------------------------------ curve editor
    /// <summary>
    /// A fan curve as draggable points. Points keep their order, and the fan never slows down as it gets
    /// hotter: dragging a point past its neighbours' speed takes them along.
    /// </summary>
    class CurveEditor : Control
    {
        const int PadL = 44, PadR = 16, PadT = 14, PadB = 26, HitRadius = 9;

        public List<KeyValuePair<int, int>> Points = new List<KeyValuePair<int, int>>();
        public Color Accent = Theme.Cpu;
        /// <summary>Raised once per finished change (mouse released, point added or removed, key pressed).</summary>
        public event Action Changed;

        List<KeyValuePair<int, int>> dragStart; // the curve when the drag began; null when not dragging
        int selected = -1, hover = -1, temp, safety = 92, minT = 40, maxT = 100;
        bool active = true;
        string shown;

        public CurveEditor()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.Selectable | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
            BackColor = Theme.Card;
            TabStop = true;
        }

        public void SetCurve(List<KeyValuePair<int, int>> pts, int safetyTemp, bool inUse, string name)
        {
            if (dragStart != null && name == shown) return; // don't pull the point out of the user's hand
            dragStart = null;
            if (name != shown || pts.Count != Points.Count) selected = hover = -1;
            shown = name;
            Points = pts.ToList();
            safety = safetyTemp; active = inUse;
            minT = Math.Max(0, Math.Min(40, Points[0].Key / 10 * 10));
            maxT = Math.Min(110, Math.Max(100, (Math.Max(Points[Points.Count - 1].Key, safety) + 9) / 10 * 10));
            Invalidate();
        }

        public void SetTemp(int t) { if (t != temp) { temp = t; Invalidate(); } }

        // -------------------------------------------------------------- coordinates
        Rectangle Plot { get { return new Rectangle(PadL, PadT, Width - PadL - PadR, Height - PadT - PadB); } }
        float X(double t) { var p = Plot; return (float)(p.Left + (t - minT) * p.Width / (maxT - minT)); }
        float Y(double pct) { var p = Plot; return (float)(p.Bottom - pct * p.Height / 100.0); }
        int TempAt(int x) { var p = Plot; return (int)Math.Round(minT + (x - p.Left) * (double)(maxT - minT) / p.Width); }
        int PctAt(int y) { var p = Plot; return Clamp((int)Math.Round((p.Bottom - y) * 100.0 / p.Height), 0, 100); }
        static int Clamp(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }

        int Hit(Point m)
        {
            int best = -1; double bestD = HitRadius * HitRadius;
            for (int i = 0; i < Points.Count; i++)
            {
                double dx = X(Points[i].Key) - m.X, dy = Y(Points[i].Value) - m.Y, d = dx * dx + dy * dy;
                if (d <= bestD) { bestD = d; best = i; }
            }
            return best;
        }

        // -------------------------------------------------------------- editing
        /// <summary>Moves point i of 'from', taking neighbours along where the curve would otherwise drop.</summary>
        void MovePoint(List<KeyValuePair<int, int>> from, int i, int t, int pct)
        {
            t = Clamp(t, i > 0 ? from[i - 1].Key + 1 : minT, i < from.Count - 1 ? from[i + 1].Key - 1 : maxT);
            var next = new List<KeyValuePair<int, int>>();
            for (int j = 0; j < from.Count; j++)
            {
                int v = from[j].Value;
                next.Add(j == i ? new KeyValuePair<int, int>(t, pct)
                                : new KeyValuePair<int, int>(from[j].Key, j < i ? Math.Min(v, pct) : Math.Max(v, pct)));
            }
            Points = next;
            Invalidate();
        }

        void Raise() { if (Changed != null) Changed(); }

        void Remove(int i)
        {
            if (i < 0 || Points.Count <= 2) return; // a curve needs two points
            Points = Points.Where((p, j) => j != i).ToList();
            selected = hover = -1;
            Invalidate();
            Raise();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (dragStart != null) return;
            int i = Hit(e.Location);
            if (e.Button == MouseButtons.Right) { Remove(i); return; }
            if (e.Button != MouseButtons.Left) return;
            selected = i;
            if (i >= 0) dragStart = Points.ToList();
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragStart != null) { MovePoint(dragStart, selected, TempAt(e.X), PctAt(e.Y)); return; }
            int h = Hit(e.Location);
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) FinishDrag(true);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) FinishDrag(false); // interrupted, for example by Alt+Tab: put the curve back
        }

        void FinishDrag(bool keep)
        {
            if (dragStart == null) return;
            var before = dragStart;
            dragStart = null;
            if (!keep) { Points = before; Invalidate(); }
            else if (!Points.SequenceEqual(before)) Raise();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover >= 0) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left || Hit(e.Location) >= 0 || !Plot.Contains(e.Location)) return;
            int t = TempAt(e.X);
            if (Points.Any(p => p.Key == t)) return;
            int at = Points.Count(p => p.Key < t);
            int lo = at > 0 ? Points[at - 1].Value : 0, hi = at < Points.Count ? Points[at].Value : 100;
            int pct = lo <= hi ? Clamp(PctAt(e.Y), lo, hi) : PctAt(e.Y);
            Points = Points.ToList();
            Points.Insert(at, new KeyValuePair<int, int>(t, pct));
            selected = at;
            Invalidate();
            Raise();
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (dragStart != null) return;
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                selected = selected < 0 ? 0 : Clamp(selected + (e.KeyCode == Keys.Right ? 1 : -1), 0, Points.Count - 1);
                Invalidate();
            }
            else if (selected >= 0 && (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                var p = Points[selected];
                int pct = Clamp(p.Value + (e.KeyCode == Keys.Up ? 1 : -1), 0, 100);
                if (pct == p.Value) return;
                MovePoint(Points, selected, p.Key, pct);
                Raise();
            }
            else if (e.KeyCode == Keys.Delete) Remove(selected);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        // -------------------------------------------------------------- drawing
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Points.Count < 2) return;
            var g = e.Graphics;
            var plot = Plot;
            Color accent = active ? Accent : Color.FromArgb(150, 156, 168);

            // Grid and axes
            using (var grid = new Pen(Color.FromArgb(232, 234, 239)))
            {
                for (int pct = 0; pct <= 100; pct += 25)
                {
                    int y = (int)Y(pct);
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                    Label(g, pct + "%", Theme.Muted, new Rectangle(0, y - 9, PadL - 6, 18), TextFormatFlags.Right);
                }
                for (int t = minT; t <= maxT; t += 10)
                {
                    int x = (int)X(t);
                    g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
                    Label(g, t + "°", Theme.Muted, new Rectangle(x - 20, plot.Bottom + 5, 40, 18), TextFormatFlags.HorizontalCenter);
                }
            }

            // From the safety temperature up the fan runs at 100%
            float sx = X(safety);
            using (var b = new SolidBrush(Color.FromArgb(20, Theme.Danger))) g.FillRectangle(b, sx, plot.Top, plot.Right - sx, plot.Height);
            using (var p = new Pen(Theme.Danger) { DashStyle = DashStyle.Dash }) g.DrawLine(p, sx, plot.Top, sx, plot.Bottom);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            var line = new List<PointF> { new PointF(plot.Left, Y(Points[0].Value)) };
            line.AddRange(Points.Select(p => new PointF(X(p.Key), Y(p.Value))));
            line.Add(new PointF(plot.Right, Y(Points[Points.Count - 1].Value)));
            var area = line.Concat(new[] { new PointF(plot.Right, plot.Bottom), new PointF(plot.Left, plot.Bottom) }).ToArray();
            using (var b = new SolidBrush(Color.FromArgb(28, accent))) g.FillPolygon(b, area);
            using (var p = new Pen(accent, 2f) { LineJoin = LineJoin.Round }) g.DrawLines(p, line.ToArray());

            // Where it is right now
            if (temp >= minT && temp <= maxT)
            {
                float x = X(temp);
                using (var p = new Pen(Theme.Text) { DashStyle = DashStyle.Dot }) g.DrawLine(p, x, plot.Top, x, plot.Bottom);
                bool left = x > plot.Right - 70;
                Label(g, "now " + temp + "°", Theme.Text, new Rectangle((int)x + (left ? -66 : 5), plot.Top + 2, 62, 18), left ? TextFormatFlags.Right : TextFormatFlags.Left);
            }

            int marked = dragStart != null ? selected : hover >= 0 ? hover : selected;
            for (int i = 0; i < Points.Count; i++)
            {
                float r = i == marked ? 6.5f : 4.5f, x = X(Points[i].Key), y = Y(Points[i].Value);
                using (var b = new SolidBrush(i == marked ? Color.White : accent)) g.FillEllipse(b, x - r, y - r, 2 * r, 2 * r);
                using (var p = new Pen(accent, 2f)) g.DrawEllipse(p, x - r, y - r, 2 * r, 2 * r);
            }
            g.SmoothingMode = SmoothingMode.Default;

            if (marked >= 0 && marked < Points.Count) Bubble(g, plot, Points[marked]);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, new Rectangle(0, 0, Width, Height));
        }

        void Bubble(Graphics g, Rectangle plot, KeyValuePair<int, int> p)
        {
            var r = new Rectangle((int)X(p.Key) - 42, (int)Y(p.Value) - 34, 84, 22);
            if (r.Top < plot.Top) r.Y = (int)Y(p.Value) + 13;
            r.X = Clamp(r.X, plot.Left, plot.Right - r.Width);
            using (var b = new SolidBrush(Theme.Text)) g.FillRectangle(b, r);
            Label(g, p.Key + "°  →  " + p.Value + "%", Color.White, r, TextFormatFlags.HorizontalCenter);
        }

        void Label(Graphics g, string s, Color c, Rectangle r, TextFormatFlags f)
        {
            TextRenderer.DrawText(g, s, Font, r, c, f | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}
