using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BitmapHeader
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, BitsPerPixel;
        internal uint Compression, ImageSize;
        internal int XPelsPerMeter, YPelsPerMeter;
        internal uint ColorsUsed, ImportantColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Blend
    {
        internal byte Operation, Flags, SourceConstantAlpha, AlphaFormat;
    }

    internal delegate bool WindowCallback(IntPtr handle, IntPtr state);
    internal delegate IntPtr MouseHookCallback(int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr SetWindowsHookEx(int type,
        MouseHookCallback callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr handle, int id);
    [DllImport("user32.dll")] internal static extern bool UpdateLayeredWindow(IntPtr window, IntPtr targetDC,
        IntPtr position, ref Size size, IntPtr sourceDC, ref Point source, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header,
        uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr dc);
}

internal sealed partial class Overlay : Form
{
    private readonly NotifyIcon tray;
    private readonly DesktopUpdates updates;
    private readonly Icon trayIcon, gameIcon;
    private readonly Timer timer = new Timer();
    private readonly Timer animation = new Timer();
    private readonly LyricsFrame.Layer layer = new LyricsFrame.Layer();
    private int waitingForRefresh;
    private System.Threading.WaitCallback refreshWork;
    private object refreshWindow;
    private const int RefreshMessage = 0x8000 + 173;
    private long lastDraw;
    private volatile int animationLimit;

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    // At most one compositor wait or queued refresh, even when painting is slow.
    private void FollowRefresh()
    {
        if (System.Threading.Interlocked.Exchange(ref waitingForRefresh, 1) != 0) return;
        // The compositor wait needs only the window handle. Do not copy the UI
        // execution context on every frame.
        if (refreshWork == null) refreshWork = WaitForRefresh;
        if (refreshWindow == null) refreshWindow = Handle;
        System.Threading.ThreadPool.UnsafeQueueUserWorkItem(refreshWork, refreshWindow);
    }

