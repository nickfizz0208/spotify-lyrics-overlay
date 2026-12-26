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

internal sealed class Overlay : Form
{
    private readonly NotifyIcon tray;
    private readonly DesktopUpdates updates;
    private readonly Icon trayIcon;
    private readonly Timer timer = new Timer();
    private readonly Timer animation = new Timer();
    private readonly Stopwatch slide = new Stopwatch();
    private readonly Stopwatch fade = new Stopwatch();
    private const int FadeInMilliseconds = 330;
    private const int FadeOutMilliseconds = 440;
    private const int ReplacementFadeMilliseconds = 170;
    private readonly SyncedLyrics syncedLyrics;
    private readonly IntPtr testSource;
    private readonly TrayMenu menu = new TrayMenu();
    private readonly ToolStripMenuItem alignmentMenu, rowsMenu, translationMenu;
    // The mode the toolbar's translation toggle turns back on. Online mode is
    // only reached here after the user already confirmed it in the menu.
    private int lastTranslation = SyncedLyrics.ExistingTranslation;
    private bool hasFrame;
    private bool retryFrame;
    // Ctrl + Alt + L, then the playback keys. Each id is unregistered only if it was registered.
    private static readonly Keys[] HotkeyKeys =
        { Keys.L, Keys.Left, Keys.Space, Keys.Right, Keys.OemOpenBrackets, Keys.OemCloseBrackets };
    private readonly bool[] hotkeys = new bool[HotkeyKeys.Length];
    private readonly Native.MouseHookCallback mouseCallback;
    private IntPtr mouseHook;
    private bool middlePressed, adjusting, showingPlacementSample;
    private Rectangle lyricHitArea;
    private Bitmap shownFrame, previousFrame, queuedFrame;
    private byte fadeFrom, fadeTarget;
    private int fadeDuration;
    private object shownSyncedTrack;
    private string shownTranslation;
    private SyncedLyrics.Word[] shownWords;
    internal TrayMenu MenuView { get { return menu; } }
    private int shownSyncedLine = SyncedLyrics.Hidden, slideDirection;
    private const string SettingsKey = @"Software\SpotifyLyricsOverlay";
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

        var toggle = menu.ToggleOverlay;
        toggle.Click += delegate { ToggleVisibility(); };
        menu.NextVersion.Click += delegate { NextLyricVersion(); };
        menu.SearchLyrics.Click += delegate { SearchLyrics(); };
        menu.Settings.Click += delegate { OpenSettings(); };
        menu.OverlayControls.DropDownItems.Add("移動／調整大小", null, delegate { PlaceOverlay(); });
        menu.OverlayControls.DropDownItems.Add("為目前歌曲匯入 LRC", null, delegate { ImportLyrics(); });
        menu.OverlayControls.DropDownItems.Add(new ToolStripMenuItem("歌詞提早 0.5 秒", null,
            delegate { ShiftLyrics(SyncedLyrics.OffsetStep); }) { ToolTipText = "Ctrl + Alt + [" });
        menu.OverlayControls.DropDownItems.Add(new ToolStripMenuItem("歌詞延後 0.5 秒", null,
            delegate { ShiftLyrics(-SyncedLyrics.OffsetStep); }) { ToolTipText = "Ctrl + Alt + ]" });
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
        menu.Appearance.Add(AppearanceMenu("底色形狀", new[] { "直角矩形", "圓角矩形" }, Caption.Rounded ? 1 : 0,
            value => Caption.Rounded = value == 1));
        AddOpacity("歌詞透明度", textOpacity, value => textOpacity = value);
        AddOpacity("底色透明度", backOpacity, value => backOpacity = value);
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
        tray = new NotifyIcon
        {
            Icon = trayIcon, Text = "Spotify 歌詞浮窗",
            Visible = true,
        };
        updates = new DesktopUpdates(tray, menu, Close);
        tray.DoubleClick += delegate { ToggleVisibility(); };
        Shown += delegate
        {
            if (testSource != IntPtr.Zero) { UpdateOverlay(); return; }
            // MOD_CONTROL | MOD_ALT | MOD_NOREPEAT. A key another program owns is simply skipped.
            for (int i = 0; i < HotkeyKeys.Length; i++)
                hotkeys[i] = Native.RegisterHotKey(Handle, i + 1, 0x4003, (uint)HotkeyKeys[i]);
            const int lowLevelMouse = 14;
            mouseHook = Native.SetWindowsHookEx(lowLevelMouse, mouseCallback, Native.GetModuleHandle(null), 0);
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
        timer.Tick += delegate { UpdateOverlay(); };
        animation.Interval = 16;
        animation.Tick += delegate { DrawFrame(); };
        syncedLyrics.Changed += UpdateSyncedFrame;
        timer.Start();
    }

