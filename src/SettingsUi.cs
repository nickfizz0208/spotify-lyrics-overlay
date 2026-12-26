using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// A dark settings window built from the same setting items the program already
// keeps (TrayMenu.SettingsModel), so behaviour such as the online-translation
// confirmation stays in one place and the window always matches the settings.
internal sealed class SettingsWindow : Form, IMessageFilter
{
    internal static readonly Color Surface = Color.FromArgb(24, 24, 26);
    internal static readonly Color Side = Color.FromArgb(30, 30, 33);
    internal static readonly Color CardColor = Color.FromArgb(38, 38, 42);
    internal static readonly Color Rule = Color.FromArgb(58, 58, 64);
    internal static readonly Color Ink = Color.FromArgb(240, 240, 242);
    internal static readonly Color Muted = Color.FromArgb(160, 160, 168);
    internal static readonly Color Green = Color.FromArgb(30, 215, 96);
    internal static readonly Color Chosen = Color.FromArgb(50, 78, 71);
    internal static readonly Color Raised = Color.FromArgb(52, 52, 58);
    internal const string FontName = "Microsoft JhengHei UI";
    internal static readonly string IconFont = PickIconFont();

    internal static readonly string[] Categories = { "外觀", "歌詞", "播放器", "浮窗", "一般", "快捷鍵", "關於與更新" };
    private static readonly string[] Glyphs = { "", "", "", "", "", "", "" };
    private static readonly Dictionary<string, string> Hints = new Dictionary<string, string>
    {
        { "陰影", "純黑字不加陰影，保留其他字色的設定" },
        { "字幕顏色", "自訂單色、漸層、取色器或 HEX 色號" },
        { "字幕描邊", "沿字形加外框，預設超淺灰" },
        { "背景底色", "只包覆目前演唱的原文" },
        { "底色形狀", "預設直角，也可選圓角氣泡" },
        { "透明度", "整個字幕一起變淡，淡入淡出照常" },
        { "歌詞行數", "目前唱的這句永遠在中間" },
        { "KTV 逐字高亮", "「含估算」讓沒有逐字時間的句子也會動" },
        { "歌詞來源", "自動：酷狗 → 網易雲 → QQ → LRCLIB" },
        { "繁中翻譯", "「僅現成譯文」不會把歌詞送去翻譯" },
        { "讀取瀏覽器播放", "YouTube Music 使用者請安裝成 App 並打開" },
        { "影片播放時自動隱藏", "瀏覽器在播影片時，歌詞自動淡出" },
        { "自動檢查更新", "啟動時和之後每六小時檢查一次" },
        { "開機自動啟動", "登入 Windows 後在背景執行" },
    };

    private readonly TrayMenu menu;
    private readonly Overlay overlay;
    private readonly SyncedLyrics lyrics;
    private readonly Panel content;
    private readonly TextBox search;
    private readonly List<NavItem> nav = new List<NavItem>();
    private PreviewBox preview;
    private bool editingInk;
    internal int CurrentCategory { get; private set; }
    internal Panel Content { get { return content; } }

