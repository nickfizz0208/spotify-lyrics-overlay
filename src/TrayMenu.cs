using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Keep the native menu for keyboard navigation, hit testing and submenu placement.
internal sealed class TrayMenu : ContextMenuStrip
{
    private readonly ToolStripLabel header = new ToolStripLabel { AutoToolTip = false };
    // The tray shows only frequent actions. Every setting lives in SettingsModel,
    // which is never shown as a menu: the settings window renders it.
    internal readonly ToolStripMenuItem Resync = new ToolStripMenuItem("重新同步歌詞") { Tag = "\uE895" };
    internal readonly ToolStripMenuItem NextVersion = new ToolStripMenuItem("換一個歌詞版本") { Tag = "\uE8AB" };
    internal readonly ToolStripMenuItem SearchLyrics = new ToolStripMenuItem("手動搜尋歌詞") { Tag = "\uE721" };
    internal readonly ToolStripMenuItem MoveLyrics = new ToolStripMenuItem("移動／調整大小") { Tag = "\uE7C2" };
    internal readonly ToolStripMenuItem GameMode = new ToolStripMenuItem("遊戲模式") { Tag = "\uE7FC" };
    internal readonly ToolStripMenuItem LockEdit = new ToolStripMenuItem("鎖定字幕編輯") { Tag = "\uE72E" };
    internal readonly ToolStripMenuItem Settings = new ToolStripMenuItem("設定") { Tag = "\uE713" };
    internal readonly ToolStripMenuItem UpdateAction = new ToolStripMenuItem("檢查更新") { Tag = "\uE896" };
    internal readonly ToolStripMenuItem ToggleOverlay = new ToolStripMenuItem("隱藏浮窗") { Tag = "\uE7B3" };
    internal readonly ToolStripMenuItem Quit = new ToolStripMenuItem("結束（v" + OverlayRelease.CurrentVersion + "）") { Tag = "\uE7E8" };
    internal readonly ToolStripMenuItem SettingsModel = new ToolStripMenuItem("設定");
    internal readonly ToolStripMenuItem OverlayControls = new ToolStripMenuItem("浮窗控制");
    internal readonly SettingsSection Appearance, Lyrics, Players, General;
    // Raised when settings are about to be shown, so values read from Windows can refresh.
    internal event Action SettingsOpening;
    internal void RaiseSettingsOpening() { if (SettingsOpening != null) SettingsOpening(); }
    private MenuRenderer theme;

    internal TrayMenu()
    {
        ShowItemToolTips = true;
        Items.AddRange(new ToolStripItem[] { header, Resync, NextVersion, SearchLyrics, new ToolStripSeparator(), MoveLyrics, LockEdit, GameMode, Settings,
            UpdateAction, new ToolStripSeparator(), ToggleOverlay, new ToolStripSeparator(), Quit });
        Appearance = new SettingsSection(SettingsModel, "外觀");
        Lyrics = new SettingsSection(SettingsModel, "歌詞");
        Players = new SettingsSection(SettingsModel, "播放器");
        General = new SettingsSection(SettingsModel, "一般");
        SetStatus(null, null, "等待 Spotify 或 YouTube Music 播放");
    }

    // Every setting, whatever group it sits in.
    internal System.Collections.Generic.IEnumerable<ToolStripMenuItem> SettingItems
    {
        get
        {
            foreach (ToolStripItem item in SettingsModel.DropDownItems)
                if (item is ToolStripMenuItem) yield return (ToolStripMenuItem)item;
        }
    }

    internal void SetStatus(string song, string artist, string status)
    {
        string title = string.IsNullOrWhiteSpace(song) ? "Spotify 歌詞浮窗" : song;
        string detail = string.IsNullOrWhiteSpace(artist) ? status : status + " · " + artist;
        if (header.Text == title && header.AccessibleDescription == detail) return;
        header.Text = title;
        header.AccessibleName = title;
        header.AccessibleDescription = detail;
        header.ToolTipText = title + Environment.NewLine + detail;
        header.Invalidate();
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        base.OnOpening(e);
        if (!e.Cancel) ApplyScale(CursorDpi());
    }

