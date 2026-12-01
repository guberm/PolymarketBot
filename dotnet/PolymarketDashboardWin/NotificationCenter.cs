using System.Text.Json;
using System.Text.Json.Nodes;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace PolymarketDashboard;

/// <summary>Notification center: bell with unread badge + dropdown panel with
/// severity dots, read checkboxes and mark-all — port of the Electron panel.</summary>
public sealed class NotificationCenter : IDisposable
{
    private readonly List<DashboardModel.Notification> _items;
    private readonly DashboardSettings _settings;
    private readonly BellButton _bell;
    private NotificationPanel? _panel;

    public NotificationCenter(DashboardSettings settings)
    {
        _settings = settings;
        _items = settings.GetNotifications();
        _bell = new BellButton();
        _bell.Click += (_, _) => TogglePanel();
        RenderList();
    }

    public Control Bell => _bell;

    public void Add(DashboardModel.Notification notification)
    {
        var timestamp = string.IsNullOrEmpty(notification.Timestamp)
            ? DateTimeOffset.UtcNow.ToString("o") : notification.Timestamp;
        var id = $"{(DashboardModel.AsTime(timestamp) != 0 ? DashboardModel.AsTime(timestamp) : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())}-{Interlocked.Increment(ref _seq)}";
        _items.Clear();
        _items.AddRange(DashboardModel.AppendNotification(_items, notification with { Id = id, Timestamp = timestamp }));
        Persist();
        RenderList();
    }

    private int _seq;

    private void Persist()
    {
        var arr = new JsonArray();
        foreach (var n in _items)
            arr.Add(new JsonObject
            {
                ["kind"] = n.Kind,
                ["severity"] = n.Severity,
                ["detail"] = n.Detail,
                ["timestamp"] = n.Timestamp,
                ["id"] = n.Id,
                ["read"] = n.Read,
            });
        _settings.Set("notifications", arr);
        _settings.Save();
    }

    private void RenderList()
    {
        var unread = DashboardModel.UnreadNotificationCount(_items);
        _bell.SetUnread(unread);
        _bell.SetToolTip(I18n.Tf("notificationBell", unread));
        _panel?.RefreshItems();
    }

    private void TogglePanel()
    {
        if (_panel is { Visible: true }) { _panel.Close(); return; }
        _panel = new NotificationPanel(_items, this)
        {
            StartPosition = FormStartPosition.Manual,
        };
        var anchor = _bell.PointToScreen(new Point(0, _bell.Height));
        _panel.Location = new Point(Math.Max(8, anchor.X - 340), anchor.Y + Theme.PadXs);
        _panel.Show(_bell.FindForm());
        _panel.RefreshItems();
    }

    public void MarkRead(string id)
    {
        _items.Clear();
        _items.AddRange(DashboardModel.MarkNotificationRead(_items, id));
        Persist();
        RenderList();
    }

    public void MarkAllRead()
    {
        _items.Clear();
        _items.AddRange(DashboardModel.MarkAllNotificationsRead(_items));
        Persist();
        RenderList();
    }

    public void Dispose() => _panel?.Close();

    // ── bell with unread count badge ───────────────────────────────────
    private sealed class BellButton : Control
    {
        private int _unread;
        private string _tooltip = "";

        public BellButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Size = new Size(34, Theme.ControlH);
            BackColor = Theme.Bg3;
            Cursor = Cursors.Hand;
        }