    private void WaitForRefresh(object window)
    {
        long start = Stopwatch.GetTimestamp();
        // An immediate successful return often means the previous paint just
        // landed on vblank. Wait for the next one instead of oversleeping at 165 Hz.
        if (DwmFlush() != 0 || (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 1000 &&
            (DwmFlush() != 0 || Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 1000)))
            System.Threading.Thread.Sleep(8);
        // Count time already spent drawing. A late compositor wake must never skip another refresh.
        int limit = animationLimit;
        long budget = Math.Max(Stopwatch.Frequency * minimumFrame / 1500,
            limit == 0 ? 0 : Stopwatch.Frequency * 94 / (100 * limit));
        for (int i = 0; budget > 0 && i < 8 &&
            Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref lastDraw) < budget; i++)
        {
            long before = Stopwatch.GetTimestamp();
            if (DwmFlush() != 0 || Stopwatch.GetTimestamp() - before < Stopwatch.Frequency / 2000) break;
        }
        if (!PostMessage((IntPtr)window, RefreshMessage, IntPtr.Zero, IntPtr.Zero))
            System.Threading.Interlocked.Exchange(ref waitingForRefresh, 0);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (Shortcuts != null) Shortcuts.WindowDestroyed();
        refreshWindow = null;
        layer.Dispose();
        System.Threading.Interlocked.Exchange(ref waitingForRefresh, 0);
        base.OnHandleDestroyed(e);
    }

    private readonly Stopwatch lastSongChange = new Stopwatch();
    private int transitionMs = 260, shownDots;
    private bool networkHook;
    private readonly Stopwatch slide = new Stopwatch();
    private readonly Stopwatch fade = new Stopwatch();
    private const int FadeInMilliseconds = 330;
    private const int FadeOutMilliseconds = 440;
    private const int TrackFadeMilliseconds = 100;
    private readonly SyncedLyrics syncedLyrics;
    private readonly IntPtr testSource;
    private readonly TrayMenu menu = new TrayMenu();
    private readonly ToolStripMenuItem alignmentMenu, rowsMenu, translationMenu;
    // The mode the toolbar's translation toggle turns back on. Online mode is
    // only reached here after the user already confirmed it in the menu.
    private int lastTranslation = SyncedLyrics.ExistingTranslation;
    private bool hasFrame;
    private bool retryFrame;
    internal readonly ShortcutMap Shortcuts;
    private PlacementGuide activeGuide;
    private int editGeneration;
    private readonly Native.MouseHookCallback mouseCallback;
    private IntPtr mouseHook;
    private bool mousePressed, adjusting, showingPlacementSample;
    private Rectangle lyricHitArea;
    private HoverFade hover;
    internal bool DimOnHover { get; private set; }

    internal struct HoverFade
    {
        private bool inside;
        private double from;
        private long start;
        internal bool Running { get; private set; }

        private double Amount(long now)
        {
            double target = inside ? 1 : 0;
            if (!Running) return target;
            double progress = (now - start) * 1000.0 / Stopwatch.Frequency / 150;
            if (progress >= 1) { Running = false; return target; }
            return from + (target - from) * progress;
        }

        internal bool Update(bool over, long now)
        {
            if (over == inside) return false;
            from = Amount(now);
            start = now;
            inside = over;
            Running = true;
            return true;
        }

        internal byte Apply(byte opacity, long now)
        {
            return (byte)Math.Round(opacity * (1 - Amount(now)));
        }
    }

    internal bool SetDimOnHover(bool on)
    {
        DimOnHover = on;
        SaveAppearance();
        if (Visible && !adjusting) UpdateHover();
        return on;
    }

    private void UpdateHover(Point? cursor = null)
    {
        bool over = DimOnHover && hasFrame && lyricHitArea.Contains(cursor ?? Cursor.Position);
        if (hover.Update(over, Stopwatch.GetTimestamp())) DrawFrame();
    }
    private Bitmap shownFrame, previousFrame;
    private byte fadeFrom, fadeTarget;
    private int fadeDuration;
    private object shownSyncedTrack;
    private string shownTitle, shownArtist;
    private string shownTranslation, shownReading;
    private int[] shownReadingEnds;
    private SyncedLyrics.Word[] shownWords;
    internal TrayMenu MenuView { get { return menu; } }
    private int shownSyncedLine = SyncedLyrics.Hidden, slideDirection;
    private const string SettingsKey = UpdateWorker.SettingsKey;
    private static readonly float[] TextScales = { 0.8f, 1f, 1.25f };
    private int textSize = 1, shadowStyle = 1, textColor, textOpacity, backOpacity;
    internal static readonly string[] TextColorNames = { "白色", "暖白", "淡黃", "淡藍", "淡粉", "淡綠", "黑色", "深灰", "超深灰", "超淺灰", "自訂" };
    internal static readonly int[] TextColors = { 0xFFFFFF, 0xFFF1DC, 0xFFEC96, 0xAAD7FF, 0xFFBED7, 0xB4F0BE,
        0x000000, 0x505050, 0x252525, 0xD9D9D9 };
    internal readonly CaptionStyle Caption = new CaptionStyle();
    internal CaptionInk CustomText = new CaptionInk(0xffffff);
    private CaptionStyle CurrentStyle()
    {
        Caption.Text = textColor == TextColors.Length ? CustomText : new CaptionInk(TextColors[textColor]);
        Caption.NoShadow = shadowStyle == 2;
        Caption.BackOpacity = TextOpacities[backOpacity];
        return Caption;
    }
    internal void ApplyInk(int target, CaptionInk ink)
    {
        if (target == 0) CustomText = ink;
        else if (target == 1) Caption.Outline = ink;
        else Caption.Back = ink;
        SaveAppearance();
        if (shownFrame != null) DrawFrame();
    }
    internal static readonly int[] TextOpacities = { 100, 80, 60, 40 };
    internal int TextColorIndex { get { return textColor; } }
    internal int BackOpacityIndex { get { return backOpacity; } }
    internal static int OpacityIndex(object stored)
    {
        return Math.Max(0, Array.IndexOf(TextOpacities, stored as int? ?? 100));
    }
    internal int TextOpacityIndex { get { return textOpacity; } }

    internal Overlay(IntPtr testSource, string[] args, SyncedLyrics source = null)
    {
        this.testSource = testSource;
        syncedLyrics = source ?? new SyncedLyrics();
        mouseCallback = HandleMouseHook;
        Shortcuts = new ShortcutMap(
            (id, binding) => Native.RegisterHotKey(Handle, id, 0x4000u | (uint)(binding >> 8), (uint)(binding & 255)),
            id => Native.UnregisterHotKey(Handle, id), SetMouseHook);
        Text = "Spotify 歌詞浮窗";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        Font = new Font("Microsoft JhengHei UI", 10);
        MinimumSize = new Size(300, 150);
        ClientSize = new Size(600, 330);
        StartPosition = FormStartPosition.Manual;
        Rectangle work = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(work.Right - Width - 22, work.Bottom - Height - 26);
        LoadSettings();
        LoadProfiles();

        var toggle = menu.ToggleOverlay;
        toggle.Click += delegate { ToggleVisibility(); };
        menu.NextVersion.Click += delegate { NextLyricVersion(); };
        menu.SearchLyrics.Click += delegate { SearchLyrics(); };
        menu.Settings.Click += delegate { OpenSettings(); };
        menu.MoveLyrics.Click += delegate { PlaceOverlay(); };
        menu.GameMode.Click += delegate { ToggleGameMode(); };
        menu.LockEdit.Click += delegate { ToggleEditLock(); };
        menu.OverlayControls.DropDownItems.Add("為目前歌曲匯入 LRC", null, delegate { ImportLyrics(); });
        menu.OverlayControls.DropDownItems.Add("歌詞提早 0.5 秒", null, delegate { ShiftLyrics(SyncedLyrics.OffsetStep); });
        menu.OverlayControls.DropDownItems.Add("歌詞延後 0.5 秒", null, delegate { ShiftLyrics(-SyncedLyrics.OffsetStep); });
        RefreshEditCommands();
        menu.OverlayControls.DropDownItems.Add("重設歌詞時間", null, delegate { ShiftLyrics(0); });
        menu.OverlayControls.DropDownItems.Add("換一個歌詞版本", null, delegate { NextLyricVersion(); });
        menu.OverlayControls.DropDownItems.Add("手動搜尋歌詞…", null, delegate { SearchLyrics(); });
        menu.Appearance.Add(AppearanceMenu("字級", new[] { "小", "中", "大" }, textSize, value =>
        {
            if (textSize == value) return;
            textSize = value;
            if (syncedLyrics.HasLyrics)
            {
                ClearFrame();
                UpdateSyncedFrame();
            }
        }));
        menu.Appearance.Add(AppearanceMenu("陰影", new[] { "標準", "加深", "關閉" }, shadowStyle, value => shadowStyle = value));
        menu.Appearance.Add(AppearanceMenu("字幕顏色", TextColorNames, textColor, value => textColor = value));
        menu.Appearance.Add(AppearanceMenu("字幕描邊", new[] { "關閉", "開啟" }, Caption.Stroke ? 1 : 0,
            value => Caption.Stroke = value == 1));
        menu.Appearance.Add(AppearanceMenu("背景底色", new[] { "關閉", "開啟" }, Caption.Background ? 1 : 0,
            value => Caption.Background = value == 1));
        menu.Appearance.Add(AppearanceMenu("底色形狀", new[] { "直角矩形", "圓角矩形", "水波" }, Caption.Wave ? 2 : Caption.Rounded ? 1 : 0,
            value => { Caption.Rounded = value != 0; Caption.Wave = value == 2; }));
        AddOpacity("底色透明度", backOpacity, value => backOpacity = value);
        AddOpacity("歌詞透明度", textOpacity, value => textOpacity = value);
        rowsMenu = AppearanceMenu("歌詞行數", new[] { "單行", "三行", "五行" },
            Array.IndexOf(SyncedLyrics.RowChoices, syncedLyrics.RowCount), value =>
        {
            syncedLyrics.RowCount = SyncedLyrics.RowChoices[value];
            ClearFrame();
            UpdateSyncedFrame();
        });
        menu.Appearance.Add(rowsMenu);
        alignmentMenu = AppearanceMenu("歌詞對齊", new[] { "靠左", "置中" }, syncedLyrics.Centered ? 1 : 0, value =>
        {
            syncedLyrics.Centered = value == 1;
            ClearFrame();
            UpdateSyncedFrame();
        });
        menu.Appearance.Add(alignmentMenu);
        // 0 off, 1 only with real word timing, 2 also estimate from line length.
        var karaoke = AppearanceMenu("KTV 逐字高亮", new[] { "關閉", "只用逐字時間", "含估算" }, KaraokeMode, value =>
        {
            syncedLyrics.Karaoke = value != 0;
            syncedLyrics.EstimateKaraoke = value == 2;
            ClearFrame();
            UpdateSyncedFrame();
        });
        karaoke.ToolTipText = "「含估算」每行都會動，沒有逐字時間的句子依整句長度估算；「只用逐字時間」只在有每個字的時間時跑高亮。";
        menu.Appearance.Add(karaoke);
        var browsers = new ToolStripMenuItem("讀取瀏覽器播放") { Checked = syncedLyrics.IncludeBrowsers, CheckOnClick = true,
            ToolTipText = "也跟隨瀏覽器分頁中的 YouTube Music 等播放。一般影片也可能被當成歌曲查詢歌詞。" };
        browsers.Click += delegate
        {
            syncedLyrics.IncludeBrowsers = browsers.Checked;
            SaveAppearance();
            syncedLyrics.Resync();
            UpdateOverlay();
        };
        menu.Players.Add(browsers);
        menu.Players.Add(AppearanceMenu("跟隨播放器", new[] { "自動", "Spotify", "YT Music", "鎖定目前" },
            syncedLyrics.PlayerMode, value => UpdateOverlay(), value =>
            {
                if (syncedLyrics.SetPlayerMode(value)) return true;
                Hint("播放器", "請先播放歌曲再鎖定");
                return false;
            }));
        var videos = new ToolStripMenuItem("影片播放時自動隱藏") { Checked = syncedLyrics.HideDuringVideo, CheckOnClick = true,
            ToolTipText = "瀏覽器正在播放影片（例如 YouTube）時暫時隱藏歌詞，影片暫停後自動恢復。" };
        videos.Click += delegate
        {
            syncedLyrics.HideDuringVideo = videos.Checked;
            SaveAppearance();
            UpdateSyncedFrame();
        };
        menu.Players.Add(videos);
        menu.Lyrics.Add(AppearanceMenu("歌詞來源", SyncedLyrics.Providers, syncedLyrics.Provider, value =>
        {
            syncedLyrics.Provider = value;
            syncedLyrics.ReloadLyrics();
            UpdateOverlay();
        }));
        if (syncedLyrics.Translation != SyncedLyrics.OriginalOnly) lastTranslation = syncedLyrics.Translation;
        translationMenu = AppearanceMenu("繁中翻譯", new[] { "關閉", "僅現成譯文", "含線上翻譯" },
            syncedLyrics.Translation, value =>
            {
                syncedLyrics.Translation = value;
                if (value != SyncedLyrics.OriginalOnly) lastTranslation = value;
                syncedLyrics.ReloadLyrics();
                UpdateOverlay();
            }, value => value != SyncedLyrics.OnlineTranslation ||
                MessageBox.Show("缺少譯文時，會把線上歌詞送到 Google 翻譯。匯入的 LRC 不會送出。要開啟嗎？",
                    "線上翻譯", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes);
        menu.Lyrics.Add(translationMenu);
        var reading = new ToolStripMenuItem("日韓羅馬拼音")
            { Checked = syncedLyrics.Romanize, CheckOnClick = true };
        reading.Click += delegate
        {
            syncedLyrics.Romanize = reading.Checked;
            SaveAppearance();
            syncedLyrics.PrepareReading();
            UpdateSyncedFrame();
        };
        menu.Lyrics.Add(reading);
        var language = new ToolStripMenuItem("智慧多語顯示")
            { Checked = syncedLyrics.SmartLanguage, CheckOnClick = true };
        language.Click += delegate
        {
            syncedLyrics.SmartLanguage = language.Checked;
            syncedLyrics.RefreshLanguage();
            RefreshPresentation();
        };
        menu.Lyrics.Add(language);
        var quality = new ToolStripMenuItem("依品質選版")
            { Checked = syncedLyrics.QualitySelection, CheckOnClick = true };
        quality.Click += delegate
        {
            syncedLyrics.QualitySelection = quality.Checked;
            SaveAppearance();
            syncedLyrics.ResetSelectionCache();
        };
        menu.Lyrics.Add(quality);
        menu.SettingsModel.DropDownItems.Add("使用說明", null, delegate { ShowHelp(); });
        menu.Resync.Click += delegate { ResyncLyrics(); };
        menu.Quit.Click += delegate { Close(); };
        menu.Opening += delegate
        {
            toggle.Text = Visible ? "隱藏浮窗" : "顯示浮窗";
            UpdateTrayStatus();
        };
        using (var iconStream = typeof(Overlay).Assembly.GetManifestResourceStream("SpotifyLyricsOverlay.ico"))
            trayIcon = new Icon(iconStream, SystemInformation.SmallIconSize);
        gameIcon = BadgedIcon(trayIcon);
        tray = new NotifyIcon
        {
            Icon = Shortcuts.GameMode ? gameIcon : trayIcon, Text = "Spotify 歌詞浮窗",
            Visible = true,
        };
        updates = new DesktopUpdates(tray, menu, Close);
        tray.DoubleClick += delegate { ToggleVisibility(); };
        Shown += delegate
        {
            if (testSource != IntPtr.Zero) { UpdateOverlay(); return; }
            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
                networkHook = true;
            }
            catch (System.Net.NetworkInformation.NetworkInformationException) { }
            string root = SyncedLyrics.StoreRoot;
            Task.Run(() => SyncedLyrics.MaintainCache(root));
            string failed = Shortcuts.Start();
            RefreshEditCommands();
            if (failed.Length > 0) Hint("快捷鍵未啟用", failed + "。請在設定 → 快捷鍵更改。");
            UpdateOverlay();
            // Read before reporting healthy: the updater removes its stage afterwards.
            bool updated = UpdateWorker.IsChild(args) && args[0] == "--update-ready";
            bool rolledBack = UpdateWorker.IsChild(args) && args[0] == "--update-failed";
            // Before reporting healthy, so the updater only finishes after the mark is gone.
            UpdateWorker.ClearDownloadMark(args);
            UpdateWorker.SignalReady(args);
            UpdateWorker.ScheduleCleanup();
            if (updated) updates.AnnounceUpdate();
            updates.Start(rolledBack);
        };
        timer.Interval = 150;
        if (testSource == IntPtr.Zero) LoadCard();
        timer.Tick += delegate { UpdateOverlay(); };
        animation.Interval = 64; // Watchdog for a stalled compositor.
        animation.Tick += delegate
        {
            if (Stopwatch.GetTimestamp() - lastDraw >= Stopwatch.Frequency / 20) DrawFrame();
        };
        syncedLyrics.Changed += UpdateSyncedFrame;
        if (testSource == IntPtr.Zero) syncedLyrics.MediaWake = UpdateOverlay;
        timer.Start();
    }

    // The tray delegates to the same selection handler used by the settings page.
    private void AddOpacity(string title, int initial, Action<int> change)
    {
        var options = menu.OpacityMenu.DropDownItems;
        options.Add(new TrayMenu.SectionCaption(title));
        var choices = new System.Collections.Generic.List<ToolStripMenuItem>();
        var model = AppearanceMenu(title, Array.ConvertAll(TextOpacities, p => p + "%"), initial, index =>
        {
            change(index);
            for (int i = 0; i < choices.Count; i++)
                choices[i].Checked = i == index;
        });
        foreach (ToolStripMenuItem item in model.DropDownItems)
        {
            var choice = item;
            choices.Add(new ToolStripMenuItem(choice.Text, null, delegate { choice.PerformClick(); })
                { Checked = choice.Checked });
        }
        menu.Appearance.Add(model);
        options.AddRange(choices.ToArray());
    }

    private ToolStripMenuItem AppearanceMenu(string label, string[] values, int selected, Action<int> select,
        Func<int, bool> confirm = null)
    {
        var menu = new ToolStripMenuItem(label);
        for (int i = 0; i < values.Length; i++)
        {
            int value = i;
            var item = new ToolStripMenuItem(values[i]) { Checked = value == selected };
            item.Click += delegate
            {
                if (item.Checked || (confirm != null && !confirm(value))) return;
                foreach (ToolStripMenuItem choice in menu.DropDownItems) choice.Checked = choice == item;
                select(value);
                SaveAppearance();
                if (shownFrame != null) DrawFrame();
            };
            menu.DropDownItems.Add(item);
        }
        return menu;
    }

    // Defaults for settings the user has never saved. The lyric engine keeps
    // its own neutral defaults for tests and library use.
    internal static void ApplyDefaults(SyncedLyrics engine)
    {
        engine.Translation = SyncedLyrics.ExistingTranslation;
        engine.Karaoke = true;
        engine.EstimateKaraoke = true;
    }

    private int KaraokeMode
    {
        get { return !syncedLyrics.Karaoke ? 0 : syncedLyrics.EstimateKaraoke ? 2 : 1; }
    }

    private void LoadSettings()
    {
        if (testSource != IntPtr.Zero) return;
        ApplyDefaults(syncedLyrics);
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
            {
                EnableStartupOnce();
                if (key == null) return;
                Shortcuts.Load(key);
                Motion = Math.Max(0, Math.Min(3, key.GetValue("Motion") as int? ?? 0));
                Intensity = Math.Max(0, Math.Min(2, key.GetValue("MotionIntensity") as int? ?? 1));
                DimOnHover = (key.GetValue("DimOnHover") as int? ?? 0) != 0;
                AdaptiveGame = (key.GetValue("AdaptiveGame") as int? ?? 1) != 0;
                syncedLyrics.CleanMode = Math.Max(0, Math.Min(3, key.GetValue("CleanMode") as int? ?? 0));
                FrameLimit = Math.Max(0, Math.Min(Limits.Length - 1, key.GetValue("MotionLimit") as int? ?? 0));
                UiTheme.Load(key);
                var spacing = key.GetValue("LineSpacing") as byte[];
                if (spacing != null && spacing.Length == 3)
                    for (int i = 0; i < 3; i++) if (spacing[i] <= 2) syncedLyrics.Spacing[i] = spacing[i];
                var choices = key.GetValue("Presentation") as byte[];
                if (choices != null && choices.Length == syncedLyrics.Presentation.Length)
                    for (int i = 0; i < choices.Length; i++)
                        if (choices[i] < SyncedLyrics.Choices[i]) syncedLyrics.Presentation[i] = choices[i];
                object storedSize = key.GetValue("TextSize", 1);
                int size = storedSize is int ? (int)storedSize : 1;
                if (size >= 0 && size < TextScales.Length) textSize = size;
                int shadow = key.GetValue("ShadowStyle") as int? ?? 1;
                if (shadow >= 0 && shadow <= 2) shadowStyle = shadow;
                Caption.Stroke = object.Equals(key.GetValue("CaptionStroke"), 1);
                Caption.Background = object.Equals(key.GetValue("CaptionBackground"), 1);
                Caption.Rounded = object.Equals(key.GetValue("CaptionRounded"), 1);
                Caption.Wave = Caption.Rounded && object.Equals(key.GetValue("CaptionWave"), 1);
                Caption.Back = CaptionInk.Read(key, "CaptionBack", Caption.Back);
                Caption.Outline = CaptionInk.Read(key, "CaptionOutline", Caption.Outline);
                CustomText = CaptionInk.Read(key, "CustomText", CustomText);
                int color = key.GetValue("TextColor") as int? ?? 0;
                if (color >= 0 && color <= TextColors.Length) textColor = color;
                textOpacity = OpacityIndex(key.GetValue("TextOpacity"));
                backOpacity = OpacityIndex(key.GetValue("BackgroundOpacity"));
                // 1, 3 or 5. Older versions read anything other than 1 as three rows.
                syncedLyrics.RowCount = key.GetValue("LyricRows") as int? ?? 3;
                // KaraokeMode: 0 off, 1 timed only, 2 with estimates. Without it, the
                // older Karaoke value only says on or off, and on means estimates.
                int mode = key.GetValue("KaraokeMode") as int? ??
                    (object.Equals(key.GetValue("Karaoke"), 0) ? 0 : 2);
                syncedLyrics.Karaoke = mode != 0;
                syncedLyrics.EstimateKaraoke = mode != 1;
                syncedLyrics.Centered = !object.Equals(key.GetValue("LyricAlignment"), 0);
                syncedLyrics.IncludeBrowsers = object.Equals(key.GetValue("IncludeBrowsers"), 1);
                syncedLyrics.HideDuringVideo = object.Equals(key.GetValue("HideDuringVideo"), 1);
                int playerMode = key.GetValue("PlayerMode") as int? ?? 0;
                syncedLyrics.PlayerMode = playerMode == 1 || playerMode == 2 ? playerMode : 0;
                syncedLyrics.SourceOrder = SyncedLyrics.ParseOrder(key.GetValue("SourceOrder") as string);
                int provider = key.GetValue("LyricProvider") as int? ?? 0;
                syncedLyrics.SmartLanguage = object.Equals(key.GetValue("SmartLanguage"), 1);
                syncedLyrics.QualitySelection = object.Equals(key.GetValue("QualitySelection"), 1);
                syncedLyrics.Romanize = object.Equals(key.GetValue("Romanize"), 1);
                int translation = key.GetValue("Translation") as int? ?? SyncedLyrics.ExistingTranslation;
                if (provider >= 0 && provider < SyncedLyrics.Providers.Length) syncedLyrics.Provider = provider;
                if (translation >= 0 && translation <= SyncedLyrics.OnlineTranslation) syncedLyrics.Translation = translation;
                var saved = key.GetValue("Position") as string;
                if (saved == null) return;
                string[] coordinates = saved.Split(',');
                int left, top;
                if ((coordinates.Length != 2 && coordinates.Length != 4) || !int.TryParse(coordinates[0], out left) ||
                    !int.TryParse(coordinates[1], out top)) return;
                var location = new Point(left, top);
                Rectangle work = Screen.FromPoint(location).WorkingArea;
                Size restoredSize = Size;
                int width, height;
                if (coordinates.Length == 4 && int.TryParse(coordinates[2], out width) && int.TryParse(coordinates[3], out height))
                {
                    restoredSize = new Size(
                        Math.Max(MinimumSize.Width, Math.Min(width, work.Width)),
                        Math.Max(MinimumSize.Height, Math.Min(height, work.Height)));
                }
                Bounds = new Rectangle(ClampLocation(location, restoredSize, work), restoredSize);
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        catch (System.IO.IOException) { }
    }

    // Start with Windows by default, but only on the very first run. Existing
    // installs and a later "off" in the menu are never overridden.
    private void EnableStartupOnce()
    {
        try
        {
            bool firstRun;
            using (var existing = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey)) firstRun = existing == null;
            if (firstRun) UpdateWorker.SetStartup(true);
            else UpdateWorker.RepairStartup(UpdateWorker.Executable, System.IO.File.Exists);
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                if (key != null) key.SetValue("StartupDefault", 1);
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        catch (System.IO.IOException) { }
        catch (System.IO.InvalidDataException) { }
    }

    internal void SaveAppearance()
    {
        if (testSource != IntPtr.Zero) return;
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                if (key == null) return;
                UiTheme.Save(key);
                key.SetValue("Motion", Motion);
                key.SetValue("MotionIntensity", Intensity);
                key.SetValue("MotionLimit", FrameLimit);
                key.SetValue("CleanMode", syncedLyrics.CleanMode);
                key.SetValue("DimOnHover", DimOnHover ? 1 : 0);
                key.SetValue("AdaptiveGame", AdaptiveGame ? 1 : 0);
                key.SetValue("LineSpacing", Array.ConvertAll(syncedLyrics.Spacing, x => (byte)x));
                key.SetValue("Presentation", Array.ConvertAll(syncedLyrics.Presentation, x => (byte)x));
                key.SetValue("LyricRows", syncedLyrics.RowCount);
                key.SetValue("KaraokeMode", KaraokeMode);
                key.SetValue("Karaoke", KaraokeMode == 0 ? 0 : 1);
                key.SetValue("LyricAlignment", syncedLyrics.Centered ? 1 : 0);
                key.SetValue("IncludeBrowsers", syncedLyrics.IncludeBrowsers ? 1 : 0);
                key.SetValue("HideDuringVideo", syncedLyrics.HideDuringVideo ? 1 : 0);
                key.SetValue("PlayerMode", syncedLyrics.PlayerMode == 3 ? 0 : syncedLyrics.PlayerMode);
                key.SetValue("SourceOrder", string.Join("", syncedLyrics.SourceOrder));
                key.SetValue("LyricProvider", syncedLyrics.Provider);
                key.SetValue("Translation", syncedLyrics.Translation);
                key.SetValue("SmartLanguage", syncedLyrics.SmartLanguage ? 1 : 0);
                key.SetValue("QualitySelection", syncedLyrics.QualitySelection ? 1 : 0);
                key.SetValue("Romanize", syncedLyrics.Romanize ? 1 : 0);
                key.SetValue("TextSize", textSize);
                key.SetValue("ShadowStyle", shadowStyle);
                key.SetValue("TextColor", textColor);
                key.SetValue("CaptionStroke", Caption.Stroke ? 1 : 0);
                key.SetValue("CaptionBackground", Caption.Background ? 1 : 0);
                key.SetValue("CaptionRounded", Caption.Rounded ? 1 : 0);
                key.SetValue("CaptionWave", Caption.Wave ? 1 : 0);
                key.SetValue("CaptionBack", Caption.Back.ToString());
                key.SetValue("CaptionOutline", Caption.Outline.ToString());
                key.SetValue("CustomText", CustomText.ToString());
                key.SetValue("TextOpacity", TextOpacities[textOpacity]);
                key.SetValue("BackgroundOpacity", TextOpacities[backOpacity]);
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        catch (System.IO.IOException) { }
    }

    internal static Point ClampLocation(Point location, Size windowSize, Rectangle work)
    {
        return new Point(
            Math.Max(work.Left, Math.Min(location.X, work.Right - windowSize.Width)),
            Math.Max(work.Top, Math.Min(location.Y, work.Bottom - windowSize.Height)));
    }

    private void SavePosition()
    {
        if (testSource != IntPtr.Zero) return;
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                if (key != null) key.SetValue("Position", string.Join(",", Left, Top, Width, Height));
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        catch (System.IO.IOException) { }
    }

    private bool SetMouseHook(bool enable)
    {
        mousePressed = false;
        if (enable)
        {
            if (mouseHook == IntPtr.Zero)
                mouseHook = Native.SetWindowsHookEx(14, mouseCallback, Native.GetModuleHandle(null), 0);
            return mouseHook != IntPtr.Zero;
        }
        if (mouseHook != IntPtr.Zero && Native.UnhookWindowsHookEx(mouseHook)) mouseHook = IntPtr.Zero;
        return mouseHook == IntPtr.Zero;
    }

    private void SaveShortcuts()
    {
        if (testSource != IntPtr.Zero) return;
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
                Shortcuts.Save(key);
            return;
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        catch (System.IO.IOException) { }
        Hint("無法儲存快捷鍵", "變更僅在本次執行有效。");
    }

    internal string ChangeShortcut(int action, int value)
    {
        string error = Shortcuts.Change(action, value);
        if (error != null) return error;
        if (action == ShortcutMap.Edit) { mousePressed = false; editGeneration++; }
        SaveShortcuts();
        RefreshEditCommands();
        return null;
    }

    private void RefreshEditCommands()
    {
        RefreshCardInput();
        menu.GameMode.Checked = Shortcuts.ManualGameMode;
        menu.GameMode.ToolTipText = Shortcuts.Describe(ShortcutMap.Game);
        if (tray != null) tray.Icon = Shortcuts.GameMode ? gameIcon : trayIcon;
        menu.LockEdit.Checked = Shortcuts.Locked;
        menu.MoveLyrics.Enabled = !Shortcuts.Locked;
        menu.MoveLyrics.ToolTipText = Shortcuts.Describe(ShortcutMap.Edit);
        menu.LockEdit.ToolTipText = Shortcuts.Describe(ShortcutMap.Lock);
        menu.OverlayControls.DropDownItems[1].ToolTipText = Shortcuts.Describe(5);
        menu.OverlayControls.DropDownItems[2].ToolTipText = Shortcuts.Describe(6);
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    private static Icon BadgedIcon(Icon original)
    {
        using (var image = original.ToBitmap())
        {
            using (var g = Graphics.FromImage(image))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                float d = image.Width * 0.58f, x = image.Width - d;
                g.FillEllipse(Brushes.Black, x, 0, d, d);
                g.FillEllipse(Brushes.Gold, x + 1, 1, d - 2, d - 2);
            }
            IntPtr handle = image.GetHicon();
            try { using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    internal void ToggleGameMode()
    {
        mousePressed = false;
        editGeneration++;
        if (!Shortcuts.SetGameMode(!Shortcuts.ManualGameMode))
            Hint("遊戲模式已關閉", "無法恢復滑鼠編輯，請重新指定快捷鍵。");
        SaveShortcuts();
        RefreshEditCommands();
        if (settingsWindow != null && !settingsWindow.IsDisposed) settingsWindow.RefreshLock();
    }

    internal void ToggleEditLock()
    {
        mousePressed = false;
        editGeneration++;
        if (!Shortcuts.SetLocked(!Shortcuts.Locked))
            Hint("已解鎖", "調整快捷鍵無法啟用，請在設定中重新指定。");
        if (Shortcuts.Locked && activeGuide != null) activeGuide.DialogResult = DialogResult.Cancel;
        SaveShortcuts();
        RefreshEditCommands();
        if (settingsWindow != null && !settingsWindow.IsDisposed) settingsWindow.RefreshLock();
    }

    private IntPtr HandleMouseHook(int code, IntPtr message, IntPtr data)
    {
        int key = Shortcuts.MouseKey;
        if (code >= 0 && key != 0)
        {
            int msg = message.ToInt32();
            int side = msg == 0x20b || msg == 0x20c ? Marshal.ReadInt32(data, 8) >> 16 : 0;
            if (ShortcutMap.Matches(key, msg, side, false))
            {
                mousePressed = false;
                if (Visible && !adjusting && !lyricHitArea.IsEmpty)
                {
                    var cursor = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
                    mousePressed = Shortcuts.CanPress(cursor, lyricHitArea, DesktopUpdates.ForegroundIsFullscreen);
                    if (mousePressed) return new IntPtr(1);
                }
            }
            if (mousePressed && ShortcutMap.Matches(key, msg, side, true))
            {
                mousePressed = false;
                if (Visible && IsHandleCreated && !IsDisposed && !DesktopUpdates.ForegroundIsFullscreen())
                {
                    int generation = editGeneration;
                    BeginInvoke(new Action(delegate
                    {
                        if (Visible && generation == editGeneration && !DesktopUpdates.ForegroundIsFullscreen()) PlaceOverlay();
                    }));
                    return new IntPtr(1);
                }
            }
        }
        return Native.CallNextHookEx(mouseHook, code, message, data);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            const int layered = 0x80000, clickThrough = 0x20, noActivate = 0x08000000;
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= layered | clickThrough | noActivate;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        if (Shortcuts != null)
        {
            string failed = Shortcuts.RestoreKeyboard();
            if (failed.Length != 0) Hint("快捷鍵未恢復", failed + "。請在設定 → 快捷鍵確認。");
        }
        LyricsFrame.Present(Handle, ClientSize, null);
        retryFrame = shownFrame != null;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == RefreshMessage)
        {
            System.Threading.Interlocked.Exchange(ref waitingForRefresh, 0);
            if (!IsDisposed && animation.Enabled)
            {
                // The watchdog or a late translation may have just painted this refresh.
                if (Stopwatch.GetTimestamp() - lastDraw < Stopwatch.Frequency / 1000) FollowRefresh();
                else DrawFrame();
            }
            return;
        }
        if (message.Msg == 0x0312)
        {
            int action = Shortcuts.ActionFor(message.WParam.ToInt32());
            if (action == ShortcutMap.Game && Shortcuts.ProfileKey != 0)
            {
                int pid;
                GetWindowThreadProcessId(GetForegroundWindow(), out pid);
                int data = message.LParam.ToInt32();
                if (pid == previousPid && pid != 0 && Shortcuts.ProfileKey == (((data & 15) << 8) | ((data >> 16) & 255)))
                {
                    if (!Shortcuts.ToggleProfileMode()) Hint("遊戲模式", "無法恢復滑鼠編輯。");
                    mousePressed = false;
                    editGeneration++;
                    RefreshEditCommands();
                }
                else { nextProfile = 0; CheckProfile(); }
            }
            else HandleHotkey(action);
        }
        base.WndProc(ref message);
        const int displayChange = 0x007e, compositionChange = 0x031e, powerBroadcast = 0x0218;
        bool resume = message.Msg == powerBroadcast && (message.WParam.ToInt64() == 18 || message.WParam.ToInt64() == 7);
        bool reposition = message.Msg == displayChange || message.Msg == 0x02e0 || resume;
        if (reposition || message.Msg == compositionChange)
        {
            // The layered surface can be lost without a change to the current lyric.
            retryFrame = shownFrame != null;
            if (resume) syncedLyrics.Resync();
            if (reposition && !adjusting && IsHandleCreated && !IsDisposed && !Disposing)
            {
                Rectangle work = Screen.FromRectangle(Bounds).WorkingArea;
                Size fit = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
                if (fit.Width > 0 && fit.Height > 0)
                {
                    bool resized = fit != Size;
                    Bounds = new Rectangle(ClampLocation(Location, fit, work), fit);
                    if (resized || message.Msg == 0x02e0) ClearFrame();
                }
                UpdateOverlay();
            }
        }
    }

    internal string LastMediaHotkey { get; private set; }
    private int mediaSequence;
#if ISOLATED_TESTS
    internal Func<int, Task<bool>> TestMediaCommand { get; set; }
#endif

    private async void HandleHotkey(int id)
    {
        if (id == ShortcutMap.Game) { ToggleGameMode(); return; }
        if (id == ShortcutMap.Lock) { ToggleEditLock(); return; }
        if (id == ShortcutMap.Edit) { PlaceOverlay(); return; }
        if (id == 1) { ToggleVisibility(); return; }
        if (id == 5) { ShiftLyrics(SyncedLyrics.OffsetStep); return; }
        if (id == 6) { ShiftLyrics(-SyncedLyrics.OffsetStep); return; }
        if (id < 2 || id > 4) return;
        int command = id == 2 ? SyncedLyrics.PreviousTrack : id == 3 ? SyncedLyrics.TogglePlayback : SyncedLyrics.NextTrack;
        int sequence = ++mediaSequence;
        string label = DateTime.Now.ToString("HH:mm:ss") + " " + ShortcutMap.Titles[id] + " · ";
        LastMediaHotkey = label + "已收到，等待播放器";
#if ISOLATED_TESTS
        bool sent = await (TestMediaCommand ?? syncedLyrics.SendCommand)(command);
#else
        bool sent = await syncedLyrics.SendCommand(command);
#endif
        if (sequence == mediaSequence)
            LastMediaHotkey = label + (sent ? "播放器已接受" : "未確認執行，請檢查播放器");
        if (!IsDisposed) UpdateOverlay();
    }

    private void ShowHelp()
    {
        using (var help = new HelpDialog(Shortcuts)) help.ShowDialog();
    }

    // delta 0 resets this song. Positive shows the lyrics earlier.
    internal void ShiftLyrics(double delta)
    {
        if (!syncedLyrics.HasTrack) { Hint("歌詞時間", "請先播放歌曲。"); return; }
        double value = delta == 0 ? syncedLyrics.ResetOffset() : syncedLyrics.AdjustOffset(delta);
        Hint("歌詞時間", DescribeOffset(value));
    }

    internal static string DescribeOffset(double value)
    {
        if (Math.Abs(value) < 0.05) return "已回到原本的時間";
        return (value > 0 ? "這首歌的歌詞提早 " : "這首歌的歌詞延後 ") +
            Math.Abs(value).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " 秒";
    }

    private SettingsWindow settingsWindow;

    // One settings window at a time; a second request brings it to the front.
    internal SettingsWindow OpenSettings()
    {
        if (settingsWindow == null || settingsWindow.IsDisposed)
        {
            settingsWindow = new SettingsWindow(menu, this, syncedLyrics);
            settingsWindow.FormClosed += delegate { settingsWindow = null; };
        }
        if (testSource == IntPtr.Zero || !settingsWindow.Visible) settingsWindow.Show();
        if (settingsWindow.WindowState == FormWindowState.Minimized) settingsWindow.WindowState = FormWindowState.Normal;
        settingsWindow.Activate();
        return settingsWindow;
    }

    internal void ToggleOverlay() { ToggleVisibility(); }

    // A still preview with the current size, shadow, colour and opacity.
    internal bool LightPreview
    {
        get
        {
            var ink = CurrentStyle().Text;
            return !Caption.Background && CaptionInk.ColorOf(ink.Left).GetBrightness() +
                CaptionInk.ColorOf(ink.Right).GetBrightness() < 0.85f;
        }
    }

    internal Bitmap PreviewImage(Size size, Color background, bool compact = false)
    {
        float scale = TextScales[textSize];
        // Fit once at the largest size, then shrink the entire measured layout.
        // Otherwise three or five rows can hit the same height cap at all sizes.
        float largest = TextScales[TextScales.Length - 1];
        Bitmap frame = compact ? syncedLyrics.RenderMiniature(size, largest) :
            syncedLyrics.HasLyrics && syncedLyrics.LineIndex != SyncedLyrics.Hidden ? syncedLyrics.Render(size, largest) : null;
        if (frame == null) frame = syncedLyrics.RenderPreview(size, largest);
        using (frame)
            return LyricsFrame.Compose(frame, size, scale, shadowStyle == 1, 0xffffff, TextOpacities[textOpacity],
                background, syncedLyrics.Centered, CurrentStyle(), scale / largest);
    }

    internal void NextLyricVersion()
    {
        if (!syncedLyrics.HasTrack) { Hint("換一個歌詞版本", "請先播放歌曲。"); return; }
        if (!syncedLyrics.NextVersion()) { Hint("換一個歌詞版本", "這首歌使用你匯入的 LRC，不會換成線上版本。"); return; }
        Hint("換一個歌詞版本", "正在換成下一個版本，用完會回到第一個。");
        ClearFrame();
        UpdateOverlay();
    }

    internal void SearchLyrics()
    {
        if (!syncedLyrics.HasTrack) { Hint("手動搜尋歌詞", "請先播放歌曲。"); return; }
        string[] terms = syncedLyrics.SearchTerms();
        using (var dialog = new SearchDialog(terms[0], terms[1], syncedLyrics.Title, syncedLyrics.Artist))
        {
            if (dialog.ShowDialog() != DialogResult.OK) return;
            ApplySearch(dialog.Restore ? "" : dialog.SongTitle, dialog.Restore ? "" : dialog.SongArtist);
        }
    }

    internal void ApplySearch(string title, string artist)
    {
        if (!syncedLyrics.SetSearch(title, artist)) return;
        Hint("手動搜尋歌詞", title.Length == 0 ? "已恢復用播放器的歌名和歌手搜尋。" :
            "正在用「" + title + (artist.Length > 0 ? " － " + artist : "") + "」搜尋，這首歌之後都會用這個。");
        ClearFrame();
        UpdateOverlay();
    }

    private void Hint(string title, string text)
    {
        if (testSource != IntPtr.Zero) { LastHint = text; return; }
        tray.ShowBalloonTip(2000, title, text, ToolTipIcon.None);
    }

    internal string LastHint { get; private set; }

    private void ToggleVisibility()
    {
        if (Visible)
        {
            Hide();
            if (CardEnabled && CardFollowsLyrics) RefreshCard();
            ClearFrame();
            UpdateSyncedFrame();
        }
        else { Show(); UpdateOverlay(); }
    }

    internal bool HasVisibleLyrics { get { return Visible && hasFrame && !lyricHitArea.IsEmpty; } }
    internal int SlideDirection { get { return previousFrame == null ? 0 : slideDirection; } }

    internal void ResyncLyrics()
    {
        syncedLyrics.Resync();
        if (!Visible) Show();
        ClearFrame();
        UpdateOverlay();
    }

    private void NetworkChanged(object sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable || !IsHandleCreated || IsDisposed) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || !networkHook) return;
                syncedLyrics.NetworkRestored();
                UpdateOverlay();
            }));
        }
        catch (InvalidOperationException) { }
    }

    internal void RefreshCountdown()
    {
        // Tick updates the dots without invalidating an unrelated lyric transition.
        SaveAppearance();
        UpdateOverlay();
    }

    internal void RefreshPresentation()
    {
        SaveAppearance();
        shownSyncedTrack = null;
        shownDots = -1;
        UpdateOverlay();
    }

    private void UpdateOverlay()
    {
        if (IsDisposed) return;
        if (Visible && !adjusting || CardEnabled || WatchGames) CheckProfile();
        if (WatchGames && (!Visible || adjusting)) timer.Interval = 200;
        if (CardEnabled)
        {
            if (!Visible || adjusting)
            {
                if (testSource == IntPtr.Zero) syncedLyrics.Refresh();
                timer.Interval = 250;
            }
            RefreshCard();
        }
        if (!Visible || adjusting) return;
        SampleLoad();
        if (testSource == IntPtr.Zero) syncedLyrics.Refresh();
        var now = DateTimeOffset.UtcNow;
        int delay = syncedLyrics.Tick(now);
        UpdateSyncedFrame();
        if (fadeTarget != 0 && shownFrame != null && shownFrame.Tag is KaraokeMask)
        {
            // Media reads remain throttled independently. Reuse the glyphs
            // and only present a new surface when the highlight has actually moved.
            // Active transitions already sample the playback clock on compositor ticks.
            if (!animation.Enabled && syncedLyrics.AdvanceHighlight(shownFrame, now)) DrawFrame();
            if (!animation.Enabled && !((KaraokeMask)shownFrame.Tag).Complete)
            {
                delay = Math.Min(delay, syncedLyrics.HighlightDelay((KaraokeMask)shownFrame.Tag, now, Shortcuts.GameMode || gameLoad.Cap(0) != 0));
            }
        }
        UpdateHover();
        int wake = syncedLyrics.WakeDelay(delay, now);
        if (DimOnHover && hasFrame) wake = Math.Min(wake, 100);
        if (CardEnabled) wake = Math.Min(wake, 250);
        timer.Interval = WatchGames ? Math.Min(wake, 200) : wake;
    }

    internal void ImportLyrics()
    {
        if (!syncedLyrics.HasTrack)
        {
            MessageBox.Show("請先在 Spotify 或 YouTube Music 播放要匯入歌詞的歌曲。", "匯入歌詞", MessageBoxButtons.OK);
            return;
        }
        string track = syncedLyrics.TrackKey;
        using (var dialog = new OpenFileDialog { Title = "選擇這首歌的時間戳歌詞", Filter = "LRC 歌詞 (*.lrc)|*.lrc" })
        {
            if (dialog.ShowDialog() != DialogResult.OK) return;
            if (!syncedLyrics.Import(track, dialog.FileName))
                MessageBox.Show("無法讀取這個 LRC，或播放中的歌曲已切換。請選擇含時間戳的歌詞檔。", "匯入歌詞",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void ClearFrame()
    {
        animation.Stop();
        hover = new HoverFade();
        fade.Reset();
        fadeTarget = 0;
        ReplaceFrame(null, 0);
        lyricHitArea = Rectangle.Empty;
        shownSyncedLine = SyncedLyrics.Hidden;
        retryFrame = false;
        if (hasFrame && LyricsFrame.Present(Handle, ClientSize, null)) hasFrame = false;
    }

    private void UpdateTrayStatus()
    {
        if (!Visible) { menu.SetStatus(null, null, "浮窗已隱藏"); return; }
        string status = retryFrame && syncedLyrics.LineIndex != SyncedLyrics.Hidden
            ? "已載入歌詞，正在重新顯示字幕…" : syncedLyrics.Status;
        menu.SetStatus(syncedLyrics.Title, syncedLyrics.Artist, status);
    }

    private void UpdateSyncedFrame()
    {
        if (IsDisposed) return;
        if (menu.Visible) UpdateTrayStatus();
        if (!Visible || adjusting) return;
        bool newSong = shownTitle != syncedLyrics.Title || shownArtist != syncedLyrics.Artist;
        if (metrics != null && newSong) metrics.Switch();
        bool changedTrack = newSong || shownSyncedTrack != syncedLyrics.Lines;
        // While a video plays, present the lyrics as hidden so they fade out and back in.
        int line = syncedLyrics.Suppressed ? SyncedLyrics.Hidden : syncedLyrics.LineIndex;
        int dots = syncedLyrics.Suppressed ? 0 : syncedLyrics.Countdown;
        if (shownDots == dots && !changedTrack && line == shownSyncedLine && shownTranslation == (HideTranslation ? null : syncedLyrics.CurrentTranslation) &&
            shownReading == (HideReading ? null : syncedLyrics.CurrentReading) && (HideReading || shownReadingEnds == syncedLyrics.CurrentReadingEnds) &&
            shownWords == syncedLyrics.CurrentWords)
        {
            if (retryFrame) DrawFrame();
            return;
        }

        long difference = (long)line - shownSyncedLine;
        bool adjacent = !changedTrack && line >= 0 && shownSyncedLine >= 0 &&
            Math.Abs(difference) == 1;
        bool refreshDuringSlide = !changedTrack && difference == 0 && previousFrame != null;
        bool switchesTitle = (line == SyncedLyrics.Intro && shownSyncedLine >= 0) ||
            (line >= 0 && shownSyncedLine == SyncedLyrics.Intro);
        bool leavingDots = shownDots > 0 && line >= 0;
        shownDots = dots;
        shownTitle = syncedLyrics.Title;
        shownArtist = syncedLyrics.Artist;
        shownSyncedTrack = syncedLyrics.Lines;
        shownSyncedLine = line;
        shownTranslation = HideTranslation ? null : syncedLyrics.CurrentTranslation;
        shownReading = HideReading ? null : syncedLyrics.CurrentReading;
        shownReadingEnds = syncedLyrics.CurrentReadingEnds;
        shownWords = syncedLyrics.CurrentWords;
        Bitmap frame = line == SyncedLyrics.Hidden && dots == 0 ? null : syncedLyrics.RenderForProfile(
            ClientSize, TextScales[activeProfile == null ? textSize : activeProfile[4]], ProfileRows, HideTranslation, HideReading,
            Styled && activeProfile[22] != 0 ? GameFonts[activeProfile[22]] : null, CurrentCenter);
        if (refreshDuringSlide && frame != null)
        {
            // A late translation or word timing update only changes the destination.
            shownFrame.Dispose();
            shownFrame = frame;
            DrawFrame();
            return;
        }
        // Crossfade masks without fading the whole window to black.
        // Only fade out when there is actually nothing to display.
        if (frame == null) StartFade(0, FadeOutMilliseconds);
        else
        {
            bool rapid = lastSongChange.IsRunning && lastSongChange.ElapsedMilliseconds < 700;
            if (newSong) lastSongChange.Restart();
            // Replace the destination in place when late lyrics arrive during a dissolve.
            if (!newSong && previousFrame != null && slideDirection == 0 && (switchesTitle || difference == 0))
            {
                shownFrame.Dispose();
                shownFrame = frame;
            }
            else
            {
                bool blend = ProfileRows == 1 || MotionMode == 1;
                // Dots already have full window opacity, so fade between the two masks.
                int dissolve = newSong ? (rapid ? 100 : 180) : leavingDots ? FadeInMilliseconds : switchesTitle ? 150 :
                    adjacent && blend ? (MotionMode == 1 ? 120 + Strength * 45 : 100) : 0;
                ReplaceFrame(frame, adjacent && !blend ? Math.Sign(difference) : 0, dissolve);
            }
            StartFade(255, changedTrack || switchesTitle ? TrackFadeMilliseconds : FadeInMilliseconds);
            // At t=0 a dissolve would only re-submit the already visible source.
            // Paint the first blended frame on the next compositor tick.
            if (hasFrame && !retryFrame && slideDirection == 0 && previousFrame != null &&
                slide.ElapsedMilliseconds == 0 && IsHandleCreated)
            {
                animation.Start();
                FollowRefresh();
                return;
            }
        }
        DrawFrame();
    }

    private void ReplaceFrame(Bitmap frame, int direction, int dissolve = 0)
    {
        if (dissolve > 0 && previousFrame != null && shownFrame != null && slide.IsRunning &&
            slide.Elapsed.TotalMilliseconds < transitionMs && ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            float progress = (float)Math.Min(1, slide.Elapsed.TotalMilliseconds / transitionMs);
            var visible = LyricsFrame.Snapshot(ClientSize, previousFrame, shownFrame, progress, slideDirection,
                CurrentCenter, MotionMode, Strength);
            shownFrame.Dispose();
            shownFrame = visible;
        }
        slide.Reset();
        if (previousFrame != null) previousFrame.Dispose();
        int speed = Styled ? activeProfile[21] : syncedLyrics.Presentation[6];
        transitionMs = (int)((dissolve > 0 ? dissolve : 260) * (speed == 0 ? 0.65 : speed == 2 ? 1.4 : 1));
        previousFrame = direction == 0 && dissolve == 0 ? null : shownFrame;
        if (previousFrame == null && shownFrame != null) shownFrame.Dispose();
        shownFrame = frame;
        slideDirection = direction;
        if (previousFrame != null) slide.Start();
    }

    private void StartFade(byte target, int milliseconds)
    {
        if (target == fadeTarget) return;
        fadeFrom = CurrentOpacity();
        fadeTarget = target;
        fadeDuration = milliseconds;
        fade.Restart();
    }

    private byte CurrentOpacity()
    {
        return fade.IsRunning ? LyricsFrame.FadeAlpha(fadeFrom, fadeTarget, fade.Elapsed.TotalMilliseconds / fadeDuration)
            : fadeTarget;
    }

    internal Action<long,long,long> FrameSample { get; set; }

    private void DrawFrame()
    {
        long started = Stopwatch.GetTimestamp();
        long allocated = FrameSample == null ? 0 : AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
        byte opacity = CurrentOpacity();
        if (opacity == fadeTarget) fade.Reset();
        if (opacity == 0 && fadeTarget == 0 && shownFrame != null)
        {
            ReplaceFrame(null, 0);
        }
        float progress = (float)Math.Min(1, slide.Elapsed.TotalMilliseconds / transitionMs);
        if (progress >= 1 && previousFrame != null)
        {
            slide.Reset();
            previousFrame.Dispose();
            previousFrame = null;
        }
        byte surfaceOpacity = hover.Apply(opacity, started);
        bool animate = fade.IsRunning || previousFrame != null || hover.Running;
        animation.Enabled = animate;
        System.Threading.Interlocked.Exchange(ref lastDraw, started);
        animationLimit = gameLoad.Cap(Limits[Styled ? activeProfile[12] : FrameLimit]);
        if (animate && IsHandleCreated) FollowRefresh();
        if (!Visible || (!hasFrame && shownFrame == null)) return;
        float scale = TextScales[activeProfile == null ? textSize : activeProfile[4]];
        Bitmap visibleFrame = opacity == 0 ? null : shownFrame;
        if ((previousFrame != null || hover.Running) && visibleFrame != null && fadeTarget != 0 && visibleFrame.Tag is KaraokeMask)
            syncedLyrics.AdvanceHighlight(visibleFrame, DateTimeOffset.UtcNow);
        // Apply hover after the normal fade, leaving both saved opacity settings intact.
        retryFrame = !LyricsFrame.Present(Handle, ClientSize, visibleFrame, previousFrame, progress, slideDirection,
            scale, CurrentShadow == 1, true, surfaceOpacity, CurrentCenter, 0xffffff, Styled ? gameCaption : CurrentStyle(),
            TextOpacities[activeProfile == null ? textOpacity : activeProfile[5]], layer, MotionMode, Strength);
        long elapsed = Stopwatch.GetTimestamp() - started;
        pressure = Math.Max(0, Math.Min(16, pressure + (elapsed > Stopwatch.Frequency * 7 / 1000 ? 2 : -1)));
        if (pressure >= 12) minimumFrame = 12;
        else if (pressure <= 3) minimumFrame = 0;
        if (metrics != null && !retryFrame && visibleFrame != null)
            metrics.Record(started, elapsed, previousFrame != null, shownSyncedLine >= 0);
        if (FrameSample != null && previousFrame != null)
            FrameSample(started, Stopwatch.GetTimestamp() - started,
                AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - allocated);
        if (retryFrame) return;
        hasFrame = visibleFrame != null;
        if (!hasFrame)
        {
            hover = new HoverFade();
            lyricHitArea = Rectangle.Empty;
            return;
        }
        Rectangle hit = LyricsFrame.Fit(ClientSize, visibleFrame, scale, true, syncedLyrics.Centered);
        if (previousFrame != null)
            hit = Rectangle.Union(hit, LyricsFrame.Fit(ClientSize, previousFrame, scale, true, syncedLyrics.Centered));
        hit.Inflate(6, 6);
        lyricHitArea = RectangleToScreen(hit);
    }

    private static void CheckChoice(ToolStripMenuItem choices, int value)
    {
        for (int i = 0; i < choices.DropDownItems.Count; i++)
            ((ToolStripMenuItem)choices.DropDownItems[i]).Checked = i == value;
    }

    internal void PlaceOverlay()
    {
        if (Shortcuts.Locked || adjusting || IsDisposed) return;
        Rectangle original = Bounds;
        bool originalAlignment = syncedLyrics.Centered;
        int originalRows = syncedLyrics.RowCount;
        int originalTranslation = syncedLyrics.Translation;
        bool wasVisible = Visible;
        ApplyProfile(null);
        previousPid = 0;
        adjusting = true;
        bool applied = false;
        try
        {
            showingPlacementSample = syncedLyrics.LineIndex == SyncedLyrics.Hidden || shownFrame == null || !wasVisible;
            if (!wasVisible) Show();
            using (var guide = new PlacementGuide(original, MinimumSize, originalAlignment, originalRows,
                originalTranslation != SyncedLyrics.OriginalOnly))
            {
                activeGuide = guide;
                guide.PreviewChanged += delegate
                {
                    // Preview with the translations already loaded; a reload waits for Apply.
                    int translation = !guide.Translated ? SyncedLyrics.OriginalOnly :
                        originalTranslation != SyncedLyrics.OriginalOnly ? originalTranslation : lastTranslation;
                    bool render = ClientSize != guide.Target.Size || syncedLyrics.Centered != guide.Centered ||
                        syncedLyrics.RowCount != guide.RowCount || syncedLyrics.Translation != translation;
                    syncedLyrics.Centered = guide.Centered;
                    syncedLyrics.RowCount = guide.RowCount;
                    syncedLyrics.Translation = translation;
                    PreviewPlacement(guide.Target, render);
                };
                PreviewPlacement(original, true);
                applied = guide.ShowDialog(this) == DialogResult.OK;
                if (applied) Bounds = guide.Target;
            }
        }
        finally
        {
            activeGuide = null;
            bool reload = applied && originalTranslation != syncedLyrics.Translation;
            bool restyled = originalRows != syncedLyrics.RowCount || reload;
            if (!applied)
            {
                syncedLyrics.Centered = originalAlignment;
                syncedLyrics.RowCount = originalRows;
                syncedLyrics.Translation = originalTranslation;
                Bounds = original;
            }
            else
            {
                SavePosition();
                if (originalAlignment != syncedLyrics.Centered || restyled)
                {
                    CheckChoice(alignmentMenu, syncedLyrics.Centered ? 1 : 0);
                    CheckChoice(rowsMenu, Array.IndexOf(SyncedLyrics.RowChoices, syncedLyrics.RowCount));
                    CheckChoice(translationMenu, syncedLyrics.Translation);
                    SaveAppearance();
                }
                // Translation changes the lookup order, so fetch lyrics for the new mode as the menu does.
                if (reload) syncedLyrics.ReloadLyrics();
            }
            if (showingPlacementSample || !applied || restyled) ClearFrame();
            showingPlacementSample = false;
            adjusting = false;
            if (wasVisible) UpdateOverlay();
            else Hide();
        }
    }

    private void PreviewPlacement(Rectangle bounds, bool renderText)
    {
        Bounds = bounds;
        if (renderText)
        {
            float scale = TextScales[textSize];
            Bitmap frame = showingPlacementSample ? syncedLyrics.RenderPreview(ClientSize, scale) :
                (syncedLyrics.HasLyrics ? syncedLyrics.Render(ClientSize, scale) : null);
            if (frame != null)
            {
                ReplaceFrame(frame, 0);
                fade.Reset();
                fadeTarget = 255;
            }
        }
        DrawFrame();
    }


    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (updates.IsApplying && args.CloseReason == CloseReason.UserClosing) args.Cancel = true;
        base.OnFormClosing(args);
    }

    protected override void OnFormClosed(FormClosedEventArgs args)
    {
        if (networkHook)
        {
            networkHook = false;
            System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        }
        syncedLyrics.Changed -= UpdateSyncedFrame;
        timer.Stop();
        if (playingCard != null) playingCard.Dispose();
        syncedLyrics.StopReading();
        timer.Dispose();
        Shortcuts.Stop();
        ClearFrame();
        animation.Dispose();
        layer.Dispose();
        updates.Dispose();
        tray.Visible = false;
        tray.Dispose();
        menu.Dispose();
        gameIcon.Dispose();
        trayIcon.Dispose();
        base.OnFormClosed(args);
    }
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--update-worker")
        {
            Environment.ExitCode = UpdateWorker.Run(args);
            return;
        }
        bool updateChild = UpdateWorker.IsChild(args);
        if (args.Length > 0 && (args[0] == "--update-ready" || args[0] == "--update-failed") && !updateChild) return;
        using (var single = new System.Threading.Mutex(false, UpdateWorker.InstanceMutex))
        {
            if (!UpdateWorker.TryEnter(single, updateChild ? 2500 : 0)) return;
            try
            {
                if (!UpdateWorker.AllowsStart(args)) return;
                try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
                catch (EntryPointNotFoundException) { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var overlay = new Overlay(IntPtr.Zero, args)) Application.Run(overlay);
            }
            finally { single.ReleaseMutex(); }
        }
    }
}
