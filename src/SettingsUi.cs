using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// A dark settings window built from the same setting items the program already
// keeps (TrayMenu.SettingsModel), so behaviour such as the online-translation
// confirmation stays in one place and the window always matches the settings.
internal sealed class SettingsWindow : Form, IMessageFilter
{
    internal static readonly Color Surface = Color.FromArgb(24, 24, 26);
    internal static readonly Color Side = Color.FromArgb(16, 16, 18);
    // Native edit text needs an opaque strip, so this colour is not a glass material.
    internal static readonly Color Field = Color.FromArgb(22, 22, 25);
    internal static readonly Color CardColor = Color.FromArgb(42, 42, 46);
    internal static readonly Color Rule = Color.FromArgb(58, 58, 64);
    internal static readonly Color Ink = Color.FromArgb(240, 240, 242);
    internal static readonly Color Muted = Color.FromArgb(190, 190, 198);
    private static readonly Color NavigationInk = Color.FromArgb(211, 211, 218);
    internal static Color Accent { get { return UiTheme.Accent; } }
    internal static Color Chosen { get { return UiTheme.Tint(Raised, 16); } }
    internal static readonly Color Raised = Color.FromArgb(52, 52, 58);
    internal const string FontName = "Microsoft JhengHei UI";
    internal static readonly string IconFont = PickIconFont();

    internal static readonly string[] Categories = { "外觀", "歌詞", "播放器", "浮窗", "一般", "快捷鍵", "關於與更新" };
    private static readonly string[] Glyphs = { "", "", "", "", "", "", "" };
    private static readonly Dictionary<string, string> Hints = new Dictionary<string, string>
    {
        { "陰影", "純黑字不加陰影，保留其他字色的設定" },
        { "字幕顏色", "自訂單色、漸層或 HEX 色號" },
        { "字幕描邊", "沿字形加外框，預設超淺灰" },
        { "背景底色", "只包覆目前演唱的原文" },
        { "底色形狀", "可選直角、圓角或隨換句起伏的水波" },
        { "歌詞透明度", "調整歌詞、譯文、描邊和陰影" },
        { "底色透明度", "只調整目前歌詞下方的底色" },
        { "歌詞行數", "目前唱的這句永遠在中間" },
        { "KTV 逐字高亮", "「含估算」讓沒有逐字時間的句子也會動" },
        { "歌詞來源", "自動模式依順序及譯文完整度選用" },
        { "智慧多語顯示", "依上方開關顯示日韓拼音，隱藏中文句及重複譯文" },
        { "依品質選版", "自動來源使用預設順序時，從已取得的版本中評分選用" },
        { "日韓羅馬拼音", "在日文、韓文原文下方顯示讀音，可搭配繁中翻譯" },
        { "繁中翻譯", "「僅現成譯文」不會把歌詞送去翻譯" },
        { "跟隨播放器", "鎖定目前 App 到程式結束" },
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
    private const int OuterRadius = 12, Inset = 16, Gap = 12;
    private static readonly int InnerRadius = Math.Max(0, OuterRadius - Inset);
    private bool editingInk;
    internal bool GlassActive { get; private set; }
    private bool applyingGlass, blurFailed;
    private SettingsBlur blur;
    private Row blurRow;

    private void RefreshBlurChoice()
    {
        if (blurRow == null || blurRow.IsDisposed) return;
        blurRow.Control.Enabled = BlurActive;
        blurRow.SetHint(BlurActive ? "調整設定視窗後方的模糊程度" : "目前環境無法調整模糊度");
    }
    internal bool BlurActive { get { return blur != null; } }

    private void ReleaseBlur()
    {
        if (blur == null) return;
        var surface = blur;
        blur = null;
        surface.Dispose();
        if (IsHandleCreated) SettingsBlur.Transparent(Handle, false);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        ReleaseBlur();
        base.OnHandleDestroyed(e);
    }

    private void PositionBlur()
    {
        if (blur == null) return;
        try { blur.Follow(this); }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            blurFailed = true;
            ReleaseBlur();
            GlassActive = SettingsGlass.Apply(Handle, true);
            RefreshBlurChoice();
            SyncCaption();
            Invalidate(true);
        }
    }