        public void SetUnread(int unread) { _unread = unread; Invalidate(); }
        public void SetToolTip(string text) { _tooltip = text; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Widgets.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 6);
            using var bg = new SolidBrush(Theme.Bg3);
            g.FillPath(bg, path);
            TextRenderer.DrawText(g, "🔔", new Font("Segoe UI Emoji", 10F), ClientRectangle, Theme.Text2,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (_unread > 0)
            {
                var text = _unread > 99 ? "99+" : _unread.ToString();
                var size = TextRenderer.MeasureText(text, Theme.MonoTiny);
                var rect = new Rectangle(Width - size.Width - 6, 1, size.Width + 6, 14);
                using var badgeBg = new SolidBrush(Theme.Red);
                using var badgePath = Widgets.Rounded(rect, 7);
                g.FillPath(badgeBg, badgePath);
                TextRenderer.DrawText(g, text, Theme.MonoTiny, rect, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            var tip = new ToolTip();
            tip.SetToolTip(this, _tooltip);
        }
    }

    // ── dropdown panel ─────────────────────────────────────────────────
    private sealed class NotificationPanel : Form
    {
        private readonly List<DashboardModel.Notification> _items;
        private readonly NotificationCenter _center;
        private readonly FlowLayoutPanel _list = new()
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Dock = DockStyle.Fill,
            BackColor = Theme.Bg2,
        };

        public NotificationPanel(List<DashboardModel.Notification> items, NotificationCenter center)
        {
            _items = items;
            _center = center;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            Size = new Size(360, 420);
            BackColor = Theme.Bg2;
            StartPosition = FormStartPosition.Manual;

            var header = new Panel { Dock = DockStyle.Top, Height = 36, BackColor = Theme.Bg3, Padding = new Padding(Theme.PadS) };
            var title = new Label { Text = I18n.T("notificationsTitle"), Font = Theme.UiTitle, ForeColor = Theme.Text, AutoSize = true };
            var markAll = Widgets.MakeButton(I18n.T("markAllRead"), () => center.MarkAllRead(), "ghost");
            markAll.AutoSize = false;
            markAll.Size = new Size(120, 24);
            header.Controls.Add(markAll);
            header.Controls.Add(title);
            header.Resize += (_, _) => markAll.Location = new Point(header.Width - markAll.Width - Theme.PadS, Theme.PadXs + 1);
            Controls.Add(_list);
            Controls.Add(header);

            Deactivate += (_, _) => Close();
            RefreshItems();
        }

        public void RefreshItems()
        {
            _list.SuspendLayout();
            _list.Controls.Clear();
            if (_items.Count == 0)
            {
                _list.Controls.Add(new Label
                {
                    Text = I18n.T("emptyNotifications"),
                    ForeColor = Theme.Text3,
                    AutoSize = true,
                    Margin = new Padding(Theme.PadM),
                });
            }
            foreach (var n in _items.Take(50))
            {
                var item = new NotificationItem(n, _center) { Margin = new Padding(Theme.PadS, 0, Theme.PadS, Theme.PadS) };
                _list.Controls.Add(item);
            }
            _list.ResumeLayout();
        }
    }

    private sealed class NotificationItem : Panel
    {
        private readonly DashboardModel.Notification _notification;
        private readonly NotificationCenter _center;

        public NotificationItem(DashboardModel.Notification notification, NotificationCenter center)
        {
            _notification = notification;
            _center = center;
            Width = 340;
            AutoSize = true;
            BackColor = notification.Read ? Theme.Bg2 : Theme.Bg3;
            Padding = new Padding(Theme.PadS);

            var dotColor = notification.Severity switch
            {
                "critical" => Theme.Red,
                "warning" => Theme.Amber,
                "success" => Theme.Green,
                _ => Theme.Blue,
            };

            var title = new Label
            {
                Text = I18n.NotificationTitle(notification.Kind),
                Font = Theme.UiBold,
                ForeColor = Theme.Text,
                AutoSize = true,
                Location = new Point(18, 2),
            };
            var time = new Label
            {
                Text = FormatTime(notification.Timestamp),
                Font = Theme.MonoTiny,
                ForeColor = Theme.Text3,
                AutoSize = true,
                Location = new Point(title.Right + Theme.PadS, 4),
            };
            var detail = new Label
            {
                Text = notification.Detail,
                Font = Theme.UiSmall,
                ForeColor = Theme.Text2,
                AutoSize = false,
                MaximumSize = new Size(300, 0),
                Location = new Point(18, title.Bottom + 2),
            };
            detail.Height = TextRenderer.MeasureText(detail.Text, detail.Font, new Size(300, int.MaxValue)).Height;

            var read = new Widgets.DarkControls.DarkToggle
            {
                Text = notification.Read ? I18n.T("readNotification") : I18n.T("markRead"),
                Checked = notification.Read,
                Font = Theme.UiSmall,
                ForeColor = Theme.Text3,
                Location = new Point(18, detail.Bottom + 2),
                Width = 200,
            };
            read.CheckedChanged += (_, _) =>
            {
                if (read.Checked) _center.MarkRead(_notification.Id);
                else if (notification.Read) read.Checked = true; // already read — stays read
            };

            Controls.Add(title);
            Controls.Add(time);
            Controls.Add(detail);
            Controls.Add(read);

            Paint += (_, e) =>
            {
                using var b = new SolidBrush(dotColor);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.FillEllipse(b, 6, 8, 8, 8);
            };
            Height = read.Bottom + Theme.PadS;
        }

        private static string FormatTime(string iso)
        {
            if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dto))
                return dto.LocalDateTime.ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);
            return iso;
        }
    }
}
