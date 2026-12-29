// The two windows behind the buttons in the main window: CPU clock & voltage, and Settings.
// They do the same as the tray menu, through the same code.

using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace ClevoFanControl
{
    /// <summary>A small window that belongs to the main one. X hides it.</summary>
    class ToolWindow : Form
    {
        protected ToolWindow(string title, int width, int height)
        {
            Text = title;
            Icon = FanIcon.Create();
            Font = new Font("Segoe UI", 9f);
            BackColor = Theme.Back; ForeColor = Theme.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(width, height);
            KeyPreview = true;
        }

        public void Open(Form owner)
        {
            if (!Visible)
            {
                var area = Screen.FromControl(owner).WorkingArea;
                Location = new Point(
                    Math.Max(area.Left, Math.Min(area.Right - Width, owner.Left + (owner.Width - Width) / 2)),
                    Math.Max(area.Top, Math.Min(area.Bottom - Height, owner.Top + (owner.Height - Height) / 2)));
                Show(owner);
            }
            Activate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Hide();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
        }

        protected static void SetText(Control c, string text) { if (c.Text != text) c.Text = text; }
    }

    /// <summary>
    /// A button that can look selected. Not a radio button on purpose: those pick themselves when you
    /// move over them with the arrow keys, and here that would change the CPU voltage.
    /// </summary>
    class ChoiceButton : Button
    {
        bool selected;

        public ChoiceButton(string text, int x, int y, int w, int h)
        {
            Text = text;
            Bounds = new Rectangle(x, y, w, h);
            Ui.Flatten(this);
            Selected = false;
        }

        public bool Selected
        {
            get { return selected; }
            set
            {
                selected = value;
                BackColor = value ? Theme.Selected : Theme.Card;
                ForeColor = value ? Theme.Cpu : Theme.Text;
                FlatAppearance.BorderColor = value ? Theme.Cpu : Theme.Border;
                AccessibleDescription = value ? "Selected" : "";
            }
        }
    }

    // ------------------------------------------------------------------ CPU clock & voltage
    /// <summary>What the CPU window shows. Filled in by CpuTray.Refresh.</summary>
    class CpuView
    {
        public CpuSettings Settings = new CpuSettings();
        public CpuState State = new CpuState();
        public bool CanControl, Testing;
        public double? NowGhz;
        public string Detail = "";
    }

    class CpuActions
    {
        public Action<CpuMode, int, double> Choose, ChooseBattery;
        public Action ToggleTest, ToggleBoot;
    }

    class CpuWindow : ToolWindow
    {
        readonly Label running, badge, live, detail, testInfo;
        readonly SettingCard plugged, battery;
        readonly Button test;
        readonly CheckBox boot;

        public CpuWindow(CpuActions actions) : base("CPU clock & voltage", 560, 536)
        {
            var now = new CardPanel { Bounds = new Rectangle(14, 14, 532, 116) };
            now.Controls.Add(Ui.MakeLabel("Running now", 14, 12, 120, true));
            badge = Ui.MakeLabel("", 300, 12, 218, false);
            badge.TextAlign = ContentAlignment.TopRight;
            running = Ui.MakeLabel("...", 12, 30, 506, false);
            running.Height = 36; running.ForeColor = Theme.Text; running.Font = new Font("Segoe UI Light", 18f);
            live = Ui.MakeLabel("", 14, 68, 504, false);
            detail = Ui.MakeLabel("", 14, 88, 504, false);
            now.Controls.AddRange(new Control[] { badge, running, live, detail });
            Controls.Add(now);

            plugged = new SettingCard("Plugged in", "Changes apply right away", CpuTray.Presets, Ryzen.MaxMhz, actions.Choose) { Bounds = new Rectangle(14, 140, 532, 142) };
            battery = new SettingCard("On battery", "3.0 GHz at most", new[] { CpuTray.BatterySaver }, CpuSettings.BatteryMaxMhz, actions.ChooseBattery) { Bounds = new Rectangle(14, 292, 532, 142) };
            Controls.AddRange(new Control[] { plugged, battery });

            var bottom = new CardPanel { Bounds = new Rectangle(14, 444, 532, 78) };
            test = Ui.MakeButton("Stress-test (10 min)", 14, 12, 164);
            test.Click += delegate { actions.ToggleTest(); };
            testInfo = Ui.MakeLabel("Checks if the setting that's running now is stable", 190, 18, 330, false);
            boot = new CheckBox { Text = "Apply at boot", Bounds = new Rectangle(15, 46, 200, 24), AutoCheck = false };
            boot.Click += delegate { actions.ToggleBoot(); };
            bottom.Controls.AddRange(new Control[] { test, testInfo, boot });
            Controls.Add(bottom);
        }

        public void ShowView(CpuView v)
        {
            var st = v.State;
            bool stock = st.Active == "stock";
            bool proven = st.IsVerified(st.Active);
            SetText(running, !v.CanControl ? "CPU control unavailable" : stock ? "AMD stock" : st.Active);
            SetText(badge, !v.CanControl || stock ? "" : proven ? "Proven stable" : "Not proven yet");
            badge.ForeColor = proven ? Theme.Heat(0) : Theme.Heat(70);

            string line = v.NowGhz.HasValue ? v.NowGhz.Value.ToString("0.00", CultureInfo.InvariantCulture) + " GHz now" : "";
            if (v.CanControl)
            {
                if (st.Plane1Mv.HasValue) line += (line == "" ? "" : "  ·  ") + "core " + (st.Plane1Mv.Value / 1000).ToString("0.000", CultureInfo.InvariantCulture) + " V";
                line += (line == "" ? "" : "  ·  ") + (st.OnBattery ? "on battery" : "plugged in");
            }
            SetText(live, line);
            SetText(detail, st.GuardActive && v.CanControl ? "Too hot: running at AMD stock until the CPU cools down" : v.Detail);
            detail.ForeColor = v.CanControl && (st.GuardActive || !string.IsNullOrEmpty(st.Error)) ? Theme.Danger : Theme.Muted;

            var s = v.Settings;
            plugged.ShowSetting(s.Mode, s.Mhz, s.Mv, v.CanControl);
            battery.ShowSetting(s.BatteryMode, s.BatteryMhz, s.BatteryMv, v.CanControl);
            SetText(test, v.Testing ? "Cancel stress test" : "Stress-test (10 min)");
            test.Enabled = v.CanControl;
            boot.Enabled = v.CanControl;
            if (boot.Checked != s.ApplyAtBoot) boot.Checked = s.ApplyAtBoot;
        }
    }

    /// <summary>Stock, the presets and a custom clock and voltage, for plugged in or on battery.</summary>
    class SettingCard : CardPanel
    {
        readonly ChoiceButton stock, apply;
        readonly ChoiceButton[] presetButtons;
        readonly CpuTray.Preset[] presets;
        readonly NumericUpDown mhz, mv;
        string shown;

        public SettingCard(string title, string note, CpuTray.Preset[] presets, int maxMhz, Action<CpuMode, int, double> choose)
        {
            this.presets = presets;
            Controls.Add(Ui.MakeLabel(title, 14, 12, 120, true));
            var n = Ui.MakeLabel(note, 300, 12, 218, false);
            n.TextAlign = ContentAlignment.TopRight;
            Controls.Add(n);

            stock = new ChoiceButton("Stock\nAMD default", 14, 38, 162, 46);
            stock.Click += delegate { choose(CpuMode.Stock, 0, 0); };
            Controls.Add(stock);
            presetButtons = new ChoiceButton[presets.Length];
            for (int i = 0; i < presets.Length; i++)
            {
                var p = presets[i];
                var b = new ChoiceButton(p.Name + "\n" + CpuTray.Ghz(p.Mhz) + " @ " + CpuTray.Volts(p.Mv), 14 + 171 * (i + 1), 38, 162, 46);
                b.Click += delegate { choose(CpuMode.Custom, p.Mhz, p.Mv); };
                presetButtons[i] = b;
                Controls.Add(b);
            }

            Controls.Add(Ui.MakeLabel("Custom", 14, 103, 56, false));
            mhz = new NumericUpDown { Bounds = new Rectangle(74, 100, 66, 24), Minimum = Ryzen.MinMhz, Maximum = maxMhz, Increment = 25, Value = Ryzen.MinMhz, AccessibleName = title + ": clock in MHz" };
            Controls.Add(mhz);
            Controls.Add(Ui.MakeLabel("MHz  at", 144, 103, 50, false));
            mv = new NumericUpDown { Bounds = new Rectangle(198, 100, 78, 24), Minimum = (decimal)Ryzen.MinMv, Maximum = (decimal)Ryzen.MaxMv, Increment = 6.25m, DecimalPlaces = 2, Value = (decimal)Ryzen.MinMv, AccessibleName = title + ": core voltage in mV" };
            Controls.Add(mv);
            Controls.Add(Ui.MakeLabel("mV", 280, 103, 30, false));
            apply = new ChoiceButton("Apply custom", 356, 98, 162, 28);
            apply.Click += delegate { choose(CpuMode.Custom, (int)mhz.Value, Ryzen.SnapMv((double)mv.Value)); };
            Controls.Add(apply);
        }

        public void ShowSetting(CpuMode mode, int clock, double volts, bool enabled)
        {
            foreach (Control c in Controls) if (!(c is Label)) c.Enabled = enabled;
            string key = mode + " " + clock + " " + volts;
            if (key == shown) return; // nothing new, so leave alone what is being typed
            shown = key;
            stock.Selected = mode == CpuMode.Stock;
            bool preset = false;
            for (int i = 0; i < presets.Length; i++)
            {
                bool hit = mode == CpuMode.Custom && clock == presets[i].Mhz && Math.Abs(volts - presets[i].Mv) < 0.01;
                presetButtons[i].Selected = hit;
                preset |= hit;
            }
            apply.Selected = mode == CpuMode.Custom && !preset;
            mhz.Value = Math.Max(mhz.Minimum, Math.Min(mhz.Maximum, clock));
            mv.Value = Math.Max(mv.Minimum, Math.Min(mv.Maximum, (decimal)volts));
        }
    }

    // ------------------------------------------------------------------ settings
    class SettingsActions
    {
        public Action ToggleService, RunSetup, EditFile, Reload, CheckUpdate, Update;
    }

    class SettingsWindow : ToolWindow
    {
        readonly Label service, serviceNote, drivers, path, version;
        readonly Button serviceButton, setupButton, updateButton;
        bool updateAvailable;

        public SettingsWindow(SettingsActions actions) : base("Settings", 500, 390)
        {
            var s = AddCard("Boot service", 14, 98, out service);
            serviceNote = Ui.MakeLabel("", 14, 58, 290, false);
            serviceNote.Height = 34;
            serviceButton = Ui.MakeButton("", 312, 35, 146);
            serviceButton.Click += delegate { actions.ToggleService(); };
            s.Controls.AddRange(new Control[] { serviceNote, serviceButton });

            var d = AddCard("Drivers", 122, 72, out drivers);
            setupButton = Ui.MakeButton("Install missing...", 312, 22, 146);
            setupButton.Click += delegate { actions.RunSetup(); };
            d.Controls.Add(setupButton);

            var f = AddCard("Settings file", 204, 90, out path);
            var edit = Ui.MakeButton("Open in Notepad", 14, 54, 130);
            edit.Click += delegate { actions.EditFile(); };
            var reload = Ui.MakeButton("Reload", 152, 54, 90);
            reload.Click += delegate { actions.Reload(); };
            path.Width = 444;
            f.Controls.AddRange(new Control[] { edit, reload });

            var u = AddCard("Updates", 304, 72, out version);
            updateButton = Ui.MakeButton("Check for updates", 312, 22, 146);
            updateButton.Click += delegate { if (updateAvailable) actions.Update(); else actions.CheckUpdate(); };
            u.Controls.Add(updateButton);
        }

        CardPanel AddCard(string title, int y, int h, out Label text)
        {
            var c = new CardPanel { Bounds = new Rectangle(14, y, 472, h) };
            c.Controls.Add(Ui.MakeLabel(title, 14, 12, 200, true));
            text = Ui.MakeLabel("", 14, 34, 290, false);
            c.Controls.Add(text);
            Controls.Add(c);
            return c;
        }

        public void ShowState(bool running, bool installed, bool partsMissing, string file)
        {
            SetText(service, running ? "Running" : installed ? "Installed, but stopped" : "Not installed");
            service.ForeColor = running ? Theme.Heat(0) : Theme.Heat(70);
            SetText(serviceNote, running ? "Your settings work from boot, before you sign in." : "The fans follow your settings only while this app is open.");
            SetText(serviceButton, installed ? "Remove (admin)..." : "Install (admin)...");
            SetText(drivers, partsMissing ? "Some parts are missing" : "Everything is installed");
            setupButton.Visible = partsMissing;
            SetText(path, file);
        }

        public void ShowUpdate(string text, bool available)
        {
            updateAvailable = available;
            SetText(version, text);
            version.ForeColor = available ? Theme.Cpu : Theme.Muted;
            SetText(updateButton, available ? "Update" : "Check for updates");
        }
    }
}
