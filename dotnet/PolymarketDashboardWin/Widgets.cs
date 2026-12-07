using System.Drawing.Drawing2D;

namespace PolymarketDashboard;

/// <summary>Reusable widgets: flat buttons, cards, stat cards with progress
/// bars, risk meters, pills — all sized from Theme tokens so the grid stays even.</summary>
public static class Widgets
{
    // ── flat button with fixed height and themed states ────────────────
    public sealed class FlatButton : Button
    {
        public bool Danger { get; set; }
        public bool Success { get; set; }
        public bool Secondary { get; set; }
        public bool Ghost { get; set; }
        public bool Accent { get; set; }

        public FlatButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Height = Theme.ControlH;
            Margin = new Padding(0, 0, Theme.BtnGap, 0); // spacing between buttons — user requirement
            Padding = new Padding(Theme.PadM, 0, Theme.PadM, 0);
            MinimumSize = new Size(64, Theme.ControlH);
            AutoSize = true; // grows with text, height pinned by MinimumSize
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            TextAlign = ContentAlignment.MiddleCenter;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(FaceColor);
            using var path = Rounded(ClientRectangle, 6);
            g.FillPath(bg, path);
            if (Focused && ShowFocusCues)
                using (var focusPen = new Pen(Theme.Blue) { DashStyle = DashStyle.Dot })
                    g.DrawPath(focusPen, path);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        private Color FaceColor => Ghost ? Theme.Bg3
            : Danger ? Theme.Red2
            : Success ? Theme.Green2
            : Accent ? Theme.Blue2
            : Secondary ? Theme.Bg3
            : Theme.Bg3;
    }