    // The tray delegates to the same selection handler used by the settings page.
    private void AddOpacity(string title, int initial, Action<int> change)
    {
        var shortcut = new ToolStripMenuItem(title) { Tag = "\uE790" };
        var model = AppearanceMenu(title, Array.ConvertAll(TextOpacities, p => p + "%"), initial, index =>
        {
            change(index);
            for (int i = 0; i < shortcut.DropDownItems.Count; i++)
                ((ToolStripMenuItem)shortcut.DropDownItems[i]).Checked = i == index;
        });
        foreach (ToolStripMenuItem item in model.DropDownItems)
        {
            var choice = item;
            shortcut.DropDownItems.Add(new ToolStripMenuItem(choice.Text, null, delegate { choice.PerformClick(); })
                { Checked = choice.Checked });
        }
        menu.Appearance.Add(model);
        menu.Items.Insert(menu.Items.IndexOf(menu.Settings), shortcut);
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
                object storedSize = key.GetValue("TextSize", 1);
                int size = storedSize is int ? (int)storedSize : 1;
                if (size >= 0 && size < TextScales.Length) textSize = size;
                int shadow = key.GetValue("ShadowStyle") as int? ?? 1;
                if (shadow >= 0 && shadow <= 2) shadowStyle = shadow;
                Caption.Stroke = object.Equals(key.GetValue("CaptionStroke"), 1);
                Caption.Background = object.Equals(key.GetValue("CaptionBackground"), 1);
                Caption.Rounded = object.Equals(key.GetValue("CaptionRounded"), 1);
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
                int provider = key.GetValue("LyricProvider") as int? ?? 0;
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

    private void SaveAppearance()
    {
        if (testSource != IntPtr.Zero) return;
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                if (key == null) return;
                key.SetValue("LyricRows", syncedLyrics.RowCount);
                key.SetValue("KaraokeMode", KaraokeMode);
                key.SetValue("Karaoke", KaraokeMode == 0 ? 0 : 1);
                key.SetValue("LyricAlignment", syncedLyrics.Centered ? 1 : 0);
                key.SetValue("IncludeBrowsers", syncedLyrics.IncludeBrowsers ? 1 : 0);
                key.SetValue("HideDuringVideo", syncedLyrics.HideDuringVideo ? 1 : 0);
                key.SetValue("LyricProvider", syncedLyrics.Provider);
                key.SetValue("Translation", syncedLyrics.Translation);
                key.SetValue("TextSize", textSize);
                key.SetValue("ShadowStyle", shadowStyle);
                key.SetValue("TextColor", textColor);
                key.SetValue("CaptionStroke", Caption.Stroke ? 1 : 0);
                key.SetValue("CaptionBackground", Caption.Background ? 1 : 0);
                key.SetValue("CaptionRounded", Caption.Rounded ? 1 : 0);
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

    private IntPtr HandleMouseHook(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            const int middleDown = 0x0207, middleUp = 0x0208;
            if (message.ToInt64() == middleDown && Visible && !adjusting && !lyricHitArea.IsEmpty)
            {
                // A low-level mouse message starts with its screen coordinates.
                var cursor = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
                if (lyricHitArea.Contains(cursor))
                {
                    middlePressed = true;
                    return new IntPtr(1);
                }
            }
            if (message.ToInt64() == middleUp && middlePressed)
            {
                middlePressed = false;
                if (Visible && IsHandleCreated && !IsDisposed)
                    BeginInvoke(new Action(delegate { if (Visible) PlaceOverlay(); }));
                return new IntPtr(1);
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
        LyricsFrame.Present(Handle, ClientSize, null);
        retryFrame = shownFrame != null;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312) HandleHotkey(message.WParam.ToInt32());
        base.WndProc(ref message);
        const int displayChange = 0x007e, compositionChange = 0x031e, powerBroadcast = 0x0218;
        if (message.Msg == displayChange || message.Msg == compositionChange ||
            (message.Msg == powerBroadcast && message.WParam.ToInt64() == 18))
        {
            // The layered surface can be lost without a change to the current lyric.
            retryFrame = shownFrame != null;
            if (message.Msg == powerBroadcast) syncedLyrics.Resync();
        }
    }

    private async void HandleHotkey(int id)
    {
        if (id == 1) { ToggleVisibility(); return; }
        if (id == 5) { ShiftLyrics(SyncedLyrics.OffsetStep); return; }
        if (id == 6) { ShiftLyrics(-SyncedLyrics.OffsetStep); return; }
        if (id < 2 || id > 4) return;
        int command = id == 2 ? SyncedLyrics.PreviousTrack : id == 3 ? SyncedLyrics.TogglePlayback : SyncedLyrics.NextTrack;
        await syncedLyrics.SendCommand(command);
        if (!IsDisposed) UpdateOverlay();
    }

    private void ShowHelp()
    {
        using (var help = new HelpDialog()) help.ShowDialog();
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
            Math.Abs(value).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 秒";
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

    private void UpdateOverlay()
    {
        if (!Visible || IsDisposed || adjusting) return;
        if (testSource == IntPtr.Zero) syncedLyrics.Refresh();
        var now = DateTimeOffset.UtcNow;
        int delay = syncedLyrics.Tick(now);
        UpdateSyncedFrame();
        if (queuedFrame == null && fadeTarget != 0 && shownFrame != null && shownFrame.Tag is KaraokeMask)
        {
            // The media session still has its own 300 ms throttle. Reuse the glyphs
            // and only present a new surface when the highlight has actually moved.
            if (syncedLyrics.AdvanceHighlight(shownFrame, now) && !animation.Enabled) DrawFrame();
            if (!((KaraokeMask)shownFrame.Tag).Complete) delay = Math.Min(delay, 32);
        }
        timer.Interval = delay;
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
        fade.Reset();
        fadeTarget = 0;
        DiscardQueuedFrame();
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
        bool changedTrack = shownSyncedTrack != syncedLyrics.Lines;
        // While a video plays, present the lyrics as hidden so they fade out and back in.
        int line = syncedLyrics.Suppressed ? SyncedLyrics.Hidden : syncedLyrics.LineIndex;
        if (!changedTrack && line == shownSyncedLine && shownTranslation == syncedLyrics.CurrentTranslation &&
            shownWords == syncedLyrics.CurrentWords)
        {
            if (retryFrame) DrawFrame();
            return;
        }

        long difference = (long)line - shownSyncedLine;
        bool adjacent = !syncedLyrics.Single && !changedTrack && line >= 0 && shownSyncedLine >= 0 &&
            Math.Abs(difference) == 1;
        bool refreshDuringSlide = !changedTrack && difference == 0 && previousFrame != null && queuedFrame == null;
        bool switchesTitle = (line == SyncedLyrics.Intro && shownSyncedLine >= 0) ||
            (line >= 0 && shownSyncedLine == SyncedLyrics.Intro);
        shownSyncedTrack = syncedLyrics.Lines;
        shownSyncedLine = line;
        shownTranslation = syncedLyrics.CurrentTranslation;
        shownWords = syncedLyrics.CurrentWords;
        Bitmap frame = line == SyncedLyrics.Hidden ? null : syncedLyrics.Render(ClientSize, TextScales[textSize]);
        if (refreshDuringSlide && frame != null)
        {
            // A late translation or word timing update only changes the destination.
            shownFrame.Dispose();
            shownFrame = frame;
            DrawFrame();
            return;
        }
        ShowFrame(frame, adjacent ? Math.Sign(difference) : 0, changedTrack || switchesTitle);
    }

    private void ShowFrame(Bitmap frame, int direction, bool fadeBetween)
    {
        bool replaceAfterFade = frame != null && shownFrame != null && (fadeBetween || queuedFrame != null);
        DiscardQueuedFrame();
        if (replaceAfterFade)
        {
            queuedFrame = frame;
            StartFade(0, ReplacementFadeMilliseconds);
        }
        else if (frame == null)
        {
            StartFade(0, FadeOutMilliseconds);
        }
        else
        {
            ReplaceFrame(frame, direction);
            StartFade(255, FadeInMilliseconds);
        }
        DrawFrame();
    }

    private void DiscardQueuedFrame()
    {
        if (queuedFrame != null) queuedFrame.Dispose();
        queuedFrame = null;
    }

    private void ReplaceFrame(Bitmap frame, int direction)
    {
        slide.Reset();
        if (previousFrame != null) previousFrame.Dispose();
        previousFrame = direction == 0 ? null : shownFrame;
        if (direction == 0 && shownFrame != null) shownFrame.Dispose();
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

    private void DrawFrame()
    {
        byte opacity = CurrentOpacity();
        if (opacity == fadeTarget) fade.Reset();
        if (opacity == 0 && fadeTarget == 0 && shownFrame != null)
        {
            ReplaceFrame(queuedFrame, 0);
            queuedFrame = null;
            if (shownFrame != null) StartFade(255, FadeInMilliseconds);
        }
        float progress = (float)Math.Min(1, slide.Elapsed.TotalMilliseconds / 260);
        if (progress >= 1 && previousFrame != null)
        {
            slide.Reset();
            previousFrame.Dispose();
            previousFrame = null;
        }
        animation.Enabled = fade.IsRunning || previousFrame != null;
        if (!Visible || (!hasFrame && shownFrame == null)) return;
        float scale = TextScales[textSize];
        Bitmap visibleFrame = opacity == 0 ? null : shownFrame;
        // Only the animation fade applies to the complete composited surface.
        retryFrame = !LyricsFrame.Present(Handle, ClientSize, visibleFrame, previousFrame, progress, slideDirection,
            scale, shadowStyle == 1, true, opacity, syncedLyrics.Centered, 0xffffff, CurrentStyle(), TextOpacities[textOpacity]);
        if (retryFrame) return;
        hasFrame = visibleFrame != null;
        if (!hasFrame)
        {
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
        if (adjusting || IsDisposed) return;
        Rectangle original = Bounds;
        bool originalAlignment = syncedLyrics.Centered;
        int originalRows = syncedLyrics.RowCount;
        int originalTranslation = syncedLyrics.Translation;
        bool wasVisible = Visible;
        adjusting = true;
        bool applied = false;
        try
        {
            showingPlacementSample = syncedLyrics.LineIndex == SyncedLyrics.Hidden || shownFrame == null || !wasVisible;
            if (!wasVisible) Show();
            using (var guide = new PlacementGuide(original, MinimumSize, originalAlignment, originalRows,
                originalTranslation != SyncedLyrics.OriginalOnly))
            {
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
                DiscardQueuedFrame();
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
        syncedLyrics.Changed -= UpdateSyncedFrame;
        syncedLyrics.Resync();
        timer.Stop();
        timer.Dispose();
        if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
        ClearFrame();
        animation.Dispose();
        for (int i = 0; i < hotkeys.Length; i++)
            if (hotkeys[i]) Native.UnregisterHotKey(Handle, i + 1);
        updates.Dispose();
        tray.Visible = false;
        tray.Dispose();
        menu.Dispose();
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