    private readonly GlassTitle titleBar = new GlassTitle();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
        int x, int y, int width, int height, int flags);

    // Keep the system resize frame and delegate caption dragging to Windows.
    internal sealed class GlassTitle : Control
    {
        internal GlassTitle()
        {
            Visible = false;
            Dock = DockStyle.Top;
            Height = 36;
            BackColor = Surface;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        }

        internal int TopResizeHeight;
        private int ButtonWidth { get { return Height * 4 / 3; } }
        private int Hit(Point p)
        {
            if (!ClientRectangle.Contains(p)) return -1;
            int button = (Width - 1 - p.X) / Math.Max(1, ButtonWidth);
            return button < 3 ? button : -1;
        }
        internal int CaptionHit(IntPtr coordinates)
        {
            // WM_NCHITTEST uses signed screen coordinates, including on secondary displays.
            var point = PointToClient(new Point(unchecked((int)coordinates.ToInt64())));
            if (!ClientRectangle.Contains(point)) return 0;
            if (point.Y < TopResizeHeight)
            {
                if (point.X < TopResizeHeight) return 13; // HTTOPLEFT
                if (point.X >= Width - TopResizeHeight) return 14; // HTTOPRIGHT
                return 12; // HTTOP
            }
            return Hit(point) < 0 ? 2 : 1; // HTCAPTION or HTCLIENT
        }
        private int hover = -1;
        protected override void OnMouseMove(MouseEventArgs e)
        {
            int hit = Hit(e.Location);
            if (hover != hit) { hover = hit; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84 && CaptionHit(m.LParam) > 1)
            {
                m.Result = new IntPtr(-1); // let the form handle dragging and resizing
                return;
            }
            base.WndProc(ref m);
        }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) InvokeAt(e.Location);
        }
        internal void InvokeAt(Point location)
        {
            var form = FindForm();
            switch (Hit(location))
            {
                case 0: form.Close(); break;
                case 1: form.WindowState = form.WindowState == FormWindowState.Maximized ?
                    FormWindowState.Normal : FormWindowState.Maximized; break;
                case 2: form.WindowState = FormWindowState.Minimized; break;
            }
        }
        [DllImport("uxtheme.dll")] private static extern int BufferedPaintInit();
        [DllImport("uxtheme.dll")] private static extern int BufferedPaintUnInit();
        [DllImport("uxtheme.dll")] private static extern IntPtr BeginBufferedPaint(IntPtr dc,
            ref Native.Rect bounds, int format, IntPtr options, out IntPtr bufferDC);
        [DllImport("uxtheme.dll")] private static extern int GetBufferedPaintBits(IntPtr buffer, out IntPtr bits, out int stride);
        [DllImport("uxtheme.dll")] private static extern int EndBufferedPaint(IntPtr buffer, bool update);

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e)
        {
            // Paint premultiplied pixels directly into a top-down DIB. Never
            // flatten a transparent caption onto a black WinForms back buffer.
            if (Width < 1 || Height < 1) return;
            if (BufferedPaintInit() >= 0)
            {
                try { if (PaintAlpha(e.Graphics)) return; }
                finally { BufferedPaintUnInit(); }
            }
            e.Graphics.Clear(Surface);
            DrawCaption(e.Graphics);
        }

        private bool PaintAlpha(Graphics output)
        {
            var bounds = new Native.Rect { Right = Width, Bottom = Height };
            float dpi = output.DpiX;
            IntPtr dc = output.GetHdc();
            try
            {
                IntPtr temp, bits;
                int stride;
                IntPtr buffer = BeginBufferedPaint(dc, ref bounds, 2, IntPtr.Zero, out temp);
                if (buffer == IntPtr.Zero) return false;
                bool drawn = false;
                int status;
                try
                {
                    if (GetBufferedPaintBits(buffer, out bits, out stride) < 0 || bits == IntPtr.Zero || stride < Width) return false;
                    using (var image = new Bitmap(Width, Height, stride * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits))
                    {
                        image.SetResolution(dpi, dpi);
                        using (var g = Graphics.FromImage(image))
                        {
                            g.Clear(Color.Transparent);
                            DrawCaption(g);
                        }
                    }
                    drawn = true;
                }
                finally { status = EndBufferedPaint(buffer, drawn); }
                return status >= 0;
            }
            finally { output.ReleaseHdc(dc); }
        }

        private void DrawCaption(Graphics g)
        {
            var form = FindForm();
            int inset = Height / 4;
            if (form.Icon != null) g.DrawIcon(form.Icon, new Rectangle(inset, inset, Height / 2, Height / 2));
            SettingsGlass.DrawInk(g, form.Text, Font, new Rectangle(Height, 0, Width - Height - 3 * ButtonWidth, Height),
                Ink, TextFormatFlags.VerticalCenter);
            if (hover >= 0)
                using (var b = new SolidBrush(hover == 0 ? Color.Firebrick : Raised))
                    g.FillRectangle(b, Width - (hover + 1) * ButtonWidth, 0, ButtonWidth, Height);
            int x = Width - ButtonWidth / 2, y = Height / 2, d = Math.Max(4, Height / 7);
            using (var pen = new Pen(Ink, Math.Max(1f, Height / 36f)))
            {
                g.DrawLine(pen, x - d, y - d, x + d, y + d);
                g.DrawLine(pen, x - d, y + d, x + d, y - d);
                x -= ButtonWidth;
                if (form.WindowState == FormWindowState.Maximized)
                {
                    g.DrawRectangle(pen, x - d, y - d + 3, d * 2 - 3, d * 2 - 3);
                    g.DrawLines(pen, new[] { new Point(x-d+3,y-d+3), new Point(x-d+3,y-d),
                        new Point(x+d,y-d), new Point(x+d,y+d-3), new Point(x+d-3,y+d-3) });
                }
                else g.DrawRectangle(pen, x - d, y - d, d * 2, d * 2);
                x -= ButtonWidth;
                g.DrawLine(pen, x - d, y, x + d, y);
            }
        }
    }


    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int ReadStyle(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int WriteStyle(IntPtr hwnd, int index, int style);

    internal bool HasSystemCaption { get { return (ReadStyle(Handle, -16) & 0xc00000) == 0xc00000; } }

    private void SyncFrameColor()
    {
        // DWMWA_BORDER_COLOR uses COLORREF. Return native captions to the
        // system default when glass is unavailable (including high contrast).
        int color = GlassActive ? ColorTranslator.ToWin32(Raised) : -1;
        try { DwmSetWindowAttribute(Handle, 34, ref color, sizeof(int)); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private void SyncCaption()
    {
        const int style = -16, caption = 0xc00000; // WS_CAPTION, retain WS_THICKFRAME
        int current = ReadStyle(Handle, style);
        int desired = GlassActive ? current & ~caption : current | caption;
        if (desired != current)
        {
            WriteStyle(Handle, style, desired);
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x37);
        }
        titleBar.Visible = !HasSystemCaption;
        SyncFrameColor();
    }

    private void UpdateGlass(bool force = false)
    {
        if (applyingGlass || !IsHandleCreated || IsDisposed || Disposing) return;
        applyingGlass = true;
        try
        {
            bool enable = SettingsGlass.Available();
            if (!force && enable == GlassActive) return;
            if (!enable || !SettingsBlur.EffectsEnabled()) ReleaseBlur();
            else if (!blurFailed)
            {
                if (blur == null)
                {
                    if (GlassActive) SettingsGlass.Apply(Handle, false);
                    blur = SettingsBlur.TryCreate(this);
                }
                else
                {
                    try { blur.RefreshTheme(); }
                    catch (Exception ex) { Debug.WriteLine(ex); ReleaseBlur(); }
                }
                blurFailed = blur == null;
            }
            bool ok = blur != null || SettingsGlass.Apply(Handle, enable);
            GlassActive = enable && ok;
            SyncCaption();
            PositionBlur();
            RefreshBlurChoice();
            Invalidate(true);
        }
        finally { applyingGlass = false; }
    }

    private void RefreshPreview()
    {
        if (preview != null && !preview.IsDisposed) preview.Invalidate();
    }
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

        var sidebar = new GlassPanel { Dock = DockStyle.Left, Width = 216, BackColor = Surface };
        var sideCard = new RoundPanel { Fill = Side };
        sidebar.Controls.Add(sideCard);
        var searchBox = new RoundPanel { Fill = Field, BackColor = Field, Radius = InnerRadius };
        search = new SearchField
        {
            BorderStyle = BorderStyle.None, BackColor = Field,
            ForeColor = Ink, Font = new Font(FontName, 10), Text = "",
        };
        var lens = new GlassLabel
        {
            Text = IconFont != null ? "\uE721" : "", Font = new Font(IconFont ?? FontName, 9.5f), ForeColor = Muted,
            BackColor = Field, TextAlign = ContentAlignment.MiddleCenter,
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

        content = new GlassPanel { Dock = DockStyle.Fill, BackColor = Surface };
        bar = new ThinScrollBar(this);
        content.Controls.Add(bar);
        content.Layout += delegate { Stack(); };
        Controls.Add(content);
        Controls.Add(sidebar);
        Controls.Add(titleBar);
        ShowCategory(0);
    }

    private static string PickIconFont()
    {
        foreach (string name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
            using (var font = new Font(name, 10)) if (font.Name == name) return name;
        return null;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    internal sealed class SearchField : TextBox
    {
        internal static readonly Color Cue = Color.FromArgb(220, 222, 228);
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (!IsHandleCreated || IsDisposed) return;
            if (m.Msg == 0x000F && (TextLength == 0 || (!Focused && TextLength <= 64 &&
                TextRenderer.MeasureText(Text, Font).Width <= ClientSize.Width))) DrawRestingText();
            // The edit control also draws outside WM_PAINT: typing, IME composition,
            // selection and caret blinking all leave GDI pixels with zero alpha.
            var owner = FindForm() as SettingsWindow;
            if (owner != null && owner.GlassActive) SettingsGlass.MakeOpaque(this);
        }
        private void DrawRestingText()
        {
            using (var g = Graphics.FromHwnd(Handle))
            using (var args = new PaintEventArgs(g, ClientRectangle))
                SettingsGlass.Paint(this, args, delegate(PaintEventArgs paint)
                {
                    paint.Graphics.Clear(SettingsGlass.Fill(paint.Graphics, BackColor));
                    SettingsGlass.DrawInk(paint.Graphics, TextLength == 0 ? "搜尋設定" : Text, Font,
                        ClientRectangle, TextLength == 0 ? Cue : ForeColor, TextFormatFlags.VerticalCenter);
                });
        }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    }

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
        UpdateGlass();
        Application.AddMessageFilter(this);
        lyrics.Changed += RefreshPreview;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        PositionBlur();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Application.RemoveMessageFilter(this);
        lyrics.Changed -= RefreshPreview;
        base.OnFormClosed(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        GlassActive = false;
        blurFailed = false;
        int dark = 1;
        try { DwmSetWindowAttribute(Handle, 20, ref dark, 4); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x86 && GlassActive && !HasSystemCaption) // WM_NCACTIVATE
        {
            // Keep the active non-client palette on older Windows without
            // changing actual activation, focus or native resize hit testing.
            m.WParam = new IntPtr(1);
            m.LParam = new IntPtr(-1); // do not paint the native sizing strip over GlassTitle
            base.WndProc(ref m);
            SyncFrameColor();
            titleBar.Invalidate();
            return;
        }
        if (m.Msg == 0x83 && GlassActive && !HasSystemCaption) // WM_NCCALCSIZE
        {
            // Both RECT and NCCALCSIZE_PARAMS start with the proposed window RECT.
            // Keep Windows' other three edges and its maximized work-area inset.
            int top = Marshal.ReadInt32(m.LParam, sizeof(int));
            base.WndProc(ref m);
            titleBar.TopResizeHeight = 0;
            const int minimized = 0x20000000, maximized = 0x01000000;
            if ((ReadStyle(m.HWnd, -16) & (minimized | maximized)) == 0)
            {
                int inset = Marshal.ReadInt32(m.LParam, sizeof(int)) - top;
                if (inset > 0)
                {
                    titleBar.TopResizeHeight = inset;
                    Marshal.WriteInt32(m.LParam, sizeof(int), top);
                    m.Result = IntPtr.Zero;
                }
            }
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == 0x84 && titleBar != null && titleBar.IsHandleCreated && titleBar.Visible)
        {
            int hit = titleBar.CaptionHit(m.LParam);
            if (hit != 0) m.Result = new IntPtr(hit);
        }
        // WM_WINDOWPOSCHANGED and WM_ACTIVATE keep the surface immediately below this form.
        if (m.Msg == 0x47 || m.Msg == 0x06)
        {
            PositionBlur();
            if (GlassActive && titleBar != null && titleBar.IsHandleCreated) titleBar.Invalidate();
        }
        // Composition, system preferences or terminal session changed.
        if (overlay != null && (m.Msg == 0x031E || m.Msg == 0x001A || m.Msg == 0x02B1))
        {
            blurFailed = false;
            UpdateGlass(true);
        }
    }

    // Changes made from hotkeys or the tray while the window is open show up here.
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        UpdateGlass();
        if (editingInk) return;
        if (search.Text.Trim().Length > 0) ShowSearch(search.Text.Trim());
        else ShowCategory(CurrentCategory);
    }

    internal void RefreshLock()
    {
        if (search.Text.Trim().Length > 0) ShowSearch(search.Text.Trim());
        else if (CurrentCategory == 3 || CurrentCategory == 5) ShowCategory(CurrentCategory);
    }

    private void ConfigureShortcut(int action)
    {
        using (var editor = new ShortcutDialog(overlay, action))
            if (editor.ShowDialog(this) == DialogResult.OK) RefreshLock();
    }

    private Card ShortcutCard()
    {
        var card = new Card();
        for (int i = 1; i <= ShortcutMap.Game; i++)
        {
            int action = i;
            var button = new FlatButton(overlay.Shortcuts.Describe(action), false, delegate { ConfigureShortcut(action); });
            button.AccessibleName = "修改" + ShortcutMap.Titles[action];
            card.AddRow(new Row(ShortcutMap.Titles[action], action == ShortcutMap.Edit ? "全螢幕時放行滑鼠按鍵" : null, button));
        }
        return card;
    }

    private static readonly string[] CardTitles = { "目前播放小卡", "小卡跟隨歌詞顯示", "小卡跟隨遊戲模式", "漸層背景", "小卡背景透明度", "小卡大小" };

    private Card PlayingCardSettings(string query = "")
    {
        var card = new Card();
        if (CardTitles[0].Contains(query)) card.AddRow(new Row(CardTitles[0], "按中鍵切換位置調整，左鍵拖曳移動。按愛心可授權查詢或切換收藏",
            new ToggleSwitch(overlay.CardEnabled, overlay.SetCardEnabled)));
        if (CardTitles[1].Contains(query)) card.AddRow(new Row(CardTitles[1], "外部暫停、停止或隱藏歌詞時淡出。按小卡暫停時仍可直接恢復",
            new ToggleSwitch(overlay.CardFollowsLyrics, overlay.SetCardFollowsLyrics)));
        if (CardTitles[2].Contains(query)) card.AddRow(new Row(CardTitles[2], "遊戲模式中小卡保持顯示，滑鼠可穿透小卡操作遊戲",
            new ToggleSwitch(overlay.CardFollowsGame, overlay.SetCardFollowsGame)));
        if (CardTitles[3].Contains(query)) card.AddRow(new Row(CardTitles[3], "關閉時使用專輯封面取色的純色玻璃背景",
            new ToggleSwitch(overlay.CardGradient, overlay.SetCardGradient)));
        if (CardTitles[4].Contains(query)) card.AddRow(new Row(CardTitles[4], "0% 至 35%，只調整背景，預設 21%", new CardScaleSlider(overlay, true)));
        if (CardTitles[5].Contains(query)) card.AddRow(new Row(CardTitles[5], "70% 至 150%，預設 100%", new CardScaleSlider(overlay)));
        return card;
    }

    private void ManageGame(string name, bool remove)
    {
        if (overlay.ManageProfile(this, name, remove) && !IsDisposed) RefreshLock();
    }

    private Card GameSettings()
    {
        var card = new Card();
        card.AddRow(new Row("遊戲模式", "暫停滑鼠編輯，鍵盤和托盤仍可調整位置",
            new ToggleSwitch(overlay.Shortcuts.ManualGameMode, on =>
            {
                if (on != overlay.Shortcuts.ManualGameMode) overlay.ToggleGameMode();
                return overlay.Shortcuts.ManualGameMode;
            })));
        var auto = new ToggleSwitch(overlay.Shortcuts.DetectGames, on => overlay.SetDetection(true, on));
        var custom = new ToggleSwitch(overlay.Shortcuts.AutoGameMode, on => overlay.SetDetection(false, on));
        auto.Changed += delegate { custom.Sync(overlay.Shortcuts.AutoGameMode); };
        custom.Changed += delegate { auto.Sync(overlay.Shortcuts.DetectGames); };
        card.AddRow(new Row("自動遊戲模式", "僅辨識可核對 Xbox 遊戲資訊的 Windows 套件。其他遊戲請使用自訂模式", auto));
        card.AddRow(new Row("自訂指定遊戲", "只在下方清單的遊戲位於前景時啟用。與自動模式互斥，可同時關閉", custom));
        var names = overlay.ProfileNames;
        card.AddRow(new Row("遊戲專屬設定", names.Length == 0 ? "尚未新增遊戲，選擇遊戲執行檔即可建立設定" :
            "已儲存 " + names.Length + " 個遊戲，切到遊戲時自動套用", new FlatButton("新增遊戲", false, () => ManageGame(null, false))));
        foreach (string name in names)
        {
            int value = overlay.ProfileKey(name);
            string label = value == 0 ? "全域 · " + ShortcutMap.Label(overlay.Shortcuts[ShortcutMap.Game]) : ShortcutMap.Label(value);
            var binding = new FlatButton(label, false, delegate {
                using (var dialog = new ShortcutDialog(overlay, ShortcutMap.Game, name))
                    if (dialog.ShowDialog(this) == DialogResult.OK && !IsDisposed) RefreshLock();
            });
            var row = new Row(name, overlay.ProfileSummary(name), new ButtonPair(
                new FlatButton("查看／修改", false, () => ManageGame(name, false)),
                new ButtonPair(binding, new FlatButton("移除", false, () => ManageGame(name, true)))));
            Action update = () => row.SetHint(overlay.ProfileSummary(name));
            overlay.ProfileChanged += update;
            row.Disposed += delegate { overlay.ProfileChanged -= update; };
            card.AddRow(row);
        }
        card.AddRow(new Row("共用快捷鍵", "點選遊戲列的按鍵可單獨設定，全域遊戲模式鍵為 " + overlay.Shortcuts.Describe(ShortcutMap.Game),
            new FlatButton("快捷鍵設定", false, delegate { search.Text = ""; ShowCategory(5); })));
        return card;
    }

    private Card LockCard()
    {
        var card = new Card();
        card.AddRow(new Row("滑鼠懸停時淡化", "滑鼠移到歌詞上時，歌詞與底色會一起淡至全透明，移開後恢復",
            new ToggleSwitch(overlay.DimOnHover, overlay.SetDimOnHover)));
        card.AddRow(new Row("鎖定字幕編輯", "只鎖定調整工具列，歌詞和播放控制照常",
            new ToggleSwitch(overlay.Shortcuts.Locked, on =>
            {
                if (on != overlay.Shortcuts.Locked) overlay.ToggleEditLock();
                return overlay.Shortcuts.Locked;
            })));
        return card;
    }

    private void LinkQueue(bool linked)
    {
        if (linked)
        {
            SyncedLyrics.SpotifyQueueApi.Disconnect();
            lyrics.Resync();
            ShowCategory(2);
            return;
        }
        AuthorizeSpotify(this, false);
        if (!IsDisposed) ShowCategory(2);
    }

    internal static void AuthorizeSpotify(Form owner, bool library)
    {
        using (var form = new Form { Text = library ? "授權 Spotify 收藏" : "連結 Spotify", ClientSize = new Size(470, 172),
            FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false, MinimizeBox = false })
        using (var cancel = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(4)))
        {
            var hint = new Label { Left = 16, Top = 14, Width = 440, Height = 58,
                Text = (library ? "輸入 Client ID，授權讀取目前播放、查詢及修改收藏。授權將加密保存在此 Windows 帳戶。" : "輸入 Spotify 開發者應用程式的 Client ID，請勿輸入密鑰。") + "\r\n請先登記 http://127.0.0.1:43819/callback" };
            var id = new TextBox { Left = 16, Top = 78, Width = 432, Text = library ? SyncedLyrics.SpotifyQueueApi.LibraryClient : "" };
            var submit = new Button { Text = "開啟授權頁", Left = 300, Top = 122, Width = 148, Height = 32 };
            form.Controls.AddRange(new Control[] { hint, id, submit });
            form.FormClosing += delegate { cancel.Cancel(); };
            submit.Click += async delegate
            {
                submit.Enabled = false;
                try
                {
                    await SyncedLyrics.SpotifyQueueApi.Connect(id.Text.Trim(), cancel.Token, library);
                    if (!form.IsDisposed) form.Close();
                }
                catch (Exception)
                {
                    if (form.IsDisposed) return;
                    hint.Text = "連結未完成。請確認 Client ID 和返回網址後，關閉此視窗再重試。";
                }
            };
            form.ShowDialog(owner);
        }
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
                blocks.Add(Heading("外觀", "即時預覽字幕樣式。Ctrl+Z 復原，Ctrl+Y 重做。"));
                preview = new PreviewBox(overlay, lyrics) { Height = 184 };
                blocks.Add(preview);
                var appearance = SettingsCard(menu.Appearance.Items);
                AddTheme(appearance, "");
                AddPresentation(appearance, "");
                blocks.Add(appearance);
                break;
            case 1:
                blocks.Add(Heading("歌詞", "歌詞從哪裡來、要不要翻譯，以及目前這首歌的調整。"));
                var lyricSettings = SettingsCard(menu.Lyrics.Items);
                AddPriority(lyricSettings);
                blocks.Add(lyricSettings);
                blocks.Add(SectionTitle("目前這首歌"));
                blocks.Add(CurrentSongCard());
                break;
            case 2:
                blocks.Add(Heading("播放器", "要跟著哪些播放器顯示歌詞。"));
                var players = SettingsCard(menu.Players.Items);
                bool linked = SyncedLyrics.SpotifyQueueApi.Connected;
                players.AddRow(new Row("Spotify 背景佇列", linked ? "已連結，關閉側欄也能讀取下一首" : "選用，授權讀取播放狀態及佇列",
                    new FlatButton(linked ? "解除連結" : "連結 Spotify", false, delegate { LinkQueue(linked); })));
                if (SyncedLyrics.SpotifyQueueApi.CanSave)
                    players.AddRow(new Row("Spotify 收藏", "已加密保存授權，解除本機連結不會移除收藏或背景佇列",
                        new FlatButton("解除連結", false, delegate {
                            try { SyncedLyrics.SpotifyQueueApi.ForgetLibrary(); ShowCategory(2); }
                            catch (Exception) { MessageBox.Show(this, "無法解除本機收藏連結。"); }
                        })));
                blocks.Add(players);
                break;
            case 3:
                blocks.Add(Heading("浮窗", "調整快捷鍵　" + overlay.Shortcuts.Describe(ShortcutMap.Edit)));
                blocks.Add(LockCard());
                var window = new Card();
                window.AddRow(new Row("顯示浮窗", overlay.Shortcuts.Describe(1), new ToggleSwitch(overlay.Visible, on =>
                {
                    if (on != overlay.Visible) overlay.ToggleOverlay();
                    return overlay.Visible;
                })));
                window.AddRow(new Row("移動／調整大小", "拖曳移動、拉邊框縮放，也能切換對齊、行數和翻譯",
                    new FlatButton(overlay.Shortcuts.Locked ? "已鎖定" : "開啟調整", false,
                        delegate { overlay.PlaceOverlay(); }) { Enabled = !overlay.Shortcuts.Locked }));
                blocks.Add(window);
                blocks.Add(Heading("目前播放小卡", "設定播放資訊、連動和小卡外觀。"));
                blocks.Add(PlayingCardSettings());
                blocks.Add(Heading("遊戲模式", "管理遊戲中的滑鼠操作和專屬浮窗設定。"));
                blocks.Add(GameSettings());
                break;
            case 4:
                blocks.Add(Heading("一般", "啟動與更新。"));
                blocks.Add(SettingsCard(menu.General.Items));
                var diagnostics = new Card();
                diagnostics.AddRow(new Row("效能診斷", "關閉視窗即停止量測，不寫入紀錄", new FlatButton("開始量測", false,
                    delegate { overlay.ShowMetrics(this); })));
                blocks.Add(diagnostics);
                break;
            case 5:
                blocks.Add(Heading("快捷鍵", overlay.LastMediaHotkey == null ?
                    "點選右側按鍵即可更改或停用。鎖定只限制字幕編輯。" : "最近媒體快捷鍵 · " + overlay.LastMediaHotkey));
                blocks.Add(ShortcutCard());
                foreach (string[] section in HelpDialog.FixedSections)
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
                about.AddRow(new Row("Spotify 歌詞浮窗", "目前版本 v" + OverlayRelease.DisplayVersion,
                    new FlatButton(menu.UpdateAction.Text.StartsWith("立即更新") ? menu.UpdateAction.Text.Trim() : "檢查更新", true,
                        delegate { menu.UpdateAction.PerformClick(); })));
                about.AddRow(new Row("發布頁", "所有版本與更新內容", new FlatButton("開啟 GitHub", false, delegate
                {
                    try { Process.Start(new ProcessStartInfo(OverlayRelease.ReleasePage) { UseShellExecute = true }); }
                    catch (Win32Exception) { }
                })));
                about.AddRow(new Row("使用說明", "快捷鍵表與完整說明", new FlatButton("打開", false, delegate
                {
                    using (var help = new HelpDialog(overlay.Shortcuts)) help.ShowDialog(this);
                })));
                about.AddRow(new Row("第三方授權", "Melos 小卡取色與背景配色（MIT）", new FlatButton("查看", false, delegate
                {
                    using (var stream = typeof(SettingsWindow).Assembly.GetManifestResourceStream("Melos.NOTICE.txt"))
                    using (var reader = new System.IO.StreamReader(stream))
                        MessageBox.Show(this, reader.ReadToEnd(), "Melos — MIT License", MessageBoxButtons.OK);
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
        bool cardResult = CardTitles.Any(x => x.Contains(query));
        bool gameResult = "遊戲專屬設定".Contains(query) || "自訂指定遊戲".Contains(query) || "自動遊戲模式".Contains(query) ||
            overlay.ProfileNames.Any(x => x.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        bool lockResult = "滑鼠懸停時淡化".Contains(query) || "鎖定字幕編輯".Contains(query);
        bool themeResult = MotionLabels.Any(x => x.Contains(query)) || SpacingLabels.Any(x => x.Contains(query)) || DisplayNames.Any(name => name.Contains(query)) || "毛玻璃模糊度".Contains(query) || "毛玻璃透明度".Contains(query) || "主色調".Contains(query);
        bool shortcutResult = "快捷鍵".Contains(query);
        var blocks = new List<Control> { Heading("搜尋結果", found.Count == 0 && !cardResult && !gameResult && !lockResult && !themeResult && !shortcutResult ? "沒有符合「" + query + "」的設定。" : "符合「" + query + "」的設定。") };
        if (found.Count > 0) blocks.Add(SettingsCard(found));
        if (themeResult)
        {
            var theme = new Card();
            AddTheme(theme, query);
            AddPresentation(theme, query);
            blocks.Add(theme);
        }
        if (lockResult) blocks.Add(LockCard());
        if (cardResult) blocks.Add(PlayingCardSettings(query));
        if (gameResult) blocks.Add(GameSettings());
        if (shortcutResult) blocks.Add(ShortcutCard());
        Place(blocks);
        content.ResumeLayout(true);
    }

    private void DisposeContent()
    {
        blurRow = null;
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
        foreach (var block in stack) if (!block.IsDisposed) height += block.Height + Gap;
        extent = height + 8;
        scroll = Math.Max(0, Math.Min(Math.Max(0, extent - content.ClientSize.Height), scroll));
        int y = 14 - scroll;
        foreach (var block in stack)
        {
            if (block.IsDisposed) continue;
            block.Bounds = new Rectangle(20, y, Math.Max(200, width), block.Height);
            y += block.Height + Gap;
        }
        bar.Bounds = new Rectangle(content.ClientSize.Width - 12, 6, 8, Math.Max(10, content.ClientSize.Height - 12));
        bar.Visible = extent > content.ClientSize.Height;
        bar.BringToFront();
        bar.Invalidate();
    }

    // A thin dark scrollbar: a rounded thumb that brightens under the pointer.
    internal sealed class ThinScrollBar : GlassControl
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
        protected override void DrawContent(PaintEventArgs e)
        {
            e.Graphics.Clear(SettingsGlass.Fill(e.Graphics, Surface));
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

    private static readonly string[] DisplayNames = { "拼音大小", "拼音顏色", "拼音不透明度",
        "譯文大小", "譯文顏色", "譯文不透明度", "切換動畫", "間奏倒數", "拼音同步高亮" };

    private static readonly string[] MotionLabels = { "換行動畫", "動畫強度", "更新率上限", "純淨歌詞模式", "遊戲智慧效能" };

    private void AddPresentation(Card card, string query)
    {
        for (int i = 0; i < 2; i++)
        {
            bool mode = i == 0;
            if (!MotionLabels[i].Contains(query)) continue;
            var names = mode ? new[] { "平滑", "淡化", "聚焦", "彈性" } : new[] { "輕", "標準", "強" };
            card.AddRow(new Row(MotionLabels[i], null, new Segmented(names, mode ? overlay.Motion : overlay.Intensity, choice =>
            {
                if (choice == (mode ? overlay.Motion : overlay.Intensity)) return choice;
                RememberAppearance();
                if (mode) overlay.Motion = choice;
                else overlay.Intensity = choice;
                overlay.RefreshPresentation();
                return choice;
            })));
        }
        if (MotionLabels[4].Contains(query))
            card.AddRow(new Row(MotionLabels[4], "全螢幕或遊戲高負載時降低更新率", new ToggleSwitch(overlay.AdaptiveGame, on =>
            {
                RememberAppearance();
                overlay.AdaptiveGame = on;
                overlay.RefreshPresentation();
                return on;
            })));
        if (MotionLabels[3].Contains(query))
            card.AddRow(new Row(MotionLabels[3], "隱藏前奏資訊，選擇提前秒數", new Segmented(
                new[] { "關閉", "準時", "0.5 秒", "1 秒" }, lyrics.CleanMode, choice =>
                {
                    if (choice == lyrics.CleanMode) return choice;
                    RememberAppearance();
                    lyrics.CleanMode = choice;
                    overlay.RefreshPresentation();
                    return choice;
                })));
        if (MotionLabels[2].Contains(query))
        {
            var rates = Overlay.Limits.Select(n => n == 0 ? "跟隨螢幕" : n + " FPS").ToArray();
            card.AddRow(new Row(MotionLabels[2], "點選切換浮窗更新率", new FlatButton(rates[overlay.FrameLimit], false, delegate
            {
                var menu = new ContextMenuStrip();
                for (int i = 0; i < rates.Length; i++)
                {
                    int index = i;
                    var item = new ToolStripMenuItem(rates[i]) { Checked = i == overlay.FrameLimit };
                    item.Click += delegate
                    {
                        if (overlay.FrameLimit == index) return;
                        RememberAppearance();
                        overlay.FrameLimit = index;
                        overlay.RefreshPresentation();
                        ShowCategory(0);
                    };
                    menu.Items.Add(item);
                }
                menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
                menu.Show(Cursor.Position);
            })));
        }
        string[] sizes = { "65%", "78%", "92%" };
        string[] colors = { "跟隨原文", "淺藍", "暖黃", "淡粉" };
        string[] alpha = { "87%", "69%", "50%" };
        string[][] options = { sizes, colors, alpha, sizes, colors, alpha,
            new[] { "快速", "標準", "柔和" } };
        for (int i = 0; i < DisplayNames.Length; i++)
        {
            int slot = i;
            if (!DisplayNames[i].Contains(query)) continue;
            string hint = i == 7 ? "長間奏結束前三秒顯示圓點" : i == 8 ? "跟隨原文高亮進度，依拼音寬度估算" :
                i == 2 || i == 5 ? "再套用整體歌詞透明度" : null;
            Func<int, int> choose = choice =>
            {
                if (lyrics.Presentation[slot] == choice) return choice;
                RememberAppearance();
                lyrics.Presentation[slot] = choice;
                if (slot == 7) overlay.RefreshCountdown();
                else overlay.RefreshPresentation();
                if (preview != null) preview.Invalidate();
                return choice;
            };
            Control control = slot == 7 || slot == 8
                ? (Control)new ToggleSwitch(lyrics.Presentation[slot] == 1, on => choose(on ? 1 : 0) == 1)
                    { AccessibleName = DisplayNames[slot] }
                : new Segmented(options[slot], lyrics.Presentation[slot], choose);
            card.AddRow(new Row(DisplayNames[slot], hint, control));
        }
        for (int i = 0; i < SpacingLabels.Length; i++)
        {
            int slot = i;
            if (!SpacingLabels[i].Contains(query)) continue;
            card.AddRow(new Row(SpacingLabels[i], null, new Segmented(new[] { "緊密", "標準", "寬鬆" }, lyrics.Spacing[i], choice =>
            {
                if (lyrics.Spacing[slot] == choice) return choice;
                RememberAppearance();
                lyrics.Spacing[slot] = choice;
                overlay.RefreshPresentation();
                if (preview != null) preview.Invalidate();
                return choice;
            })));
        }
    }

    private static readonly string[] SpacingLabels = { "原文行距", "拼音行距", "翻譯行距" };

    private void AddPriority(Card card)
    {
        var order = lyrics.SourceOrder;
        var names = order.Select(i => Short(SyncedLyrics.Providers[i])).Concat(new[] { "重設" }).ToArray();
        var buttons = new Segmented(names, -1, index =>
        {
            int[] next = index == 4 ? SyncedLyrics.AutomaticOrder :
                new[] { order[index] }.Concat(order.Where(id => id != order[index])).ToArray();
            if (!next.SequenceEqual(order))
            {
                lyrics.ChangeOrder(next);
                overlay.SaveAppearance();
                BeginInvoke(new Action(() => { if (!IsDisposed && CurrentCategory == 1) ShowCategory(1); }));
            }
            return -1;
        });
        card.AddRow(new Row("自動來源順序", "點選移到最前，左側優先", buttons));
    }

    private readonly List<Action> undo = new List<Action>(), redo = new List<Action>();
    private Action AppearanceState()
    {
        var selected = menu.Appearance.Items.SelectMany(item => item.DropDownItems.OfType<ToolStripMenuItem>())
            .Where(choice => choice.Checked).ToArray();
        int motion = overlay.Motion, strength = overlay.Intensity, cap = overlay.FrameLimit;
        bool adaptive = overlay.AdaptiveGame;
        int clean = lyrics.CleanMode;
        var spacing = (int[])lyrics.Spacing.Clone();
        var presentation = (int[])lyrics.Presentation.Clone();
        var text = overlay.CustomText;
        var outline = overlay.Caption.Outline;
        var back = overlay.Caption.Back;
        int theme = UiTheme.Rgb, opacity = UiTheme.Opacity, blurLevel = UiTheme.Blur;
        return delegate
        {
            overlay.Motion = motion;
            overlay.Intensity = strength;
            overlay.FrameLimit = cap;
            lyrics.CleanMode = clean;
            overlay.AdaptiveGame = adaptive;
            spacing.CopyTo(lyrics.Spacing, 0);
            presentation.CopyTo(lyrics.Presentation, 0);
            UiTheme.Rgb = theme;
            UiTheme.Opacity = opacity;
            UiTheme.Blur = blurLevel;
            UpdateGlass(true);
            overlay.ApplyInk(0, text);
            overlay.ApplyInk(1, outline);
            overlay.ApplyInk(2, back);
            foreach (var choice in selected) if (!choice.Checked) choice.PerformClick();
            overlay.RefreshPresentation();
            menu.Invalidate();
        };
    }

    private void RememberAppearance()
    {
        if (undo.Count >= 32) undo.RemoveAt(0);
        undo.Add(AppearanceState());
        redo.Clear();
    }

    internal bool RestoreAppearance(bool forward)
    {
        var source = forward ? redo : undo;
        if (source.Count == 0) return false;
        (forward ? undo : redo).Add(AppearanceState());
        var apply = source[source.Count - 1];
        source.RemoveAt(source.Count - 1);
        apply();
        ShowCategory(0);
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (CurrentCategory == 0 && !search.Focused && search.Text.Length == 0 &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y)))
            return RestoreAppearance(keyData == (Keys.Control | Keys.Y));
        return base.ProcessCmdKey(ref msg, keyData);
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
                RememberAppearance();
                overlay.ApplyInk(target, dialog.Value);
                if (preview != null) preview.Invalidate();
                return true;
            }
        }
        finally { editingInk = false; }
    }

    private void AddTheme(Card card, string query)
    {
        if ("主色調".Contains(query))
            card.AddRow(new Row("主色調", "綠、粉、藍、紫、白或自訂", new ThemePicker(this)));
        if ("毛玻璃透明度".Contains(query))
            card.AddRow(new Row("毛玻璃透明度", "數值越低，背景越透明", new Segmented(
                UiTheme.Levels.Select(level => level + "%").ToArray(), Array.IndexOf(UiTheme.Levels, UiTheme.Opacity),
                index =>
                {
                    if (UiTheme.Opacity != UiTheme.Levels[index]) RememberAppearance();
                    UiTheme.Opacity = UiTheme.Levels[index];
                    overlay.SaveAppearance();
                    UpdateGlass(true);
                    return index;
                })));
        if ("毛玻璃模糊度".Contains(query))
        {
            var choices = new Segmented(new[] { "輕微", "標準", "強烈", "極強" }, UiTheme.Blur, index =>
            {
                if (!BlurActive) return UiTheme.Blur;
                if (UiTheme.Blur != index) RememberAppearance();
                UiTheme.Blur = index;
                UpdateGlass(true);
                overlay.SaveAppearance();
                return UiTheme.Blur;
            });
            blurRow = new Row("毛玻璃模糊度", "", choices);
            RefreshBlurChoice();
            card.AddRow(blurRow);
        }
    }

    internal sealed class ThemePicker : Painted
    {
        private readonly SettingsWindow owner;
        internal ThemePicker(SettingsWindow owner) { this.owner = owner; AccessibleName = "主色調"; }
        public override Size GetPreferredSize(Size proposed) { return new Size(254, 32); }
        internal void Choose(int rgb)
        {
            if (UiTheme.Rgb != rgb) owner.RememberAppearance();
            UiTheme.Rgb = rgb;
            owner.overlay.SaveAppearance();
            owner.menu.Invalidate();
            owner.Invalidate(true);
        }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.X < 160) Choose(UiTheme.Colors[e.X / 32]);
            else if (e.X >= 166)
            {
                owner.editingInk = true;
                try
                {
                    using (var dialog = new ColorDialog { FullOpen = true, Color = Accent })
                        if (dialog.ShowDialog(owner) == DialogResult.OK) Choose(dialog.Color.ToArgb() & 0xffffff);
                }
                finally { owner.editingInk = false; }
            }
        }
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < UiTheme.Colors.Length; i++)
            {
                if (UiTheme.Colors[i] == UiTheme.Rgb)
                    using (var pen = new Pen(Accent, 2)) g.DrawEllipse(pen, i * 32 + 3, 3, 26, 26);
                PaintInk(g, new Rectangle(i * 32 + 6, 6, 20, 20), new CaptionInk(UiTheme.Colors[i]));
            }
            Rounded(g, new RectangleF(166, 0, 88, 32), InnerRadius, Raised);
            PaintInk(g, new Rectangle(174, 7, 18, 18), new CaptionInk(UiTheme.Rgb));
            SettingsGlass.DrawText(g, "自訂", Font, new Rectangle(198, 0, 56, 32), Ink, TextFormatFlags.VerticalCenter);
        }
    }

    private Card SettingsCard(IEnumerable<ToolStripMenuItem> items)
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
                    if (item.Text == "字幕顏色" && index == Overlay.TextColors.Length)
                    {
                        if (!EditInk(0)) return selected();
                    }
                    else if (!choices[index].Checked && menu.Appearance.Items.Contains(item)) RememberAppearance();
                    if (!choices[index].Checked) choices[index].PerformClick();
                    if (preview != null) preview.Invalidate();
                    return selected();
                };
                Control control;
                if (item.Text == "字幕描邊" || item.Text == "背景底色")
                {
                    int target = item.Text == "字幕描邊" ? 1 : 2;
                    control = new ButtonPair(new ToggleSwitch(selected() == 1, on => choose(on ? 1 : 0) == 1),
                        new InkButton(() => target == 1 ? overlay.Caption.Outline : overlay.Caption.Back, () => EditInk(target)));
                }
                else control = item.Text == "字幕顏色"
                    ? (Control)new SwatchPicker(Overlay.TextColors, selected(), choose, () => overlay.CustomText)
                    : new Segmented(choices.Select(c => Short(c.Text)).ToArray(), selected(), choose);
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
        card.AddRow(new Row("歌詞工具", "比較來源，或調整時間、原文、翻譯和拼音", new ButtonPair(
            new FlatButton("比較版本", false, delegate { lyrics.CompareVersions(this); ShowCategory(1); }),
            new FlatButton("逐句校正", false, delegate { lyrics.EditCues(this); ShowCategory(1); }))));
        var songKey = lyrics.TrackKey;
        var visibleLines = lyrics.Lines;
        card.AddRow(new Row("保留這版歌詞", "只存在本機，清除快取後仍保留", new FlatButton("永久保留", false, delegate
        {
            if (MessageBox.Show(this, "保留目前版本並取代這首歌原有的本機校正？", "保留這版歌詞",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (!lyrics.KeepCorrection(songKey, visibleLines))
                MessageBox.Show(this, "請等線上歌詞載入完成，再重新開啟目前歌曲設定。匯入的 LRC 本來就會保留。");
            ShowCategory(1);
        })));
        card.AddRow(new Row("已保留的歌詞", "查看、取消保留或備份校正檔", new FlatButton("管理校正", false,
            delegate { lyrics.ManageCorrections(this); })));
        card.AddRow(new Row("拼音校正", "只儲存在本機，同曲相同歌詞共用", new FlatButton("編輯拼音", false,
            delegate { lyrics.EditReading(this, overlay.RefreshPresentation); })));
        card.AddRow(new Row("歌詞時間", "±0.1 秒　Shift 0.05 秒　Ctrl 0.5 秒", new OffsetControl(lyrics, overlay)));
        card.AddRow(new Row("找不到或抓錯歌詞", "用曲庫的寫法重新搜尋，或匯入自己的 LRC", new ButtonPair(
            new FlatButton("手動搜尋", false, delegate { overlay.SearchLyrics(); ShowCategory(1); }),
            new FlatButton("匯入 LRC", false, delegate { overlay.ImportLyrics(); ShowCategory(1); }))));
        return card;
    }

    private static Control Heading(string title, string subtitle)
    {
        var panel = new GlassPanel { Height = 64, BackColor = Surface };
        var head = new GlassLabel { Text = title, ForeColor = Ink, Font = new Font(FontName, 15, FontStyle.Bold), AutoSize = false };
        var sub = new GlassLabel { Text = subtitle, ForeColor = Muted, Font = new Font(FontName, 9.5f), AutoSize = false };
        panel.Controls.Add(head);
        panel.Controls.Add(sub);
        panel.Layout += delegate
        {
            head.Bounds = new Rectangle(2, 0, panel.Width, 36);
            sub.Bounds = new Rectangle(2, head.Bottom + 4, panel.Width - 4, 24);
        };
        return panel;
    }

    private static Control SectionTitle(string title)
    {
        return new GlassLabel { Text = title, Height = 26, ForeColor = Muted, Font = new Font(FontName, 10, FontStyle.Bold), TextAlign = ContentAlignment.BottomLeft };
    }

    internal static GraphicsPath RoundPath(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0) { path.AddRectangle(r); return path; }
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
        using (var brush = new SolidBrush(SettingsGlass.Fill(g, color))) g.FillPath(brush, path);
    }

    // ---------------- building blocks ----------------

    internal class GlassPanel : Panel
    {
        protected override void OnPaint(PaintEventArgs e) { SettingsGlass.Paint(this, e, DrawContent); }
        protected virtual void DrawContent(PaintEventArgs e) { base.OnPaint(e); }
    }

    internal abstract class GlassControl : Control
    {
        protected override void OnPaint(PaintEventArgs e) { SettingsGlass.Paint(this, e, DrawContent); }
        protected abstract void DrawContent(PaintEventArgs e);
    }

    private sealed class GlassLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var owner = FindForm() as SettingsWindow;
            if (owner == null || !owner.GlassActive) { base.OnPaint(e); return; }
            SettingsGlass.Paint(this, e, delegate(PaintEventArgs args)
            {
                var flags = TextFormatFlags.EndEllipsis;
                if (TextAlign == ContentAlignment.MiddleCenter)
                    flags |= TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
                if (TextAlign == ContentAlignment.BottomLeft) flags |= TextFormatFlags.Bottom;
                SettingsGlass.DrawText(args.Graphics, Text, Font, ClientRectangle, ForeColor, flags);
            });
        }
    }

    private static void CardEdge(Graphics g, RectangleF bounds, float radius, Color border)
    {
        using (var path = RoundPath(bounds, radius))
        using (var pen = new Pen(border, 1)) g.DrawPath(pen, path);
        using (var light = new Pen(Color.FromArgb(44, Color.White), 1))
            g.DrawLine(light, bounds.Left + radius, bounds.Top + 1, bounds.Right - radius, bounds.Top + 1);
    }

    internal class RoundPanel : GlassPanel
    {
        internal Color Fill = CardColor;
        internal Color Border = Color.Empty;
        internal float Radius = OuterRadius;
        internal RoundPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Surface;
        }
        protected override void DrawContent(PaintEventArgs e)
        {
            e.Graphics.Clear(SettingsGlass.Fill(e.Graphics, BackColor));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            // Painting the same translucent colour twice would darken the search strip.
            if (Fill != BackColor)
                Rounded(e.Graphics, new RectangleF(0, 0, Width - 1, Height - 1), Radius, Fill);
            if (Border != Color.Empty)
                CardEdge(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 2, Height - 2), Radius, Border);
        }
    }

    internal sealed class Card : RoundPanel
    {
        private readonly List<Row> rows = new List<Row>();
        internal IList<Row> Rows { get { return rows; } }
        internal Card() { Padding = new Padding(Inset); Border = Color.FromArgb(30, Color.White); }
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

    internal sealed class Row : GlassPanel
    {
        internal readonly string Title;
        internal readonly Control Control;
        private string hint;
        internal void SetHint(string value)
        {
            if (hint == value) return;
            hint = value;
            Invalidate();
        }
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
            Control.Size = new Size(Math.Min(size.Width, Math.Max(80, Width - 142)), size.Height);
            Control.Location = new Point(Width - Control.Width, (Height - Control.Height) / 2);
        }
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            int room = Math.Max(60, Control.Left - 12);
            using (var title = new Font(FontName, 10.5f, FontStyle.Bold))
                SettingsGlass.DrawText(g, Title, title, new Rectangle(0, hint == null ? 0 : 10, room, hint == null ? Height : 24), Ink,
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | (hint == null ? TextFormatFlags.VerticalCenter : 0) | TextFormatFlags.NoPrefix);
            if (hint != null)
                using (var small = new Font(FontName, 9))
                    SettingsGlass.DrawText(g, hint, small, new Rectangle(0, 34, room, 20), Muted,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (!Last) using (var pen = new Pen(Rule)) g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
        }
    }

    internal abstract class Painted : GlassControl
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

    internal sealed class CardScaleSlider : Painted
    {
        private readonly Overlay owner;
        private readonly bool transparency;
        private readonly int minimum, range;
        private int Value { get { return transparency ? owner.CardTransparency : owner.CardScale; } }
        internal CardScaleSlider(Overlay overlay, bool transparency = false)
        {
            owner = overlay;
            this.transparency = transparency;
            minimum = transparency ? 0 : 70;
            range = transparency ? Overlay.MaxCardTransparency : 80;
            AccessibleName = transparency ? "小卡背景透明度" : "小卡大小";
            AccessibleRole = AccessibleRole.Slider;
            TabStop = true;
        }

        private int LabelWidth { get { return TextWidth("150%", Font) + 8; } }
        private int Span { get { return Math.Max(1, Width - LabelWidth - 18); } }
        public override Size GetPreferredSize(Size proposed) { return new Size(190 + LabelWidth, 34); }
        private void Set(int value)
        {
            value = Math.Max(minimum, Math.Min(minimum + range, value));
            if (transparency) owner.SetCardTransparency(value);
            else owner.SetCardScale(value);
            Invalidate();
        }
        private void Slide(int x) { Set(minimum + (int)Math.Round((x - 9) * (double)range / Span)); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.X > Width - LabelWidth) return;
            Focus();
            Capture = true;
            Slide(e.X);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Capture && e.Button == MouseButtons.Left) Slide(e.X);
        }
        protected override void OnMouseUp(MouseEventArgs e) { Capture = false; }
        protected override bool IsInputKey(Keys key)
        {
            return key == Keys.Left || key == Keys.Right || base.IsInputKey(key);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                Set(Value + (e.KeyCode == Keys.Left ? -1 : 1));
                e.Handled = true;
            }
            else base.OnKeyDown(e);
        }
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int x = 9 + (int)Math.Round(Span * (Value - minimum) / (double)range);
            int y = Height / 2;
            using (var pen = new Pen(Muted, 3)) g.DrawLine(pen, 9, y, 9 + Span, y);
            using (var pen = new Pen(Accent, 4)) g.DrawLine(pen, 9, y, x, y);
            using (var brush = new SolidBrush(Accent)) g.FillEllipse(brush, x - 7, y - 7, 14, 14);
            if (Focused) using (var pen = new Pen(Ink)) g.DrawEllipse(pen, x - 8, y - 8, 16, 16);
            SettingsGlass.DrawText(g, Value + "%", Font, new Rectangle(Width - LabelWidth, 0, LabelWidth, Height),
                Ink, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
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
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var widths = Widths();
            int x = 3;
            for (int i = 0; i < Options.Length; i++)
            {
                var box = new Rectangle(x, 3, widths[i], Height - 6);
                if (i == Selected) Rounded(g, box, box.Height / 2f, Enabled ? Accent : Raised);
                else if (i == hover) Rounded(g, box, box.Height / 2f, Raised);
                SettingsGlass.DrawText(g, Options[i], Font, box, !Enabled ? Muted : i == Selected ? UiTheme.Contrast : Ink,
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
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(0, 0, Width - 1, Height - 1), InnerRadius, Raised);
            PaintInk(g, new Rectangle(8, 7, 18, 18), ink());
            SettingsGlass.DrawText(g, "自訂", Font, new Rectangle(32, 0, Width - 32, Height), Ink, TextFormatFlags.VerticalCenter);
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
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < colors.Length; i++)
            {
                int x = i % 5 * 32, y = i / 5 * 30;
                if (i == Selected) using (var pen = new Pen(Accent, 2)) g.DrawEllipse(pen, x + 3, y + 2, 25, 25);
                PaintInk(g, new Rectangle(x + 6, y + 5, 19, 19), new CaptionInk(colors[i]));
            }
            bool active = Selected == colors.Length;
            Rounded(g, new RectangleF(164, 14, 90, 32), InnerRadius, active ? Chosen : Raised);
            PaintInk(g, new Rectangle(172, 21, 18, 18), custom());
            SettingsGlass.DrawText(g, "自訂", Font, new Rectangle(196, 14, Width - 196, 32), active ? Accent : Ink, TextFormatFlags.VerticalCenter);
        }
    }

    internal sealed class ToggleSwitch : Painted
    {
        internal bool On { get; private set; }
        private readonly Func<bool, bool> change;
        internal ToggleSwitch(bool on, Func<bool, bool> change) { On = on; this.change = change; }
        public override Size GetPreferredSize(Size proposed) { return new Size(52, 28); }
        internal event Action Changed;
        internal void Sync(bool value) { On = value; Invalidate(); }
        internal void Flip()
        {
            On = change(!On);
            if (Changed != null) Changed();
            Invalidate();
        }
        protected override void OnMouseClick(MouseEventArgs e) { Flip(); }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData != Keys.Space && keyData != Keys.Enter) return base.ProcessCmdKey(ref msg, keyData);
            Flip();
            return true;
        }
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(0, 0, Width, Height), Height / 2f, On ? Accent : Color.FromArgb(199, 199, 204));
            float knob = Height - 6;
            g.FillEllipse(Brushes.Black, On ? Width - knob - 3 : 3, 3, knob, knob);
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
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rounded(g, new RectangleF(0, 0, Width - 1, Height - 1), InnerRadius,
                primary ? (over ? UiTheme.Tint(Color.White, 80) : Accent) : (over ? Color.FromArgb(66, 66, 74) : Raised));
            SettingsGlass.DrawText(g, Text, Font, ClientRectangle, !Enabled ? Muted : primary ? UiTheme.Contrast : Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class ButtonPair : GlassPanel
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
            First.Bounds = new Rectangle(0, (32 - First.PreferredSize.Height) / 2, First.PreferredSize.Width, First.PreferredSize.Height);
            Second.Bounds = new Rectangle(First.Width + 8, 0, Second.PreferredSize.Width, 32);
        }
    }

    internal sealed class InfoText : Painted
    {
        internal InfoText(string text) { Text = text; Cursor = Cursors.Default; }
        public override Size GetPreferredSize(Size proposed) { return new Size(TextWidth(Text, Font) + 4, 24); }
        protected override void DrawContent(PaintEventArgs e)
        {
            SettingsGlass.DrawText(e.Graphics, Text, Font, ClientRectangle, Muted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    // −  提早 0.5 秒  +  重設
    internal sealed class OffsetControl : GlassPanel
    {
        private readonly SyncedLyrics lyrics;
        private readonly Label value;
        private static double Step { get { return (ModifierKeys & Keys.Shift) != 0 ? 0.05 :
            (ModifierKeys & Keys.Control) != 0 ? 0.5 : 0.1; } }
        internal OffsetControl(SyncedLyrics lyrics, Overlay overlay)
        {
            this.lyrics = lyrics;
            BackColor = CardColor;
            var minus = new FlatButton("−", false, delegate { overlay.ShiftLyrics(-Step); Refresh(); });
            var plus = new FlatButton("+", false, delegate { overlay.ShiftLyrics(Step); Refresh(); });
            var reset = new FlatButton("重設", false, delegate { overlay.ShiftLyrics(0); Refresh(); });
            value = new GlassLabel { ForeColor = Accent, Font = new Font(FontName, 10, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter };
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
                (offset > 0 ? "提早 " : "延後 ") + Math.Abs(offset).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " 秒";
            value.ForeColor = Math.Abs(offset) < 0.05 ? Muted : Accent;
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
        protected override void DrawContent(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(SettingsGlass.Fill(g, Side));
            var box = new RectangleF(0, 3, Width - 1, Height - 6);
            if (selected)
            {
                Rounded(g, box, InnerRadius, UiTheme.Tint(Side, 14));
                using (var accent = new SolidBrush(Accent)) g.FillRectangle(accent, 0, 3, 3, Height - 6);
            }
            else if (over) Rounded(g, box, InnerRadius, Color.FromArgb(40, 40, 45));
            if (IconFont != null)
                using (var icon = new Font(IconFont, 11))
                    SettingsGlass.DrawText(g, glyph, icon, new Rectangle(12, 0, 24, Height), selected ? Accent : Muted,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            using (var font = new Font(FontName, 10.5f, selected ? FontStyle.Bold : FontStyle.Regular))
                SettingsGlass.DrawText(g, Text, font, new Rectangle(IconFont != null ? 42 : 14, 0, Width - 46, Height),
                    selected ? Ink : NavigationInk, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    // Live preview of the lyrics with the current size, colour, shadow and opacity.
    internal sealed class PreviewBox : GlassControl
    {
        private readonly Overlay overlay;
        private readonly SyncedLyrics lyrics;
        internal PreviewBox(Overlay overlay, SyncedLyrics lyrics)
        {
            this.overlay = overlay;
            this.lyrics = lyrics;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Surface;
        }
        protected override void DrawContent(PaintEventArgs e)
        {
            if (Width < 100 || Height < 110) return;
            var g = e.Graphics;
            g.Clear(SettingsGlass.Fill(g, Surface));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool light = overlay.LightPreview;
            Color fill = light ? Color.FromArgb(235, 236, 238) : CardColor;
            Color secondary = light ? Color.FromArgb(85, 88, 92) : Muted;
            var bounds = new RectangleF(0.5f, 0.5f, Width - 2, Height - 2);
            Rounded(g, bounds, OuterRadius, fill);
            CardEdge(g, bounds, OuterRadius, Color.FromArgb(30, Color.White));
            var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            string title = lyrics.HasPreviewLine ? lyrics.Title + "  ·  " + lyrics.Artist : "海邊的清晨  ·  預覽";
            using (var dot = new SolidBrush(Accent)) g.FillEllipse(dot, Inset, 20, 7, 7);
            using (var label = new Font(FontName, 9, FontStyle.Bold))
                SettingsGlass.DrawText(g, title, label, new Rectangle(30, 10, Width - 46, 26), secondary, flags);
            using (var image = overlay.PreviewImage(new Size(Width - 2 * Inset, Height - 82), Color.Transparent, true))
                g.DrawImageUnscaled(image, Inset, 38);
            using (var font = new Font(FontName, 11))
                SettingsGlass.DrawText(g, lyrics.PreviewNext, font, new Rectangle(Inset, Height - 41, Width - 2 * Inset, 26),
                    secondary, flags | (lyrics.Centered ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left));
        }
    }
}
