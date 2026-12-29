using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CFESP
{
    /// <summary>
    /// Startup feature picker (dark themed). Shown once before the overlay starts; "Done" saves the
    /// selection to apphost.ini and starts the reader. There is no in-game menu.
    /// </summary>
    internal static class Picker
    {
        public static bool Show(Config cfg)
        {
            try { Application.EnableVisualStyles(); } catch { }
            using (PickerForm f = new PickerForm(cfg))
            {
                if (f.ShowDialog() != DialogResult.OK) return false;
                f.ApplyTo(cfg);
                cfg.Save();
                return true;
            }
        }
    }

    internal static class UiTheme
    {
        public static readonly Color Bg = Color.FromArgb(11, 16, 24);
        public static readonly Color Sidebar = Color.FromArgb(14, 20, 31);
        public static readonly Color Card = Color.FromArgb(19, 27, 39);
        public static readonly Color CardHover = Color.FromArgb(25, 35, 50);
        public static readonly Color Border = Color.FromArgb(38, 49, 67);
        public static readonly Color Accent = Color.FromArgb(240, 180, 60);
        public static readonly Color AccentDim = Color.FromArgb(58, 46, 20);
        public static readonly Color Text = Color.FromArgb(232, 237, 245);
        public static readonly Color Muted = Color.FromArgb(138, 151, 171);
        public static readonly Color Off = Color.FromArgb(43, 54, 72);

        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>Small pill toggle switch (gold when on).</summary>
    public sealed class ToggleSwitch : Control
    {
        private bool _checked;
        public bool Checked
        {
            get { return _checked; }
            set { _checked = value; Invalidate(); }
        }
        public event EventHandler CheckedChanged;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Size = new Size(42, 20);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF track = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (GraphicsPath path = UiTheme.RoundRect(track, track.Height * 0.5f))
            using (SolidBrush b = new SolidBrush(_checked ? UiTheme.Accent : UiTheme.Off))
                g.FillPath(b, path);
            float kd = Height - 5f;
            float kx = _checked ? Width - kd - 2.5f : 2.5f;
            using (SolidBrush knob = new SolidBrush(_checked ? Color.White : Color.FromArgb(170, 183, 204)))
                g.FillEllipse(knob, kx, 2.5f, kd, kd);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _checked = !_checked;
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
            base.OnMouseDown(e);
        }
    }

    /// <summary>Flat dark slider with an accent fill and a white knob.</summary>
    public sealed class DarkSlider : Control
    {
        private int _min, _max = 100, _value;
        private bool _drag;
        public event EventHandler ValueChanged;

        public int Minimum { get { return _min; } set { _min = value; if (_value < _min) _value = _min; Invalidate(); } }
        public int Maximum { get { return _max; } set { _max = value; if (_value > _max) _value = _max; Invalidate(); } }
        public int Value
        {
            get { return _value; }
            set
            {
                int v = value;
                if (v < _min) v = _min;
                if (v > _max) v = _max;
                if (v == _value) return;
                _value = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        public DarkSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Height = 22;
            Cursor = Cursors.Hand;
        }

        private float KnobX()
        {
            float pad = 7f;
            float t = _max > _min ? (float)(_value - _min) / (_max - _min) : 0f;
            return pad + t * (Width - 2f * pad);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float pad = 7f, cy = Height * 0.5f;
            RectangleF track = new RectangleF(pad, cy - 2f, Width - 2f * pad, 4f);
            using (GraphicsPath p = UiTheme.RoundRect(track, 2f))
            using (SolidBrush b = new SolidBrush(UiTheme.Off))
                g.FillPath(b, p);
            float kx = KnobX();
            if (kx > pad + 1f)
            {
                RectangleF fill = new RectangleF(pad, cy - 2f, kx - pad, 4f);
                using (GraphicsPath p = UiTheme.RoundRect(fill, 2f))
                using (SolidBrush b = new SolidBrush(UiTheme.Accent))
                    g.FillPath(b, p);
            }
            using (SolidBrush knob = new SolidBrush(Color.White))
                g.FillEllipse(knob, kx - 5f, cy - 5f, 10f, 10f);
        }

        private void SetFromX(int x)
        {
            float pad = 7f;
            float t = (x - pad) / Math.Max(1f, Width - 2f * pad);
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            Value = _min + (int)Math.Round(t * (_max - _min));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { _drag = true; SetFromX(e.X); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_drag) SetFromX(e.X);
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            _drag = false;
            base.OnMouseUp(e);
        }
    }

    /// <summary>Clickable colour swatch; opens the standard colour dialog.</summary>
    public sealed class ColorSwatch : Control
    {
        private Color _color = Color.White;
        public Color SelectedColor { get { return _color; } set { _color = value; Invalidate(); } }

        public ColorSwatch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = UiTheme.Card;
            Cursor = Cursors.Hand;
            Size = new Size(54, 24);
        }

        public int Rgb
        {
            get { return (_color.R << 16) | (_color.G << 8) | _color.B; }
            set { _color = Color.FromArgb(255, (value >> 16) & 255, (value >> 8) & 255, value & 255); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(1f, 1f, Width - 2f, Height - 2f);
            using (GraphicsPath p = UiTheme.RoundRect(r, 5f))
            {
                using (SolidBrush b = new SolidBrush(_color)) g.FillPath(b, p);
                using (Pen pen = new Pen(UiTheme.Border, 1.4f)) g.DrawPath(pen, p);
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            using (ColorDialog d = new ColorDialog())
            {
                d.FullOpen = true;
                d.Color = _color;
                if (d.ShowDialog(FindForm()) == DialogResult.OK)
                {
                    _color = d.Color;
                    Invalidate();
                }
            }
        }
    }

    /// <summary>Small modal prompt that records the next key or mouse button.</summary>
    internal sealed class KeyCaptureForm : Form
    {
        public int ResultKey = 0;

        public KeyCaptureForm(int current)
        {
            Text = "AppHost";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            TopMost = true;
            ClientSize = new Size(360, 132);
            BackColor = UiTheme.Sidebar;
            ForeColor = UiTheme.Text;
            Font = new Font("Segoe UI", 9f);
            KeyPreview = true;
            MouseDown += OnMouseDownCapture;
            KeyDown += OnKeyDownCapture;
            Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(UiTheme.Accent, 1.5f)) e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            };
            Label t = new Label();
            t.Text = "Press a key or mouse button";
            t.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            t.ForeColor = UiTheme.Text;
            t.BackColor = Color.Transparent;
            t.SetBounds(24, 30, 312, 26);
            t.MouseDown += OnMouseDownCapture;
            Controls.Add(t);
            Label h = new Label();
            h.Text = "Current: " + Renderer.KeyName(current) + "    (Esc cancels)";
            h.ForeColor = UiTheme.Muted;
            h.BackColor = Color.Transparent;
            h.SetBounds(24, 72, 312, 22);
            h.MouseDown += OnMouseDownCapture;
            Controls.Add(h);
        }

        private void OnKeyDownCapture(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (e.KeyValue > 0 && e.KeyValue < 255)
            {
                ResultKey = e.KeyValue;
                DialogResult = DialogResult.OK;
                Close();
            }
        }

        private void OnMouseDownCapture(object sender, MouseEventArgs e)
        {
            switch (e.Button)
            {
                case MouseButtons.Left: ResultKey = 0x01; break;
                case MouseButtons.Right: ResultKey = 0x02; break;
                case MouseButtons.Middle: ResultKey = 0x04; break;
                case MouseButtons.XButton1: ResultKey = 0x05; break;
                case MouseButtons.XButton2: ResultKey = 0x06; break;
                default: return;
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    internal sealed class PickerForm : Form
    {
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        private readonly Config _cfg;
        private int _aimKey;
        private int _boxStyle;
        private int _aimTarget;

        private Panel _pageVisuals, _pageAimbot, _pageColors;
        private Button _navVisuals, _navAimbot, _navColors;

        private ToggleSwitch _tMaster, _tBoxes, _tNames, _tHealth, _tDistance, _tTraces, _tHead, _tSkeleton;
        private ToggleSwitch _tRadar, _tStatus;
        private ToggleSwitch _tAimEnabled, _tDrawFov;
        private Button _bBoxStyle, _bAimTarget, _bAimKey, _bRecoilMode;
        private DarkSlider _sSmooth, _sFovSize;
        private ColorSwatch _swEnemy, _swName, _swLine, _swHead, _swFov;

        public PickerForm(Config cfg)
        {
            _cfg = cfg;
            _aimKey = cfg.AimKey;
            _boxStyle = cfg.BoxStyle;
            _aimTarget = cfg.AimTarget;

            Text = "AppHost";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ClientSize = new Size(820, 620);
            BackColor = UiTheme.Bg;
            ForeColor = UiTheme.Text;
            Font = new Font("Segoe UI", 9f);
            DoubleBuffered = true;
            KeyPreview = true;
            Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(UiTheme.Border, 1f)) e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            };
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            };

            BuildSidebar();
            BuildVisualsPage();
            BuildAimbotPage();
            BuildColorsPage();
            SelectPage(0);
        }

        // ------------------------------------------------------------------
        // Layout helpers
        // ------------------------------------------------------------------

        private void BuildSidebar()
        {
            Panel side = new Panel();
            side.BackColor = UiTheme.Sidebar;
            side.SetBounds(0, 0, 190, 620);
            side.MouseDown += DragMove;
            Controls.Add(side);

            Panel line = new Panel();
            line.BackColor = UiTheme.Border;
            line.SetBounds(22, 92, 146, 1);
            side.Controls.Add(line);

            Label logo = new Label();
            logo.Text = "A";
            logo.Font = new Font("Segoe UI", 18f, FontStyle.Bold);
            logo.ForeColor = Color.FromArgb(20, 26, 36);
            logo.BackColor = UiTheme.Accent;
            logo.TextAlign = ContentAlignment.MiddleCenter;
            logo.SetBounds(22, 24, 40, 40);
            logo.MouseDown += DragMove;
            side.Controls.Add(logo);

            Label title = NewLabel("AppHost", 10.5f, FontStyle.Bold, UiTheme.Text, 70, 22, 110, 22);
            title.MouseDown += DragMove;
            side.Controls.Add(title);
            Label sub = NewLabel("external overlay", 8f, FontStyle.Regular, UiTheme.Muted, 71, 44, 110, 18);
            sub.MouseDown += DragMove;
            side.Controls.Add(sub);

            _navVisuals = NewNavButton("Visuals", 108);
            _navVisuals.Click += delegate { SelectPage(0); };
            side.Controls.Add(_navVisuals);
            _navAimbot = NewNavButton("Aimbot", 150);
            _navAimbot.Click += delegate { SelectPage(1); };
            side.Controls.Add(_navAimbot);
            _navColors = NewNavButton("Colors", 192);
            _navColors.Click += delegate { SelectPage(2); };
            side.Controls.Add(_navColors);

            Label hint = NewLabel("Enemies only: teammates and dead players never get ESP or aim.\r\n\r\nIn game: F1\u2013F11 toggle options, F12 saves, hold END to quit.\r\n\r\nThe tool closes by itself when CrossFire closes.", 8f, FontStyle.Regular, UiTheme.Muted, 22, 360, 148, 120);
            side.Controls.Add(hint);

            Button done = NewFlatButton("Done - start", UiTheme.Accent, Color.FromArgb(20, 22, 28), 22, 530, 146, 38);
            done.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            done.Click += delegate { DialogResult = DialogResult.OK; Close(); };
            side.Controls.Add(done);

            Button exit = NewFlatButton("Exit", UiTheme.Off, UiTheme.Text, 22, 574, 146, 30);
            exit.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            side.Controls.Add(exit);
        }

        private Button NewNavButton(string text, int y)
        {
            Button b = new Button();
            b.Text = "   " + text;
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = UiTheme.Card;
            b.BackColor = UiTheme.Sidebar;
            b.ForeColor = UiTheme.Muted;
            b.Font = new Font("Segoe UI", 10f, FontStyle.Regular);
            b.Cursor = Cursors.Hand;
            b.SetBounds(22, y, 146, 36);
            b.TabStop = false;
            return b;
        }

        private static Label NewLabel(string text, float size, FontStyle style, Color color, int x, int y, int w, int h)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI", size, style);
            l.ForeColor = color;
            l.BackColor = Color.Transparent;
            l.AutoSize = false;
            l.SetBounds(x, y, w, h);
            return l;
        }

        private static Button NewFlatButton(string text, Color back, Color fore, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(back, 0.15f);
            b.BackColor = back;
            b.ForeColor = fore;
            b.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            b.SetBounds(x, y, w, h);
            b.TabStop = false;
            return b;
        }

        private Panel NewCard(Panel page, string title, int x, int y, int w, int h)
        {
            Panel card = new Panel();
            card.BackColor = UiTheme.Card;
            card.SetBounds(x, y, w, h);
            string heading = title;
            Font cardFont = new Font("Segoe UI", 10f, FontStyle.Bold);
            card.Paint += delegate(object s, PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (Pen p = new Pen(UiTheme.Border, 1f)) g.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
                using (SolidBrush b = new SolidBrush(UiTheme.Accent)) g.FillRectangle(b, 0, 16, 3, 16);
                using (SolidBrush tb = new SolidBrush(UiTheme.Text))
                    g.DrawString(heading, cardFont, tb, 16f, 14f);
            };
            page.Controls.Add(card);
            return card;
        }

        private static Label NewDesc(string text, int x, int y, int w, int h)
        {
            Label l = NewLabel(text, 7.8f, FontStyle.Regular, UiTheme.Muted, x, y, w, h);
            return l;
        }

        private ToggleSwitch AddToggleRow(Panel card, string label, string desc, bool value, int y)
        {
            int w = card.Width - 32;
            Label l = NewLabel(label, 9f, FontStyle.Regular, UiTheme.Text, 16, y + 1, w - 52, 20);
            card.Controls.Add(l);
            if (desc != null) card.Controls.Add(NewDesc(desc, 16, y + 19, w - 46, 16));
            ToggleSwitch t = new ToggleSwitch();
            t.Checked = value;
            t.SetBounds(16 + w - 42, y + 2, 42, 20);
            card.Controls.Add(t);
            return t;
        }

        private DarkSlider AddSliderRow(Panel card, string label, string desc, int min, int max, int value, int y)
        {
            int w = card.Width - 32;
            Label l = NewLabel(label, 9f, FontStyle.Regular, UiTheme.Text, 16, y, w - 50, 18);
            card.Controls.Add(l);
            Label val = NewLabel(value.ToString(), 9f, FontStyle.Bold, UiTheme.Accent, 16 + w - 46, y, 46, 18);
            val.TextAlign = ContentAlignment.MiddleRight;
            card.Controls.Add(val);
            DarkSlider s = new DarkSlider();
            s.Minimum = min;
            s.Maximum = max;
            s.Value = value;
            s.SetBounds(16, y + 19, w, 22);
            s.ValueChanged += delegate { val.Text = s.Value.ToString(); };
            card.Controls.Add(s);
            if (desc != null) card.Controls.Add(NewDesc(desc, 16, y + 42, w, 16));
            return s;
        }

        private Button AddCycleRow(Panel card, string label, string desc, string[] options, int selected, int y)
        {
            int w = card.Width - 32;
            Label l = NewLabel(label, 9f, FontStyle.Regular, UiTheme.Text, 16, y, w - 106, 20);
            card.Controls.Add(l);
            if (desc != null) card.Controls.Add(NewDesc(desc, 16, y + 18, w, 26));
            Button b = NewFlatButton(options[selected], UiTheme.Off, UiTheme.Text, 16 + w - 100, y - 2, 100, 28);
            b.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            int state = selected;
            string[] opts = options;
            b.Click += delegate
            {
                state = (state + 1) % opts.Length;
                b.Text = opts[state];
                b.Tag = state;
            };
            b.Tag = state;
            card.Controls.Add(b);
            return b;
        }

        private ColorSwatch AddColorRow(Panel card, string label, string desc, int rgb, int y)
        {
            int w = card.Width - 32;
            Label l = NewLabel(label, 9f, FontStyle.Regular, UiTheme.Text, 16, y + 2, w - 70, 20);
            card.Controls.Add(l);
            if (desc != null) card.Controls.Add(NewDesc(desc, 16, y + 19, w - 50, 16));
            ColorSwatch sw = new ColorSwatch();
            sw.Rgb = rgb;
            sw.SetBounds(16 + w - 58, y, 58, 24);
            card.Controls.Add(sw);
            return sw;
        }

        private Panel NewPage(string title, string subtitle)
        {
            Panel page = new Panel();
            page.BackColor = UiTheme.Bg;
            page.SetBounds(190, 0, 630, 620);
            Label t = NewLabel(title, 15f, FontStyle.Bold, UiTheme.Text, 22, 18, 420, 30);
            page.Controls.Add(t);
            Label s = NewLabel(subtitle, 8.5f, FontStyle.Regular, UiTheme.Muted, 23, 50, 580, 20);
            page.Controls.Add(s);
            Controls.Add(page);
            return page;
        }

        // ------------------------------------------------------------------
        // Pages
        // ------------------------------------------------------------------

        private void BuildVisualsPage()
        {
            _pageVisuals = NewPage("Visuals", "ESP is enemies only: teammates and dead players are never drawn. Changes apply when you press Done.");

            Panel c1 = NewCard(_pageVisuals, "Enemy ESP", 22, 84, 285, 470);
            _tMaster = AddToggleRow(c1, "Master switch", "Turn all ESP drawing on or off", _cfg.Master, 50);
            _tBoxes = AddToggleRow(c1, "Boxes", "Rectangle around each enemy", _cfg.Boxes, 100);
            _tNames = AddToggleRow(c1, "Names", "Show the enemy name", _cfg.Names, 150);
            _tHealth = AddToggleRow(c1, "Health bar", "Health bar beside the box", _cfg.Health, 200);
            _tDistance = AddToggleRow(c1, "Distance", "Distance to the enemy in metres", _cfg.Distance, 250);
            _tTraces = AddToggleRow(c1, "Tracelines", "Line from screen bottom to the enemy", _cfg.Tracelines, 300);
            _tHead = AddToggleRow(c1, "Head marker", "Small dot on the enemy head", _cfg.HeadMarker, 350);
            _tSkeleton = AddToggleRow(c1, "Skeleton", "Body skeleton that follows the enemy", _cfg.Skeleton, 400);

            Panel c2 = NewCard(_pageVisuals, "Extra", 322, 84, 285, 320);
            _tRadar = AddToggleRow(c2, "Radar", "Small corner radar, enemies only", _cfg.Radar, 50);
            _tStatus = AddToggleRow(c2, "Status text", "On-screen info panel (keep off in games)", _cfg.ShowStatus, 100);
            _bBoxStyle = AddCycleRow(c2, "Box style", "Choose how the box looks", new string[] { "Full box", "Corner box", "Filled box" }, _cfg.BoxStyle, 158);
            Label tip = NewDesc("F9 toggles the FOV circle, F11 toggles status text, F12 saves settings. Hold END about one second to quit.", 16, 214, c2.Width - 32, 60);
            c2.Controls.Add(tip);

            Label foot = NewLabel("F1 master   F2 boxes   F3 names   F4 health   F5 distance   F6 lines   F7 head   F8 bones   F9 FOV   F10 radar   F11 status   F12 save", 7.6f, FontStyle.Regular, UiTheme.Muted, 23, 574, 590, 20);
            _pageVisuals.Controls.Add(foot);
        }

        private void BuildAimbotPage()
        {
            _pageAimbot = NewPage("Aimbot", "Hold the aim key to pull the mouse toward a living enemy inside the FOV circle. Teammates and dead players are ignored.");

            Panel c1 = NewCard(_pageAimbot, "AimBot", 22, 84, 285, 460);
            _tAimEnabled = AddToggleRow(c1, "Enable aimbot", "Pull the mouse toward enemies while held", _cfg.AimEnabled, 50);
            _bAimTarget = AddCycleRow(c1, "Target", "Where on the body to aim", new string[] { "Head", "Chest" }, _cfg.AimTarget, 102);

            Label kl = NewLabel("Aim key", 9f, FontStyle.Regular, UiTheme.Text, 16, 154, 120, 20);
            c1.Controls.Add(kl);
            c1.Controls.Add(NewDesc("Hold this key or mouse button to aim", 16, 172, c1.Width - 32, 16));
            _bAimKey = NewFlatButton("", UiTheme.Off, UiTheme.Text, 16 + (c1.Width - 32) - 110, 152, 110, 28);
            _bAimKey.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _bAimKey.Text = Renderer.KeyName(_aimKey);
            _bAimKey.Click += delegate
            {
                using (KeyCaptureForm kc = new KeyCaptureForm(_aimKey))
                {
                    if (kc.ShowDialog(this) == DialogResult.OK && kc.ResultKey > 0) _aimKey = kc.ResultKey;
                }
                _bAimKey.Text = Renderer.KeyName(_aimKey);
            };
            c1.Controls.Add(_bAimKey);

            _sSmooth = AddSliderRow(c1, "Smooth", "1 = fast and snappy, 20 = slow and soft (ramps in/out smoothly)", 1, 20, _cfg.AimSmooth, 208);
            _tDrawFov = AddToggleRow(c1, "Draw FOV circle", "Circle around the screen centre", _cfg.DrawFov, 286);
            _sFovSize = AddSliderRow(c1, "FOV size (pixels)", "Only enemies inside this circle are targeted", 20, 600, _cfg.FovSize, 340);

            Panel c2 = NewCard(_pageAimbot, "Recoil", 322, 84, 285, 250);
            _bRecoilMode = AddCycleRow(c2, "Recoil compensation", "Off = no help; Light = gentle pull down while firing", new string[] { "Off", "Light" }, _cfg.RecoilMode, 50);
            Label info = NewDesc("Off: the gun behaves normally, nothing moves the mouse.\r\n\r\nLight: while you hold the fire button, the mouse is nudged down slightly (about 12 pixels per second) to soften recoil. It pauses briefly when you press reload (R). It is mouse-based only: no game memory is written.", 16, 112, c2.Width - 32, 130);
            c2.Controls.Add(info);

            Label foot = NewLabel("Aimbot and recoil work only while the game is the foreground window. Advanced tuning (aim_lead_ms, aim_lead_scale, reload_key, reload_pause_ms) is in apphost.ini.", 7.8f, FontStyle.Regular, UiTheme.Muted, 23, 566, 590, 30);
            _pageAimbot.Controls.Add(foot);
        }

        private void BuildColorsPage()
        {
            _pageColors = NewPage("Colors", "Click a swatch to pick a colour. Values are saved to apphost.ini.");

            Panel c1 = NewCard(_pageColors, "Enemy ESP colors", 22, 84, 285, 330);
            _swEnemy = AddColorRow(c1, "Enemy", "Box, skeleton and markers", _cfg.EnemyColor, 52);
            _swName = AddColorRow(c1, "Name", "Enemy name text", _cfg.NameColor, 102);
            _swLine = AddColorRow(c1, "Traceline", "Line to the enemy", _cfg.LineColor, 152);
            _swHead = AddColorRow(c1, "Head marker", "Head dot colour", _cfg.HeadColor, 202);

            Panel c2 = NewCard(_pageColors, "Aim colors", 322, 84, 285, 250);
            _swFov = AddColorRow(c2, "FOV circle", "Circle around the screen centre", _cfg.FovColor, 52);
            Button reset = NewFlatButton("Reset colours", UiTheme.Off, UiTheme.Text, 16, 106, 140, 30);
            reset.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            reset.Click += delegate
            {
                _swEnemy.Rgb = 0xFF4040;
                _swName.Rgb = 0xFFFFFF;
                _swLine.Rgb = 0xFFFFFF;
                _swHead.Rgb = 0xFFFFFF;
                _swFov.Rgb = 0xF0B43C;
            };
            c2.Controls.Add(reset);
            Label tip = NewDesc("Colours can also be typed in apphost.ini as RRGGBB (for example enemy=FF4040).", 16, 152, c2.Width - 32, 50);
            c2.Controls.Add(tip);
        }

        private void SelectPage(int index)
        {
            _pageVisuals.Visible = index == 0;
            _pageAimbot.Visible = index == 1;
            _pageColors.Visible = index == 2;
            StyleNav(_navVisuals, index == 0);
            StyleNav(_navAimbot, index == 1);
            StyleNav(_navColors, index == 2);
        }

        private static void StyleNav(Button b, bool active)
        {
            b.BackColor = active ? UiTheme.AccentDim : UiTheme.Sidebar;
            b.ForeColor = active ? UiTheme.Accent : UiTheme.Muted;
            b.Font = new Font("Segoe UI", 10f, active ? FontStyle.Bold : FontStyle.Regular);
        }

        private void DragMove(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, 0x2, 0);
            }
        }

        // ------------------------------------------------------------------
        // Result
        // ------------------------------------------------------------------

        public void ApplyTo(Config cfg)
        {
            cfg.Master = _tMaster.Checked;
            cfg.Boxes = _tBoxes.Checked;
            cfg.Names = _tNames.Checked;
            cfg.Health = _tHealth.Checked;
            cfg.Distance = _tDistance.Checked;
            cfg.Tracelines = _tTraces.Checked;
            cfg.HeadMarker = _tHead.Checked;
            cfg.Skeleton = _tSkeleton.Checked;
            cfg.Radar = _tRadar.Checked;
            cfg.ShowStatus = _tStatus.Checked;
            cfg.BoxStyle = _bBoxStyle.Tag is int ? (int)_bBoxStyle.Tag : _boxStyle;

            cfg.AimEnabled = _tAimEnabled.Checked;
            cfg.AimTarget = _bAimTarget.Tag is int ? (int)_bAimTarget.Tag : _aimTarget;
            cfg.AimKey = _aimKey;
            cfg.AimSmooth = _sSmooth.Value;
            cfg.DrawFov = _tDrawFov.Checked;
            cfg.FovSize = _sFovSize.Value;
            cfg.RecoilMode = _bRecoilMode.Tag is int ? (int)_bRecoilMode.Tag : _cfg.RecoilMode;

            cfg.EnemyColor = _swEnemy.Rgb;
            cfg.NameColor = _swName.Rgb;
            cfg.LineColor = _swLine.Rgb;
            cfg.HeadColor = _swHead.Rgb;
            cfg.FovColor = _swFov.Rgb;
        }
    }
}