    public static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        if (r.Width < d || r.Height < d) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static FlatButton MakeButton(string text, Action onClick, string kind = "secondary")
    {
        var b = new FlatButton { Text = text };
        switch (kind)
        {
            case "success": b.Success = true; b.ForeColor = Color.FromArgb(167, 243, 208); break;
            case "danger": b.Danger = true; b.ForeColor = Theme.Red; break;
            case "ghost": b.Ghost = true; b.ForeColor = Theme.Text2; break;
            case "accent": b.Accent = true; b.ForeColor = Theme.Blue; break;
            default: b.Secondary = true; b.ForeColor = Theme.Text; break;
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    // ── card container ─────────────────────────────────────────────────
    public sealed class Card : Panel
    {
        public string Title { get; set; } = "";
        public Control? TitleRight { get; set; }

        private readonly Panel _header = new() { Height = 30, Dock = DockStyle.Top, Padding = new Padding(Theme.PadM, 0, Theme.PadM, 0) };
        internal readonly Label _titleLabel = new()
        {
            Dock = DockStyle.Left, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft,
            Font = Theme.UiBold, ForeColor = Theme.Text2, UseMnemonic = false, // P&L must keep its &
        };
        internal Panel Header => _header;
        public Panel Body { get; } = new() { Dock = DockStyle.Fill, Padding = new Padding(0) };

        /// <summary>Stable id used by the tile layout (show/hide, resize, persist).</summary>
        public string TileKey { get; init; } = "";

        /// <summary>Raised when the card header is double-clicked (expand/collapse the tile).</summary>
        public event Action<Card>? TileResizeRequested;

        public Card(string title)
        {
            Title = title;
            BackColor = Theme.Bg2;
            Padding = new Padding(1);
            _titleLabel.Text = Title;
            _header.Controls.Add(_titleLabel);
            Controls.Add(Body);
            Controls.Add(_header);
            // double-click anywhere on the header expands the tile inside its pane
            _header.DoubleClick += (_, _) => TileResizeRequested?.Invoke(this);
            _titleLabel.DoubleClick += (_, _) => TileResizeRequested?.Invoke(this);
            _header.Cursor = Cursors.Hand;
            // A header widget that moved to its own line (PositionHeaderRow) frees width for the
            // title, and that move does not resize the card - refit on the header's own resize too.
            _header.Resize += (_, _) => FitTitle();
        }

        public void SetTitle(string text) { _titleLabel.Text = text; }

        protected override void OnResize(EventArgs eventargs)
        {
            base.OnResize(eventargs);
            FitTitle();
        }

        /// <summary>Fits or elides the title against the width the widgets on its own header row leave.</summary>
        internal void FitTitle()
        {
            // reserve only what the header's own widgets occupy; a fixed 56px reservation
            // elided titles like "ПОЗИЦИИ ПО КАТЕГОРИЯМ" on cards that have no widgets at all
            var reserved = 0;
            try
            {
                foreach (Control control in _header.Controls.Cast<Control>().ToArray())
                {
                    if (ReferenceEquals(control, _titleLabel) || !control.Visible) continue;
                    // A widget on its own header line (PositionHeaderRow drops the filter row to y=30
                    // when it does not fit beside the title) does not compete with the title for width;
                    // counting it elided the title to "OP..." in a narrow card.
                    if (control.Top >= 30) continue;
                    reserved += control.Width + control.Margin.Horizontal;
                }
            }
            catch { reserved = 56; }   // header mid-mutation during construction: keep the old reserve
            var maxTitle = Width - Theme.PadM * 2 - Math.Max(0, reserved);
            var preferred = TextRenderer.MeasureText(_titleLabel.Text, _titleLabel.Font).Width + 4;
            if (maxTitle >= preferred)
            {
                _titleLabel.AutoEllipsis = false;
                _titleLabel.AutoSize = true;
                _titleLabel.Dock = DockStyle.Left;
            }
            else if (Width > 80)
            {
                _titleLabel.Dock = DockStyle.None;
                _titleLabel.AutoSize = false;
                _titleLabel.AutoEllipsis = true;
                _titleLabel.SetBounds(Theme.PadM, 4, Math.Max(30, maxTitle), 20);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            using var border = new Pen(Theme.Border);
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = Rounded(rect, 6);
            g.DrawPath(border, path);
            // header underline
            g.DrawLine(border, Theme.PadM, _header.Height, Width - Theme.PadM, _header.Height);
        }
    }

    // ── stat card ──────────────────────────────────────────────────────
    public sealed class StatCard : Control
    {
        private readonly Label _title = new() { Font = Theme.UiSmall, ForeColor = Theme.Text2, AutoSize = true, Padding = new Padding(0), UseMnemonic = false, BackColor = Theme.Bg2 };
        private readonly Label _value = new() { Font = Theme.UiBig, AutoSize = false, AutoEllipsis = true, Padding = new Padding(0), BackColor = Theme.Bg2 };
        private readonly Label _sub = new() { Font = Theme.MonoTiny, ForeColor = Theme.Text3, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, BackColor = Theme.Bg2 };
        private readonly Panel _barWrap = new() { Height = 4 };
        private readonly Panel _bar = new() { Width = 0, Height = 4, BackColor = Theme.Green };
        private double _barFrac;

        public StatCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Theme.Bg2;
            Controls.Add(_title);
            Controls.Add(_value);
            Controls.Add(_sub);
            _barWrap.Controls.Add(_bar);
            Controls.Add(_barWrap);
            _barWrap.Paint += (_, e) =>
            {
                using var track = new SolidBrush(Theme.Bg3);
                e.Graphics.FillRectangle(track, 0, 0, _barWrap.Width, _barWrap.Height);
            };
            SizeChanged += (_, _) => LayoutChildren();
        }

        private void LayoutChildren()
        {
            // bottom-anchored rhythm: bar ← sub ← value; every height comes from the font metrics,
            // because fixed 16/26/14 boxes clipped digit descenders at 125% scaling
            var pad = Theme.CardPad;
            var titleH = _title.Font.Height + 2;
            var valueH = _value.Font.Height + 6;
            var subH = _sub.Font.Height + 2;
            var barY = Height - Theme.PadS - 4;
            var subY = barY - subH;
            var top = pad + titleH + 2;
            // the value may not be taller than the space left above the sub-line, or the two
            // labels overlap and the digits look cut
            var valueHeight = Math.Max(14, Math.Min(valueH, subY - top - 2));
            _title.SetBounds(pad, 2, Width - pad * 2, titleH);
            _value.SetBounds(pad, subY - valueHeight - 2, Width - pad * 2, valueHeight);
            _sub.SetBounds(pad, subY, Width - pad * 2, subH);
            _barWrap.SetBounds(pad, barY, Width - pad * 2, 4);
            _bar.Height = 4;
            // a zero-progress bar must still render at least one pixel; also rescale on resize
            _bar.Width = Math.Max(1, (int)Math.Clamp(_barFrac * _barWrap.Width, 0, _barWrap.Width));
        }

        public void Set(string title, string value, Color color, string sub, double barFrac, Color barColor)
        {
            _title.Text = title;
            _value.Text = value;
            _value.ForeColor = color;
            _sub.Text = sub;
            _bar.BackColor = barColor;
            _barFrac = barFrac;
            LayoutChildren();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            using var border = new Pen(Theme.Border);
            using var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 6);
            g.DrawPath(border, path);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            LayoutChildren();
        }
    }

    // ── risk meter row ─────────────────────────────────────────────────
    public sealed class RiskMeter : Control
    {
        private readonly Label _label = new() { Font = Theme.UiSmall, AutoSize = false, AutoEllipsis = true, BackColor = Theme.Bg2, ForeColor = Theme.Text };
        private readonly Label _val = new() { Font = Theme.MonoTiny, AutoSize = false, AutoEllipsis = true, BackColor = Theme.Bg2, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleRight };
        private readonly Panel _track = new() { Height = 6, BackColor = Theme.Bg3 };

        public RiskMeter()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = Theme.Bg2;
            ForeColor = Theme.Text;
            Height = 34;
            Controls.Add(_label);
            Controls.Add(_val);
            Controls.Add(_track);
            SizeChanged += (_, _) => LayoutChildren();
        }

        private void LayoutChildren()
        {
            // the value needs whatever its own text measures; the label gets the rest,
            // otherwise "68.1% / 100%" is elided to "68.1% /" at narrow widths
            // text on top, bar underneath: in a 20px row the bar was drawn straight across
            // the labels, which reads as struck-through text
            // one text line + a 3px bar needs ~20px; below that the bar crossed the text
            var textHeight = Math.Max(9, Height - 7);
            var valueWidth = Math.Min(Width, Math.Max(56, TextRenderer.MeasureText(_val.Text, _val.Font).Width + 6));
            _label.SetBounds(0, 0, Math.Max(40, Width - valueWidth), textHeight);
            _val.SetBounds(Math.Max(40, Width - valueWidth), 0, valueWidth, textHeight);
            _track.SetBounds(0, Height - 4, Width, 3);
        }

        public void Set(string label, string val, Color valColor, double frac, bool hasLimit)
        {
            _label.Text = label;
            _val.Text = val;
            _val.ForeColor = valColor;
            LayoutChildren();
            _track.Controls.Clear();
            var fillWidth = (int)Math.Clamp(frac * _track.Width, 0, _track.Width);
            if (fillWidth <= 0) return;
            var fill = new Panel
            {
                Width = fillWidth,
                Height = _track.Height,
                BackColor = hasLimit
                    ? frac > 0.85 ? Theme.Red : frac > 0.6 ? Theme.Amber : Theme.Green
                    : Theme.Green,
                Location = Point.Empty,
            };
            _track.Controls.Add(fill);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            LayoutChildren();
        }
    }