    internal SettingsWindow(TrayMenu menu, Overlay overlay, SyncedLyrics lyrics)
    {
        this.menu = menu;
        this.overlay = overlay;
        this.lyrics = lyrics;
        Text = "設定";
        Font = new Font(FontName, 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Surface;
        ForeColor = Ink;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(900, 640);
        MinimumSize = new Size(780, 520);
        ShowInTaskbar = true;
        using (var stream = typeof(SettingsWindow).Assembly.GetManifestResourceStream("SpotifyLyricsOverlay.ico"))
            if (stream != null) Icon = new Icon(stream);

        var sidebar = new Panel { Dock = DockStyle.Left, Width = 216, BackColor = Surface };
        var sideCard = new RoundPanel { Fill = Side };
        sidebar.Controls.Add(sideCard);
        var field = Color.FromArgb(42, 42, 47);
        var searchBox = new RoundPanel { Fill = field, BackColor = Side, Radius = 9 };
        search = new TextBox
        {
            BorderStyle = BorderStyle.None, BackColor = field,
            ForeColor = Ink, Font = new Font(FontName, 10), Text = "",
        };
        search.HandleCreated += delegate { SendMessage(search.Handle, 0x1501, (IntPtr)1, "搜尋設定"); };
        var lens = new Label
        {
            Text = IconFont != null ? "\uE721" : "", Font = new Font(IconFont ?? FontName, 9.5f), ForeColor = Muted,
            BackColor = field, TextAlign = ContentAlignment.MiddleCenter,
        };
        lens.Click += delegate { search.Focus(); };
        searchBox.Controls.Add(lens);
        searchBox.Controls.Add(search);
        searchBox.Layout += delegate
        {
            lens.Bounds = new Rectangle(8, 0, 20, searchBox.Height);
            search.Bounds = new Rectangle(32, (searchBox.Height - search.PreferredHeight) / 2, searchBox.Width - 42, search.PreferredHeight);
        };
        searchBox.Click += delegate { search.Focus(); };
        sideCard.Controls.Add(searchBox);
        for (int i = 0; i < Categories.Length; i++)
        {
            int index = i;
            var item = new NavItem(Glyphs[i], Categories[i]);
            item.Click += delegate { search.Text = ""; ShowCategory(index); };
            sideCard.Controls.Add(item);
            nav.Add(item);
        }
        sidebar.Layout += delegate
        {
            sideCard.Bounds = new Rectangle(16, 16, sidebar.Width - 16, sidebar.Height - 32);
        };
        sideCard.Layout += delegate
        {
            int w = sideCard.Width - 24;
            searchBox.Bounds = new Rectangle(12, 14, w, 36);
            for (int i = 0; i < nav.Count; i++) nav[i].Bounds = new Rectangle(12, 64 + i * 44, w, 42);
        };
        search.TextChanged += delegate
        {
            if (search.Text.Trim().Length > 0) ShowSearch(search.Text.Trim());
            else ShowCategory(CurrentCategory);
        };

        content = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
        bar = new ThinScrollBar(this);
        content.Controls.Add(bar);
        content.Layout += delegate { Stack(); };
        Controls.Add(content);
        Controls.Add(sidebar);
        ShowCategory(0);
    }

    private static string PickIconFont()
    {
        foreach (string name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
            using (var font = new Font(name, 10)) if (font.Name == name) return name;
        return null;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, string lParam);

    private readonly ThinScrollBar bar;
    private int scroll, extent;
    internal int ScrollOffset { get { return scroll; } }

    internal void ScrollTo(int value)
    {
        int max = Math.Max(0, extent - content.ClientSize.Height);
        value = Math.Max(0, Math.Min(max, value));
        if (value == scroll) return;
        scroll = value;
        Stack();
    }

    // The wheel scrolls the page wherever the pointer is over it, even above a child control.
    public bool PreFilterMessage(ref Message m)
    {
        const int wheel = 0x020A;
        if (m.Msg != wheel || !Visible || IsDisposed) return false;
        var point = content.PointToClient(Cursor.Position);
        if (!content.ClientRectangle.Contains(point) || Form.ActiveForm != this) return false;
        int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
        ScrollTo(scroll - delta / 120 * 56);
        return true;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Application.AddMessageFilter(this);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Application.RemoveMessageFilter(this);
        base.OnFormClosed(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        try { DwmSetWindowAttribute(Handle, 20, ref dark, 4); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    // Changes made from hotkeys or the tray while the window is open show up here.
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (editingInk) return;
        if (search.Text.Trim().Length > 0) ShowSearch(search.Text.Trim());
        else ShowCategory(CurrentCategory);
    }

    internal void ShowCategory(int index)
    {
        if (index != CurrentCategory) scroll = 0;
        CurrentCategory = index;
        for (int i = 0; i < nav.Count; i++) nav[i].Selected = i == index;
        menu.RaiseSettingsOpening();
        content.SuspendLayout();
        DisposeContent();
        preview = null;
        var blocks = new List<Control>();
        switch (index)
        {
            case 0:
                blocks.Add(Heading("外觀", "字幕的大小、顏色與樣式，調整後立刻套用。"));
                preview = new PreviewBox(overlay) { Height = 176 };
                blocks.Add(preview);
                blocks.Add(SettingsCard(menu.Appearance.Items));
                break;
            case 1:
                blocks.Add(Heading("歌詞", "歌詞從哪裡來、要不要翻譯，以及目前這首歌的調整。"));
                blocks.Add(SettingsCard(menu.Lyrics.Items));
                blocks.Add(SectionTitle("目前這首歌"));
                blocks.Add(CurrentSongCard());
                break;
            case 2:
                blocks.Add(Heading("播放器", "要跟著哪些播放器顯示歌詞。"));
                blocks.Add(SettingsCard(menu.Players.Items));
                break;
            case 3:
                blocks.Add(Heading("浮窗", "浮窗的位置、大小與顯示。也可以在歌詞上按滑鼠中鍵調整。"));
                var window = new Card();
                window.AddRow(new Row("顯示浮窗", "也可以按 Ctrl + Alt + L", new ToggleSwitch(overlay.Visible, on =>
                {
                    if (on != overlay.Visible) overlay.ToggleOverlay();
                    return overlay.Visible;
                })));
                window.AddRow(new Row("移動／調整大小", "拖曳移動、拉邊框縮放，也能切換對齊、行數和翻譯",
                    new FlatButton("開啟調整", false, delegate { overlay.PlaceOverlay(); })));
                blocks.Add(window);
                break;
            case 4:
                blocks.Add(Heading("一般", "啟動與更新。"));
                blocks.Add(SettingsCard(menu.General.Items));
                break;
            case 5:
                blocks.Add(Heading("快捷鍵", "在任何程式裡都能用的按鍵和滑鼠操作。"));
                foreach (string[] section in HelpDialog.Sections)
                {
                    blocks.Add(SectionTitle(section[0]));
                    var keys = new Card();
                    for (int i = 1; i + 1 < section.Length; i += 2) keys.AddRow(new Row(section[i], null, new InfoText(section[i + 1])));
                    blocks.Add(keys);
                }
                break;
            default:
                blocks.Add(Heading("關於與更新", "版本資訊、檢查更新和使用說明。"));
                var about = new Card();
                about.AddRow(new Row("Spotify 歌詞浮窗", "目前版本 v" + OverlayRelease.CurrentVersion,
                    new FlatButton(menu.UpdateAction.Text.StartsWith("立即更新") ? menu.UpdateAction.Text.Trim() : "檢查更新", true,
                        delegate { menu.UpdateAction.PerformClick(); })));
                about.AddRow(new Row("發布頁", "所有版本與更新內容", new FlatButton("開啟 GitHub", false, delegate
                {
                    try { Process.Start(new ProcessStartInfo(OverlayRelease.ReleasePage) { UseShellExecute = true }); }
                    catch (Win32Exception) { }
                })));
                about.AddRow(new Row("使用說明", "快捷鍵表與完整說明", new FlatButton("打開", false, delegate
                {
                    using (var help = new HelpDialog()) help.ShowDialog(this);
                })));
                blocks.Add(about);
                break;
        }
        Place(blocks);
        content.ResumeLayout(true);
    }

    internal void ShowSearch(string query)
    {
        scroll = 0;
        for (int i = 0; i < nav.Count; i++) nav[i].Selected = false;
        content.SuspendLayout();
        DisposeContent();
        preview = null;
        var found = menu.SettingItems.Where(item => item.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
            (Hints.ContainsKey(item.Text) && Hints[item.Text].IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
            item.DropDownItems.Cast<ToolStripItem>().Any(choice => choice.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
            .Where(item => item.HasDropDownItems || item.CheckOnClick || IsToggle(item)).ToList();
        var blocks = new List<Control> { Heading("搜尋結果", found.Count == 0 ? "沒有符合「" + query + "」的設定。" : "符合「" + query + "」的設定。") };
        if (found.Count > 0) blocks.Add(SettingsCard(found));
        Place(blocks);
        content.ResumeLayout(true);
    }

    private void DisposeContent()
    {
        var old = content.Controls.Cast<Control>().Where(c => c != bar).ToList();
        foreach (var control in old) { content.Controls.Remove(control); control.Dispose(); }
    }

    private readonly List<Control> stack = new List<Control>();

    private void Place(List<Control> blocks)
    {
        stack.Clear();
        stack.AddRange(blocks);
        foreach (var block in blocks) content.Controls.Add(block);
        Stack();
    }

    // Blocks are laid out top to bottom in the order they were given.
    private void Stack()
    {
        int width = content.ClientSize.Width - 44;
        int height = 14;
        foreach (var block in stack) if (!block.IsDisposed) height += block.Height + 14;
        extent = height + 8;
        scroll = Math.Max(0, Math.Min(Math.Max(0, extent - content.ClientSize.Height), scroll));
        int y = 14 - scroll;
        foreach (var block in stack)
        {
            if (block.IsDisposed) continue;
            block.Bounds = new Rectangle(20, y, Math.Max(200, width), block.Height);
            y += block.Height + 14;
        }
        bar.Bounds = new Rectangle(content.ClientSize.Width - 12, 6, 8, Math.Max(10, content.ClientSize.Height - 12));
        bar.Visible = extent > content.ClientSize.Height;
        bar.BringToFront();
        bar.Invalidate();
    }

    // A thin dark scrollbar: a rounded thumb that brightens under the pointer.
    internal sealed class ThinScrollBar : Control
    {
        private readonly SettingsWindow owner;
        private bool over, dragging;
        private int grabY, grabScroll;
        internal ThinScrollBar(SettingsWindow owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = Surface;
        }
        private Rectangle Thumb()
        {
            int view = owner.content.ClientSize.Height, total = Math.Max(1, owner.extent);
            int length = Math.Max(36, Height * view / total);
            int range = Math.Max(1, total - view);
            int top = (Height - length) * owner.scroll / range;
            return new Rectangle(1, top, Width - 2, length);
        }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { over = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            var thumb = Thumb();
            if (!thumb.Contains(e.Location))
            {
                int view = owner.content.ClientSize.Height;
                owner.ScrollTo(owner.scroll + (e.Y < thumb.Top ? -view : view));
                return;
            }
            dragging = true;
            grabY = e.Y;
            grabScroll = owner.scroll;
            Capture = true;
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            var thumb = Thumb();
            int room = Math.Max(1, Height - thumb.Height);
            int range = Math.Max(0, owner.extent - owner.content.ClientSize.Height);
            owner.ScrollTo(grabScroll + (e.Y - grabY) * range / room);
        }
        protected override void OnMouseUp(MouseEventArgs e) { dragging = false; Capture = false; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Surface);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var thumb = Thumb();
            Rounded(e.Graphics, new RectangleF(thumb.X + (over || dragging ? 0 : 1.5f), thumb.Y, thumb.Width - (over || dragging ? 0 : 3), thumb.Height),
                3, over || dragging ? Color.FromArgb(130, 130, 140) : Color.FromArgb(88, 88, 96));
        }
    }

    private static bool IsToggle(ToolStripMenuItem item)
    {
        return !item.HasDropDownItems && (item.CheckOnClick || item.Text == "自動檢查更新" || item.Text == "開機自動啟動");
    }

    private bool EditInk(int target)
    {
        editingInk = true;
        try
        {
            CaptionInk initial = target == 0 ? overlay.CustomText : target == 1 ? overlay.Caption.Outline : overlay.Caption.Back;
            using (var dialog = new InkDialog(new[] { "自訂字幕顏色", "描邊色", "背景底色" }[target], initial))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return false;
                overlay.ApplyInk(target, dialog.Value);
                if (preview != null) preview.Invalidate();
                return true;
            }
        }
        finally { editingInk = false; }
    }

    private Control SettingsCard(IEnumerable<ToolStripMenuItem> items)
    {
        var card = new Card();
        foreach (var item in items)
        {
            string hint;
            Hints.TryGetValue(item.Text, out hint);
            if (item.HasDropDownItems)
            {
                var choices = item.DropDownItems.OfType<ToolStripMenuItem>().ToList();
                Func<int> selected = () => choices.FindIndex(c => c.Checked);
                Func<int, int> choose = index =>
                {
                    if (item.Text == "字幕顏色" && index == Overlay.TextColors.Length && !EditInk(0)) return selected();
                    if (!choices[index].Checked) choices[index].PerformClick();
                    if (preview != null) preview.Invalidate();
                    return selected();
                };
                Control control = item.Text == "字幕顏色"
                    ? (Control)new SwatchPicker(Overlay.TextColors, selected(), choose, () => overlay.CustomText)
                    : new Segmented(choices.Select(c => Short(c.Text)).ToArray(), selected(), choose);
                if (item.Text == "字幕描邊" || item.Text == "背景底色")
                {
                    int target = item.Text == "字幕描邊" ? 1 : 2;
                    control = new ButtonPair(control, new InkButton(
                        () => target == 1 ? overlay.Caption.Outline : overlay.Caption.Back, () => EditInk(target)));
                }
                card.AddRow(new Row(item.Text, hint, control));
            }
            else if (IsToggle(item))
            {
                var source = item;
                card.AddRow(new Row(item.Text, hint, new ToggleSwitch(item.Checked, on =>
                {
                    if (on != source.Checked) source.PerformClick();
                    return source.Checked;
                })));
            }
        }
        return card;
    }

    // Catalog names without "音樂" keep long choice lists on one line.
    private static string Short(string text)
    {
        return text.EndsWith("音樂") && text.Length > 3 ? text.Substring(0, text.Length - 2).Trim() : text;
    }

    private Control CurrentSongCard()
    {
        var card = new Card();
        string title = lyrics.HasTrack ? lyrics.Title + " · " + lyrics.Artist : "目前沒有播放";
        string detail = lyrics.HasTrack ? lyrics.Status + (lyrics.HasLyrics ? " · " + lyrics.Lines.Count(l => l.Text.Length > 0) +
            " 句，" + lyrics.Lines.Count(l => l.Words != null) + " 句逐字，" + lyrics.Lines.Count(l => l.Chinese != null) + " 句譯文" : "") : "播放歌曲後可以調整這首歌";
        card.AddRow(new Row(title, detail, new FlatButton("換一個歌詞版本", false, delegate { overlay.NextLyricVersion(); ShowCategory(1); })));
        card.AddRow(new Row("歌詞時間", "Ctrl + Alt + [ ／ ] 也可以調整", new OffsetControl(lyrics, overlay)));
        card.AddRow(new Row("找不到或抓錯歌詞", "用曲庫的寫法重新搜尋，或匯入自己的 LRC", new ButtonPair(
            new FlatButton("手動搜尋", false, delegate { overlay.SearchLyrics(); ShowCategory(1); }),
            new FlatButton("匯入 LRC", false, delegate { overlay.ImportLyrics(); ShowCategory(1); }))));
        return card;
    }

    private static Control Heading(string title, string subtitle)
    {
        var panel = new Panel { Height = 64, BackColor = Surface };
        var head = new Label { Text = title, ForeColor = Ink, Font = new Font(FontName, 15, FontStyle.Bold), AutoSize = false };
        var sub = new Label { Text = subtitle, ForeColor = Muted, Font = new Font(FontName, 9.5f), AutoSize = false };
        panel.Controls.Add(head);
        panel.Controls.Add(sub);
        panel.Layout += delegate
        {
            head.Bounds = new Rectangle(2, 0, panel.Width, 36);
            sub.Bounds = new Rectangle(2, 38, panel.Width, 24);
        };
        return panel;
    }

    private static Control SectionTitle(string title)
    {
        return new Label { Text = title, Height = 26, ForeColor = Muted, Font = new Font(FontName, 10, FontStyle.Bold), TextAlign = ContentAlignment.BottomLeft };
    }

    private static Control Wrap(Control inner)
    {
        var card = new RoundPanel { Fill = Color.FromArgb(32, 52, 74), Height = inner.Height, Padding = new Padding(1) };
        inner.Dock = DockStyle.Fill;
        card.Controls.Add(inner);
        return card;
    }

    internal static GraphicsPath RoundPath(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void Rounded(Graphics g, RectangleF r, float radius, Color color)
    {
        using (var path = RoundPath(r, radius))
        using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
    }

    // ---------------- building blocks ----------------

    internal class RoundPanel : Panel
    {
        internal Color Fill = CardColor;
        internal Color Border = Color.Empty;
        internal float Radius = 12;
        internal RoundPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Surface;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(e.Graphics, new RectangleF(0, 0, Width - 1, Height - 1), Radius, Fill);
            if (Border != Color.Empty)
                using (var path = RoundPath(new RectangleF(0.5f, 0.5f, Width - 2, Height - 2), Radius))
                using (var pen = new Pen(Border)) e.Graphics.DrawPath(pen, path);
        }
    }

    internal sealed class Card : RoundPanel
    {
        private readonly List<Row> rows = new List<Row>();
        internal IList<Row> Rows { get { return rows; } }
        internal Card() { Padding = new Padding(4, 3, 4, 3); Border = Color.FromArgb(50, 50, 56); }
        internal void AddRow(Row row)
        {
            rows.Add(row);
            Controls.Add(row);
            row.Last = true;
            if (rows.Count > 1) rows[rows.Count - 2].Last = false;
            Height = Padding.Vertical + rows.Sum(r => r.Height);
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int y = Padding.Top;
            foreach (var row in rows)
            {
                row.Bounds = new Rectangle(Padding.Left, y, Width - Padding.Horizontal, row.Height);
                y += row.Height;
            }
        }
    }

    internal sealed class Row : Panel
    {
        internal readonly string Title;
        internal readonly Control Control;
        private readonly string hint;
        internal bool Last;
        internal Row(string title, string hint, Control control)
        {
            Title = title;
            this.hint = hint;
            Control = control;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = CardColor;
            Height = control is SwatchPicker ? 76 : hint == null ? 52 : 64;
            Controls.Add(control);
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var size = Control.PreferredSize;
            Control.Size = new Size(Math.Min(size.Width, Math.Max(80, Width - (Control is SwatchPicker ? 155 : 220))), size.Height);
            Control.Location = new Point(Width - Control.Width - 16, (Height - Control.Height) / 2);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int room = Math.Max(60, Control.Left - 32);
            using (var title = new Font(FontName, 10.5f, FontStyle.Bold))
                TextRenderer.DrawText(g, Title, title, new Rectangle(16, hint == null ? 0 : 10, room, hint == null ? Height : 24), Ink,
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | (hint == null ? TextFormatFlags.VerticalCenter : 0) | TextFormatFlags.NoPrefix);
            if (hint != null)
                using (var small = new Font(FontName, 9))
                    TextRenderer.DrawText(g, hint, small, new Rectangle(16, 34, room, 20), Muted,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (!Last) using (var pen = new Pen(Rule)) g.DrawLine(pen, 16, Height - 1, Width - 16, Height - 1);
        }
    }

    internal abstract class Painted : Control
    {
        protected Painted()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = CardColor;
            Font = new Font(FontName, 9.5f);
            Cursor = Cursors.Hand;
        }
        protected static int TextWidth(string text, Font font) { return TextRenderer.MeasureText(text, font).Width; }
    }

    internal sealed class Segmented : Painted
    {
        internal readonly string[] Options;
        internal int Selected { get; private set; }
        private readonly Func<int, int> choose;
        private int hover = -1;
        internal Segmented(string[] options, int selected, Func<int, int> choose)
        {
            Options = options;
            Selected = selected;
            this.choose = choose;
        }
        private int[] Widths() { return Options.Select(o => TextWidth(o, Font) + 22).ToArray(); }
        public override Size GetPreferredSize(Size proposed) { return new Size(Widths().Sum() + 6, 32); }
        private int At(Point p)
        {
            int x = 3;
            var widths = Widths();
            for (int i = 0; i < widths.Length; i++) { if (p.X >= x && p.X < x + widths[i]) return i; x += widths[i]; }
            return -1;
        }
        internal void Choose(int index)
        {
            if (index < 0 || index >= Options.Length) return;
            Selected = choose(index);
            Invalidate();
        }
        protected override void OnMouseMove(MouseEventArgs e) { int h = At(e.Location); if (h != hover) { hover = h; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }
        protected override void OnMouseClick(MouseEventArgs e) { Choose(At(e.Location)); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(0, 0, Width - 1, Height - 1), 8, Color.FromArgb(26, 26, 29));
            var widths = Widths();
            int x = 3;
            for (int i = 0; i < Options.Length; i++)
            {
                var box = new Rectangle(x, 3, widths[i], Height - 6);
                if (i == Selected) Rounded(g, box, 6, Chosen);
                else if (i == hover) Rounded(g, box, 6, Raised);
                TextRenderer.DrawText(g, Options[i], Font, box, i == Selected ? Green : Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                x += widths[i];
            }
        }
    }

    private sealed class InkButton : Painted
    {
        private readonly Func<CaptionInk> ink;
        private readonly Action edit;
        internal InkButton(Func<CaptionInk> ink, Action edit)
        {
            this.ink = ink;
            this.edit = edit;
            AccessibleName = "自訂色彩";
        }
        public override Size GetPreferredSize(Size proposed) { return new Size(88, 32); }
        protected override void OnMouseClick(MouseEventArgs e) { edit(); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(0, 0, Width - 1, Height - 1), 7, Raised);
            PaintInk(g, new Rectangle(8, 7, 18, 18), ink());
            TextRenderer.DrawText(g, "自訂", Font, new Point(32, 6), Ink);
        }
    }

    private static void PaintInk(Graphics g, Rectangle box, CaptionInk ink)
    {
        using (var brush = new LinearGradientBrush(box, CaptionInk.ColorOf(ink.Left), CaptionInk.ColorOf(ink.Right), 0f))
            g.FillEllipse(brush, box);
        using (var pen = new Pen(Muted)) g.DrawEllipse(pen, box);
    }

    internal sealed class SwatchPicker : Painted
    {
        private readonly int[] colors;
        internal int Selected { get; private set; }
        private readonly Func<int, int> choose;
        private readonly Func<CaptionInk> custom;
        private readonly ToolTip tip = new ToolTip();
        private int hover = -1;
        internal SwatchPicker(int[] colors, int selected, Func<int, int> choose, Func<CaptionInk> custom)
        {
            this.colors = colors;
            Selected = selected;
            this.choose = choose;
            this.custom = custom;
        }
        protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }
        public override Size GetPreferredSize(Size proposed) { return new Size(258, 60); }
        internal void Choose(int index)
        {
            if (index < 0 || index > colors.Length) return;
            Selected = choose(index);
            Invalidate();
        }
        private int At(Point point)
        {
            return point.X >= 160 ? colors.Length : point.X / 32 + point.Y / 30 * 5;
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            int i = At(e.Location);
            if (i == hover || i < 0 || i > colors.Length) return;
            hover = i;
            tip.SetToolTip(this, Overlay.TextColorNames[i] + (i < colors.Length ? " " + CaptionInk.Hex(colors[i]) : ""));
        }
        protected override void OnMouseClick(MouseEventArgs e) { Choose(At(e.Location)); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < colors.Length; i++)
            {
                int x = i % 5 * 32, y = i / 5 * 30;
                if (i == Selected) using (var pen = new Pen(Green, 2)) g.DrawEllipse(pen, x + 3, y + 2, 25, 25);
                PaintInk(g, new Rectangle(x + 6, y + 5, 19, 19), new CaptionInk(colors[i]));
            }
            bool active = Selected == colors.Length;
            Rounded(g, new RectangleF(164, 14, 90, 32), 7, active ? Chosen : Raised);
            PaintInk(g, new Rectangle(172, 21, 18, 18), custom());
            TextRenderer.DrawText(g, "自訂", Font, new Point(196, 20), active ? Green : Ink);
        }
    }

    internal sealed class ToggleSwitch : Painted
    {
        internal bool On { get; private set; }
        private readonly Func<bool, bool> change;
        internal ToggleSwitch(bool on, Func<bool, bool> change) { On = on; this.change = change; }
        public override Size GetPreferredSize(Size proposed) { return new Size(46, 26); }
        internal void Flip() { On = change(!On); Invalidate(); }
        protected override void OnMouseClick(MouseEventArgs e) { Flip(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(1, 1, Width - 3, Height - 3), (Height - 3) / 2f, On ? Green : Color.FromArgb(70, 70, 78));
            float knob = Height - 9;
            using (var brush = new SolidBrush(On ? Color.Black : Ink))
                g.FillEllipse(brush, On ? Width - knob - 5 : 4, 4, knob, knob);
        }
    }

    internal sealed class FlatButton : Painted
    {
        private readonly bool primary;
        private readonly Action act;
        private bool over;
        internal FlatButton(string text, bool primary, Action act) { Text = text; this.primary = primary; this.act = act; }
        public override Size GetPreferredSize(Size proposed) { return new Size(TextWidth(Text, Font) + 32, 32); }
        internal void Press() { act(); }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { over = false; Invalidate(); }
        protected override void OnMouseClick(MouseEventArgs e) { Press(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(0, 0, Width - 1, Height - 1), 8,
                primary ? (over ? Color.FromArgb(70, 230, 130) : Green) : (over ? Color.FromArgb(66, 66, 74) : Raised));
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, primary ? Color.Black : Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class ButtonPair : Panel
    {
        internal readonly Control First, Second;
        internal ButtonPair(Control first, Control second)
        {
            First = first; Second = second;
            BackColor = CardColor;
            Controls.Add(first); Controls.Add(second);
        }
        public override Size GetPreferredSize(Size proposed)
        {
            return new Size(First.PreferredSize.Width + Second.PreferredSize.Width + 8, 32);
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            First.Bounds = new Rectangle(0, 0, First.PreferredSize.Width, 32);
            Second.Bounds = new Rectangle(First.Width + 8, 0, Second.PreferredSize.Width, 32);
        }
    }

    internal sealed class InfoText : Painted
    {
        internal InfoText(string text) { Text = text; Cursor = Cursors.Default; }
        public override Size GetPreferredSize(Size proposed) { return new Size(TextWidth(Text, Font) + 4, 24); }
        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Muted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    // −  提早 0.5 秒  +  重設
    internal sealed class OffsetControl : Panel
    {
        private readonly SyncedLyrics lyrics;
        private readonly Label value;
        internal OffsetControl(SyncedLyrics lyrics, Overlay overlay)
        {
            this.lyrics = lyrics;
            BackColor = CardColor;
            var minus = new FlatButton("−", false, delegate { overlay.ShiftLyrics(-SyncedLyrics.OffsetStep); Refresh(); });
            var plus = new FlatButton("+", false, delegate { overlay.ShiftLyrics(SyncedLyrics.OffsetStep); Refresh(); });
            var reset = new FlatButton("重設", false, delegate { overlay.ShiftLyrics(0); Refresh(); });
            value = new Label { ForeColor = Green, Font = new Font(FontName, 10, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter };
            Controls.AddRange(new Control[] { minus, value, plus, reset });
            minus.Bounds = new Rectangle(0, 0, 34, 32);
            value.Bounds = new Rectangle(38, 0, 120, 32);
            plus.Bounds = new Rectangle(162, 0, 34, 32);
            reset.Bounds = new Rectangle(204, 0, 60, 32);
            Refresh();
        }
        public override Size GetPreferredSize(Size proposed) { return new Size(264, 32); }
        public override void Refresh()
        {
            double offset = lyrics.Offset;
            value.Text = Math.Abs(offset) < 0.05 ? "原本的時間" :
                (offset > 0 ? "提早 " : "延後 ") + Math.Abs(offset).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 秒";
            value.ForeColor = Math.Abs(offset) < 0.05 ? Muted : Green;
            base.Refresh();
        }
    }

    internal sealed class NavItem : Painted
    {
        private readonly string glyph;
        private bool selected, over;
        internal bool Selected { get { return selected; } set { selected = value; Invalidate(); } }
        internal NavItem(string glyph, string text) { this.glyph = glyph; Text = text; BackColor = Side; Font = new Font(FontName, 10.5f); }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { over = false; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Side);
            var box = new RectangleF(0, 3, Width - 1, Height - 6);
            if (selected) { Rounded(g, box, 8, Raised); Rounded(g, new RectangleF(0, Height / 2f - 9, 3, 18), 1.5f, Green); }
            else if (over) Rounded(g, box, 8, Color.FromArgb(40, 40, 45));
            if (IconFont != null)
                using (var icon = new Font(IconFont, 11))
                    TextRenderer.DrawText(g, glyph, icon, new Rectangle(12, 0, 24, Height), selected ? Green : Muted,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            using (var font = new Font(FontName, 10.5f, selected ? FontStyle.Bold : FontStyle.Regular))
                TextRenderer.DrawText(g, Text, font, new Rectangle(IconFont != null ? 42 : 14, 0, Width - 46, Height),
                    selected ? Ink : Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    // Live preview of the lyrics with the current size, colour, shadow and opacity.
    internal sealed class PreviewBox : Control
    {
        private readonly Overlay overlay;
        internal PreviewBox(Overlay overlay)
        {
            this.overlay = overlay;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Color.FromArgb(32, 52, 74);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Surface);
            if (Width < 20 || Height < 20) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = RoundPath(new RectangleF(0, 0, Width - 1, Height - 1), 12))
            {
                using (var image = overlay.PreviewImage(new Size(Width, Height), BackColor))
                using (var brush = new TextureBrush(image)) g.FillPath(brush, shape);
                using (var pen = new Pen(Color.FromArgb(52, 74, 98))) g.DrawPath(pen, shape);
            }
            using (var font = new Font(FontName, 8.5f))
                TextRenderer.DrawText(g, "預覽", font, new Point(14, 10), Color.FromArgb(150, 170, 190));
        }
    }
}
