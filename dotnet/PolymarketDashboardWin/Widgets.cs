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
            case "success": b.Success = true; b.ForeColor = Theme.Green; break;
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
            Font = Theme.UiTitle, ForeColor = Theme.Text2, UseMnemonic = false, // P&L must keep its &
        };
        internal Panel Header => _header;
        public Panel Body { get; } = new() { Dock = DockStyle.Fill, Padding = new Padding(0) };

        public Card(string title)
        {
            Title = title;
            BackColor = Theme.Bg2;
            Padding = new Padding(1);
            _titleLabel.Text = Title;
            _header.Controls.Add(_titleLabel);
            Controls.Add(Body);
            Controls.Add(_header);
        }

        public void SetTitle(string text) { _titleLabel.Text = text; }

        protected override void OnResize(EventArgs eventargs)
        {
            base.OnResize(eventargs);
            // cap the title only when header widgets need the room; restore otherwise
            var maxTitle = Width - Theme.PadM - 56;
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

        protected override void OnPaintBackground(PaintEventArgs e) { /* double buffer via OnPaint */ }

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
        private readonly Label _title = new() { Font = Theme.UiSmall, ForeColor = Theme.Text2, AutoSize = true, Padding = new Padding(0), UseMnemonic = false };
        private readonly Label _value = new() { Font = Theme.UiBig, AutoSize = false, AutoEllipsis = true, Padding = new Padding(0) };
        private readonly Label _sub = new() { Font = Theme.MonoTiny, ForeColor = Theme.Text3, AutoSize = false, AutoEllipsis = true, UseMnemonic = false };
        private readonly Panel _barWrap = new() { Height = 4 };
        private readonly Panel _bar = new() { Width = 0, BackColor = Theme.Green };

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
            // bottom-anchored rhythm: bar ← sub ← value, value shrinks first
            var pad = Theme.CardPad;
            var barY = Height - Theme.PadS - 4;
            var subY = barY - 16;
            var valueY = Math.Max(pad + 12, subY - 32);
            _title.SetBounds(pad, 2, Width - pad * 2, 16);
            _value.SetBounds(pad, valueY, Width - pad * 2, Math.Max(18, subY - valueY - 2));
            _sub.SetBounds(pad, subY, Width - pad * 2, 14);
            _barWrap.SetBounds(pad, barY, Width - pad * 2, 4);
        }

        public void Set(string title, string value, Color color, string sub, double barFrac, Color barColor)
        {
            _title.Text = title;
            _value.Text = value;
            _value.ForeColor = color;
            _sub.Text = sub;
            _bar.BackColor = barColor;
            _bar.Height = 4;
            _bar.Width = (int)Math.Clamp(barFrac * (_barWrap.Width), 0, _barWrap.Width);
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
        private readonly Label _label = new() { Font = Theme.Ui, AutoSize = false, AutoEllipsis = true, BackColor = Color.Transparent };
        private readonly Label _val = new() { Font = Theme.MonoTiny, AutoSize = false, AutoEllipsis = true, BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleRight };
        private readonly Panel _track = new() { Height = 6, BackColor = Theme.Bg3 };

        public RiskMeter()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Height = 34;
            Controls.Add(_label);
            Controls.Add(_val);
            Controls.Add(_track);
            SizeChanged += (_, _) => LayoutChildren();
        }

        private void LayoutChildren()
        {
            // fixed halves with ellipsis — label and value can never collide
            _label.SetBounds(0, 0, Math.Max(40, Width / 2), 16);
            _val.SetBounds(Math.Max(40, Width / 2), 0, Math.Max(40, Width - Width / 2), 16);
            _track.SetBounds(0, 20, Width, 6);
        }

        public void Set(string label, string val, Color valColor, double frac, bool hasLimit)
        {
            _label.Text = label;
            _val.Text = val;
            _val.ForeColor = valColor;
            var fill = new Panel
            {
                Width = (int)Math.Clamp(frac * _track.Width, 0, _track.Width),
                Height = 6,
                BackColor = hasLimit
                    ? frac > 0.85 ? Theme.Red : frac > 0.6 ? Theme.Amber : Theme.Green
                    : Theme.Green,
                Location = Point.Empty,
            };
            _track.Controls.Clear();
            _track.Controls.Add(fill);
            LayoutChildren();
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

        protected override void OnTextChanged(EventArgs e) => Invalidate();
    }
}