    // ── status badge ───────────────────────────────────────────────────
    public sealed class Badge : Control
    {
        public string Text2 { set => _text = value; }
        private string _text = "";
        private Color _fg = Theme.Text2;
        private Color _bg = Theme.Bg3;

        public Badge()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Font = Theme.UiBold;
            Height = 26;
            Width = 110;
        }

        public void Set(string text, Color fg, Color bg)
        {
            _text = text;
            _fg = fg;
            _bg = bg;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bgBrush = new SolidBrush(_bg);
            using var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 13);
            g.FillPath(bgBrush, path);
            TextRenderer.DrawText(g, _text, Font, ClientRectangle, _fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); SizeToText(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); SizeToText(); }

        private void SizeToText()
        {
            // bare Control has no default width — size to the label (box + text)
            Width = string.IsNullOrEmpty(Text) ? 20 : 12 + 6 + TextRenderer.MeasureText(Text, Font).Width + Theme.PadS;
        }
    }
}

/// <summary>Owner-drawn replacements for the system ComboBox/CheckBox —
/// the system glyphs can't be themed and render as white patches on dark.</summary>
public static class DarkControls
{
    /// <summary>Dark dropdown: click → themed menu with the options.
    /// Replaces ComboBox (DropDownList) — the ▼ button is system-white.</summary>
    public sealed class DarkCombo : Control
    {
        private List<(string Key, string Display)> _items = new();
        private readonly Dictionary<string, string> _keyByDisplay = new();
        private int _index = -1;
        private readonly ContextMenuStrip _menu = new()
        {
            BackColor = Theme.Bg3,
            ForeColor = Theme.Text,
            ShowImageMargin = false,
        };