    internal void ApplyScale(int dpi)
    {
        int available = Screen.FromPoint(Cursor.Position).WorkingArea.Height;
        if (theme != null && theme.Dpi == dpi && theme.Available == available) return;
        MenuRenderer previous = theme;
        theme = new MenuRenderer(dpi, available);
        theme.Style(this, 204);
        if (previous != null) previous.Dispose();
    }

    private static int CursorDpi()
    {
        // NotifyIcon menus may open on a different monitor from the overlay.
        uint x, y;
        IntPtr monitor = MonitorFromPoint(Cursor.Position, 2);
        if (GetDpiForMonitor(monitor, 0, out x, out y) == 0 && x > 0) return (int)x;
        using (var screen = Graphics.FromHwnd(IntPtr.Zero)) return (int)screen.DpiX;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && theme != null) { theme.Dispose(); theme = null; }
    }

    // A caption row followed by its settings and a closing separator.
    internal sealed class SettingsSection
    {
        private readonly ToolStripMenuItem owner;
        internal readonly ToolStripLabel Caption;
        internal readonly ToolStripSeparator End = new ToolStripSeparator();
        internal readonly System.Collections.Generic.List<ToolStripMenuItem> Items =
            new System.Collections.Generic.List<ToolStripMenuItem>();

        internal SettingsSection(ToolStripMenuItem owner, string title)
        {
            this.owner = owner;
            Caption = new SectionCaption(title);
            owner.DropDownItems.Add(Caption);
            owner.DropDownItems.Add(End);
        }

        internal void Add(ToolStripMenuItem item)
        {
            owner.DropDownItems.Insert(owner.DropDownItems.IndexOf(End), item);
            Items.Add(item);
        }
    }

    internal sealed class SectionCaption : ToolStripLabel
    {
        internal SectionCaption(string text) : base(text) { AutoToolTip = false; }
    }

    private sealed class MenuRenderer : ToolStripRenderer, IDisposable
    {
        private static readonly Color Surface = Color.FromArgb(34, 34, 34);
        private static readonly Color Hover = Color.FromArgb(54, 54, 54);
        private static readonly Color Ink = Color.FromArgb(244, 244, 244);
        private static readonly Color Muted = Color.FromArgb(190, 190, 190);
        private static readonly Color Rule = Color.FromArgb(72, 72, 72);
        private static Color Caption { get { return UiTheme.Accent; } }
        private const TextFormatFlags Line = TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        private readonly Font normal, bold, small, icons;
        internal readonly int Dpi, Available;

        internal MenuRenderer(int dpi, int available)
        {
            Available = available;
            Dpi = dpi;
            normal = new Font("Microsoft JhengHei UI", Px(12), FontStyle.Regular, GraphicsUnit.Pixel);
            bold = new Font(normal, FontStyle.Bold);
            small = new Font(normal.FontFamily, Px(11), FontStyle.Regular, GraphicsUnit.Pixel);
            if (SettingsWindow.IconFont != null) icons = new Font(SettingsWindow.IconFont, Px(12), FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private int Px(int value) { return (value * Dpi + 48) / 96; }

        internal void Style(ToolStripDropDownMenu menu, int width)
        {
            menu.SuspendLayout();
            menu.AutoSize = false;
            menu.ShowCheckMargin = menu.ShowImageMargin = false;
            menu.Font = normal;
            menu.Renderer = this;
            menu.BackColor = Surface;
            menu.ForeColor = Ink;
            int height = 0;
            foreach (ToolStripItem item in menu.Items)
            {
                item.AutoSize = false;
                item.Margin = Padding.Empty;
                int row = Px(item is SectionCaption ? 24 : item is ToolStripSeparator ? 9 : item is ToolStripLabel ? 66 : 32);
                item.Size = new Size(Px(width) - menu.Padding.Horizontal, row);
                height += row;
                var command = item as ToolStripMenuItem;
                if (command != null && command.HasDropDownItems)
                    Style((ToolStripDropDownMenu)command.DropDown, menu is TrayMenu ? 168 : 136);
            }
            menu.Size = new Size(Px(width), height + menu.Padding.Vertical);
            // Keep the status header and the isolated exit command at full size.
            // On small work areas share the remaining space among the other actions.
            var tray = menu as TrayMenu;
            int limit = Math.Min(menu.Height, Available - Px(8));
            int excess = height + menu.Padding.Vertical - limit;
            if (tray != null && excess > 0)
            {
                int count = 0;
                foreach (ToolStripItem item in menu.Items)
                    if (item is ToolStripMenuItem && item != tray.Quit) count++;
                if (count > 0)
                {
                    int row = Math.Max(normal.Height + Px(2), Px(32) - (excess + count - 1) / count);
                    foreach (ToolStripItem item in menu.Items)
                        if (item is ToolStripMenuItem && item != tray.Quit) item.Height = row;
                    menu.Height = height + menu.Padding.Vertical - count * (Px(32) - row);
                }
            }
            menu.ResumeLayout(true);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(Surface);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || !(e.Item.Selected || e.Item.Pressed)) return;
            var box = new Rectangle(Px(4), Px(1), e.ToolStrip.Width - Px(8), e.Item.Height - Px(2));
            using (var brush = new SolidBrush(Hover)) e.Graphics.FillRectangle(brush, box);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            ToolStripItem item = e.Item;
            int inset = Px(12) - item.Bounds.Left;
            int width = e.ToolStrip.Width - Px(24);
            if (item is SectionCaption)
            {
                TextRenderer.DrawText(e.Graphics, item.Text, small, new Rectangle(inset, Px(4), width, item.Height - Px(4)),
                    Caption, Line);
                return;
            }
            if (item is ToolStripLabel)
            {
                TextRenderer.DrawText(e.Graphics, item.Text, bold, new Rectangle(inset, Px(8), width, Px(22)), Ink, Line);
                TextRenderer.DrawText(e.Graphics, item.AccessibleDescription, small,
                    new Rectangle(inset, Px(33), width, Px(19)), Muted, Line);
                using (var pen = new Pen(Rule))
                    e.Graphics.DrawLine(pen, Px(6) - item.Bounds.Left, Px(62), item.Width - Px(4), Px(62));
                return;
            }
            var command = (ToolStripMenuItem)item;
            if (command.Checked || command.HasDropDownItems) width -= Px(16);
            string glyph = command.Tag as string;
            if (glyph != null && icons != null)
            {
                TextRenderer.DrawText(e.Graphics, glyph, icons, new Rectangle(inset, 0, Px(20), item.Height), Muted, Line);
                inset += Px(28);
                width -= Px(28);
            }
            // A pending update is highlighted.
            Color ink = !item.Enabled ? Color.FromArgb(122, 122, 122) : command.Name == "Highlight" ? Caption : Ink;
            TextRenderer.DrawText(e.Graphics, command.Text, normal, new Rectangle(inset, 0, width, item.Height), ink, Line);
            if (!command.Checked) return;
            int x = e.ToolStrip.Width - Px(19), y = item.Height / 2;
            using (var pen = new Pen(Ink, 1.4f * Dpi / 96))
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(pen, new[] { new Point(x - Px(4), y), new Point(x - Px(1), y + Px(3)),
                    new Point(x + Px(5), y - Px(4)) });
            }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            int x = e.Item.Owner.Width - Px(15), y = e.Item.Height / 2;
            using (var pen = new Pen(Muted, Dpi / 96f))
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(pen, new[] { new Point(x, y - Px(4)), new Point(x + Px(4), y),
                    new Point(x, y + Px(4)) });
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Rule)) e.Graphics.DrawLine(pen, Px(10), y, e.Item.Width - Px(10), y);
        }

        public void Dispose()
        {
            normal.Dispose();
            bold.Dispose();
            small.Dispose();
            if (icons != null) icons.Dispose();
        }
    }
}