        public event EventHandler? SelectedChanged;

        public DarkCombo()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Theme.Bg3;
            ForeColor = Theme.Text;
            Height = Theme.InputH;
            Cursor = Cursors.Hand;
            _menu.ItemClicked += (_, args) =>
            {
                var clickedKey = _keyByDisplay.TryGetValue(args.ClickedItem.Text, out var k) ? k : "";
                _index = _items.FindIndex(i => i.Key == clickedKey);
                _menu.Close();
                Invalidate();
                SelectedChanged?.Invoke(this, EventArgs.Empty);
            };
        }

        public void SetItems(List<(string Key, string Display)> items, string selectedKey)
        {
            _items = items;
            _menu.Items.Clear();
            _keyByDisplay.Clear();
            foreach (var (key, display) in items)
            {
                _keyByDisplay[display] = key;
                var item = new ToolStripMenuItem(display)
                {
                    BackColor = Theme.Bg3,
                    ForeColor = Theme.Text,
                };
                item.MouseEnter += (_, _) => item.ForeColor = Theme.Text;
                _menu.Items.Add(item);
            }
            _index = items.FindIndex(i => i.Key == selectedKey);
            Invalidate();
        }

        public string? SelectedKey =>
            _index >= 0 && _index < _items.Count ? _items[_index].Key : null;

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (_items.Count == 0) return;
            _menu.Show(this, new Point(0, Height));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Theme.Bg3);
            using var path = Widgets.Rounded(ClientRectangle, 6);
            g.FillPath(bg, path);
            using var border = new Pen(Theme.Border2);
            g.DrawPath(border, path);
            var text = _index >= 0 && _index < _items.Count ? _items[_index].Display : "";
            const int arrowZone = 22;
            TextRenderer.DrawText(g, text, Font,
                new Rectangle(Theme.PadS, 0, Width - arrowZone - Theme.PadS * 2, Height),
                Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, "▼", Font,
                new Rectangle(Width - arrowZone - 4, 0, arrowZone, Height),
                Theme.Text2, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }
    }

    /// <summary>Dark checkbox: owner-drawn box + check glyph + label.
    /// Replaces CheckBox — the white glyph box can't be themed.</summary>
    public sealed class DarkToggle : Control
    {
        private bool _checked;

        public event EventHandler? CheckedChanged;

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public DarkToggle()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            // BackColor stays ambient (inherits parent) — Control does not
            // support transparent backgrounds
            ForeColor = Theme.Text;
            Cursor = Cursors.Hand;
            Height = 20;
            SizeToText();
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Checked = !Checked;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var box = new Rectangle(0, (Height - 12) / 2, 12, 12);
            using var bgBrush = new SolidBrush(_checked ? Theme.Blue2 : Theme.Bg3);
            using var path = Widgets.Rounded(box, 3);
            g.FillPath(bgBrush, path);
            using var border = new Pen(_checked ? Theme.Blue : Theme.Text2);
            g.DrawPath(border, path);
            if (_checked)
                TextRenderer.DrawText(g, "✓", Font,
                    new Rectangle(box.X - 1, box.Y - 2, box.Width + 2, box.Height + 2),
                    Theme.Green, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, Text, Font,
                new Rectangle(box.Right + 6, 0, Width - box.Right - 6, Height),
                Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); SizeToText(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); SizeToText(); }

        private void SizeToText()
        {
            // bare Control has no default width — size to the label (box + text)
            Width = string.IsNullOrEmpty(Text) ? 20 : 12 + 6 + TextRenderer.MeasureText(Text, Font).Width + Theme.PadS;
        }
    }
}
