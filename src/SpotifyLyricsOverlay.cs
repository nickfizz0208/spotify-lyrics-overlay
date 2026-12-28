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
    private readonly Icon trayIcon, gameIcon;
    private readonly Timer timer = new Timer();
    private readonly Timer animation = new Timer();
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
    private Bitmap shownFrame, previousFrame;
    private byte fadeFrom, fadeTarget;
    private int fadeDuration;
    private object shownSyncedTrack;
    private string shownTitle, shownArtist;
    private string shownTranslation, shownReading;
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
        menu.Appearance.Add(AppearanceMenu("底色形狀", new[] { "直角矩形", "圓角矩形" }, Caption.Rounded ? 1 : 0,
            value => Caption.Rounded = value == 1));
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
        timer.Tick += delegate { UpdateOverlay(); };
        animation.Interval = syncedLyrics.Presentation[15]==1 ? 6 : 16;
        animation.Tick += delegate { DrawFrame(); };
        syncedLyrics.Changed += UpdateSyncedFrame;
        if (testSource == IntPtr.Zero) syncedLyrics.MediaWake = UpdateOverlay;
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

    internal void ProfileFile(string path, bool restore)
    {
        var json = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength=32768, RecursionLimit=5 };
        string[] names = ("Presentation LyricRows KaraokeMode LyricAlignment Romanize TextSize ShadowStyle TextColor CaptionStroke CaptionBackground CaptionRounded TextOpacity BackgroundOpacity LyricProvider SourceOrder Position CaptionBack CaptionOutline CustomText").Split();
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
        {
            var data = new System.Collections.Generic.Dictionary<string,string>();
            data["Format"]="Overlay2";
            foreach (string name in names)
            {
                object value = key.GetValue(name);
                if (value != null) data[name]=value is byte[] ? Convert.ToBase64String((byte[])value) : value.ToString();
            }
            if (!restore) { System.IO.File.WriteAllText(path,json.Serialize(data)); return; }
            if (new System.IO.FileInfo(path).Length>32768) throw new FormatException("設定檔過大");
            var input=json.Deserialize<System.Collections.Generic.Dictionary<string,string>>(System.IO.File.ReadAllText(path));
            if (input==null || !input.ContainsKey("Format") || input["Format"]!="Overlay2") throw new FormatException("無法辨識設定檔");
            var values=new System.Collections.Generic.Dictionary<string,object>();
            foreach (string name in names)
            {
                string s;
                if (!input.TryGetValue(name,out s)) continue;
                if (s==null || s.Length>128) throw new FormatException(name);
                if (name=="Presentation")
                {
                    var b=Convert.FromBase64String(s);
                    if (b.Length>SyncedLyrics.Choices.Length) throw new FormatException(name);
                    for (int i=0;i<b.Length;i++) if (b[i]>=SyncedLyrics.Choices[i]) throw new FormatException(name);
                    values[name]=b;
                }
                else if (name=="SourceOrder" || name=="Position" || name=="CaptionBack" || name=="CaptionOutline" || name=="CustomText")
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(s,@"^[a-zA-Z0-9#,. -]+$")) throw new FormatException(name);
                    values[name]=s;
                }
                else values[name]=int.Parse(s);
            }
            System.IO.File.WriteAllText(path+".before-"+Guid.NewGuid().ToString("N")+".json",json.Serialize(data));
            foreach (var pair in values) key.SetValue(pair.Key,pair.Value);
        }
    }

    internal void NextScreen()
    {
        var screens=Screen.AllScreens;
        if (screens.Length<2 || adjusting || Shortcuts.Locked) return;
        var current=Screen.FromRectangle(Bounds);
        var next=screens[(Array.FindIndex(screens,s=>s.DeviceName==current.DeviceName)+1)%screens.Length];
        SavePosition();
        var work=next.WorkingArea;
        var where=new Point(work.Left+(work.Width-Width)/2,work.Top+(work.Height-Height)/2);
        Size size=Size;
        using(var key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
        {
            string value=key==null ? null : key.GetValue("Monitor."+next.DeviceName) as string;
            if(value!=null)
            {
                string[] a=value.Split(',');
                int x,y,w,h;
                if(a.Length==4 && int.TryParse(a[0],out x) && int.TryParse(a[1],out y) && int.TryParse(a[2],out w) && int.TryParse(a[3],out h))
                { where=new Point(x,y); size=new Size(w,h); }
            }
        }
        size=new Size(Math.Max(MinimumSize.Width,Math.Min(size.Width,work.Width)),Math.Max(MinimumSize.Height,Math.Min(size.Height,work.Height)));
        Bounds=new Rectangle(ClampLocation(where,size,work),size);
        SavePosition();
        RefreshPresentation();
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
                UiTheme.Load(key);
                var choices = key.GetValue("Presentation") as byte[];
                if (choices != null && choices.Length <= syncedLyrics.Presentation.Length)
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
                key.SetValue("Romanize", syncedLyrics.Romanize ? 1 : 0);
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
                if (key != null)
                {
                    string bounds=string.Join(",", Left, Top, Width, Height);
                    key.SetValue("Position",bounds);
                    key.SetValue("Monitor."+Screen.FromRectangle(Bounds).DeviceName,bounds);
                }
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
        menu.GameMode.Checked = Shortcuts.GameMode;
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
        if (!Shortcuts.SetGameMode(!Shortcuts.GameMode))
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
        LyricsFrame.Present(Handle, ClientSize, null);
        retryFrame = shownFrame != null;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312) HandleHotkey(Shortcuts.ActionFor(message.WParam.ToInt32()));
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
        await syncedLyrics.SendCommand(command);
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
        if (syncedLyrics.Pinned) { Hint("已固定版本","請先在歌詞設定解除固定。"); return; }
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

    internal void RefreshPresentation()
    {
        SaveAppearance();
        shownSyncedTrack = null;
        shownDots = -1;
        UpdateOverlay();
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc,int x,int y);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int WindowStyle(IntPtr hwnd,int index);
    private DateTimeOffset nextContrast;
    private int shadowOverride;
    private void CheckContrast(DateTimeOffset now)
    {
        var p=syncedLyrics.Presentation;
        if (p[17]==0 && p[18]==0 && p[19]==0 && shadowOverride==0) return;
        if (now<nextContrast) return;
        nextContrast=now.AddSeconds(1);
        int style=0;
        if ((p[18]!=0 || p[19]!=0) && DesktopUpdates.ForegroundIsFullscreen())
        {
            int flags=WindowStyle(GetForegroundWindow(),-16);
            style=p[(flags & 0x00c00000)==0 && (flags & unchecked((int)0x80000000))!=0 ? 19 : 18];
        }
        if (style==0 && p[17]!=0 && !lyricHitArea.IsEmpty)
        {
            IntPtr dc=GetDC(IntPtr.Zero);
            if (dc!=IntPtr.Zero)
            {
                try
                {
                    int total=0,count=0;
                    for(int n=1;n<=3;n++)
                    {
                        uint pixel=GetPixel(dc,lyricHitArea.Left+n*lyricHitArea.Width/4,lyricHitArea.Top-2);
                        if(pixel==uint.MaxValue) continue;
                        total+=(int)((pixel&255)*3+((pixel>>8)&255)*6+((pixel>>16)&255));
                        count++;
                    }
                    if(count>0) style=total/count>(shadowOverride==2 ? 1080 : 1400) ? 2 : 1;
                }
                finally { ReleaseDC(IntPtr.Zero,dc); }
            }
        }
        if (style!=shadowOverride) { shadowOverride=style; DrawFrame(); }
    }

    private bool pointerNear;
    private void UpdateOverlay()
    {
        if (!Visible || IsDisposed || adjusting) return;
        if (testSource == IntPtr.Zero) syncedLyrics.Refresh();
        var now = DateTimeOffset.UtcNow;
        CheckContrast(now);
        int delay = syncedLyrics.Tick(now);
        animation.Interval = syncedLyrics.Presentation[15]==1 ? 6 : 16;
        if (pointerNear || syncedLyrics.Presentation[10]==1)
        {
            bool near = syncedLyrics.Presentation[10]==1 && Rectangle.Inflate(Bounds,8,8).Contains(Cursor.Position)
                && !DesktopUpdates.ForegroundIsFullscreen();
            if (near!=pointerNear) { pointerNear=near; DrawFrame(); }
            delay=Math.Min(delay,100);
        }
        UpdateSyncedFrame();
        if (fadeTarget != 0 && shownFrame != null && shownFrame.Tag is KaraokeMask)
        {
            // The media session still has its own 300 ms throttle. Reuse the glyphs
            // and only present a new surface when the highlight has actually moved.
            if (syncedLyrics.AdvanceHighlight(shownFrame, now) && !animation.Enabled) DrawFrame();
            if (!((KaraokeMask)shownFrame.Tag).Complete)
            {
                bool rapid = ((KaraokeMask)shownFrame.Tag).Rapid;
                delay = Math.Min(delay, syncedLyrics.Presentation[15]==1 ? 8 : rapid ? 16 : 32);
            }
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
        bool changedTrack = newSong || shownSyncedTrack != syncedLyrics.Lines;
        // While a video plays, present the lyrics as hidden so they fade out and back in.
        int line = syncedLyrics.Suppressed ? SyncedLyrics.Hidden : syncedLyrics.LineIndex;
        int dots = syncedLyrics.Suppressed ? 0 : syncedLyrics.Countdown;
        if (shownDots == dots && !changedTrack && line == shownSyncedLine && shownTranslation == syncedLyrics.CurrentTranslation &&
            shownReading == syncedLyrics.CurrentReading &&
            shownWords == syncedLyrics.CurrentWords)
        {
            if (retryFrame) DrawFrame();
            return;
        }

        long difference = (long)line - shownSyncedLine;
        bool adjacent = !syncedLyrics.Single && !changedTrack && line >= 0 && shownSyncedLine >= 0 &&
            Math.Abs(difference) == 1;
        bool refreshDuringSlide = !changedTrack && difference == 0 && previousFrame != null;
        bool switchesTitle = (line == SyncedLyrics.Intro && shownSyncedLine >= 0) ||
            (line >= 0 && shownSyncedLine == SyncedLyrics.Intro);
        shownDots = dots;
        shownTitle = syncedLyrics.Title;
        shownArtist = syncedLyrics.Artist;
        shownSyncedTrack = syncedLyrics.Lines;
        shownSyncedLine = line;
        shownTranslation = syncedLyrics.CurrentTranslation;
        shownReading = syncedLyrics.CurrentReading;
        shownWords = syncedLyrics.CurrentWords;
        Bitmap frame = line == SyncedLyrics.Hidden && dots == 0 ? null : syncedLyrics.Render(ClientSize, TextScales[textSize]);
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
                int dissolve = newSong ? (rapid ? 145 : 180) : switchesTitle ? 150 : 0;
                ReplaceFrame(frame, adjacent ? Math.Sign(difference) : 0, dissolve);
            }
            StartFade(255, changedTrack || switchesTitle ? TrackFadeMilliseconds : FadeInMilliseconds);
        }
        DrawFrame();
    }

    private void ReplaceFrame(Bitmap frame, int direction, int dissolve = 0)
    {
        if (dissolve > 0 && previousFrame != null && shownFrame != null && slide.IsRunning &&
            slide.Elapsed.TotalMilliseconds < transitionMs && ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            float progress = (float)Math.Min(1, slide.Elapsed.TotalMilliseconds / transitionMs);
            // If the destination has barely appeared, retain the old visible
            // bitmap rather than flashing the skipped track at full opacity.
            if (progress < 0.08f)
            {
                shownFrame.Dispose();
                shownFrame = previousFrame;
                previousFrame = null;
            }
            else
            {
            var visible = LyricsFrame.Snapshot(ClientSize, previousFrame, shownFrame, progress, slideDirection,
                syncedLyrics.Centered);
            shownFrame.Dispose();
            shownFrame = visible;
            }
        }
        slide.Reset();
        if (previousFrame != null) previousFrame.Dispose();
        int speed = syncedLyrics.Presentation[6];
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

    private void DrawFrame()
    {
        byte opacity = CurrentOpacity();
        if (opacity == fadeTarget) fade.Reset();
        if (pointerNear) opacity=(byte)Math.Max(opacity==0 ? 0 : 1,opacity/4);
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
        animation.Enabled = fade.IsRunning || previousFrame != null;
        if (!Visible || (!hasFrame && shownFrame == null)) return;
        float scale = TextScales[textSize];
        Bitmap visibleFrame = opacity == 0 ? null : shownFrame;
        // Only the animation fade applies to the complete composited surface.
        retryFrame = !LyricsFrame.Present(Handle, ClientSize, visibleFrame, previousFrame, progress, slideDirection,
            scale, shadowOverride==0 ? shadowStyle==1 : shadowOverride==2, true, opacity, syncedLyrics.Centered, 0xffffff, CurrentStyle(), TextOpacities[textOpacity]);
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
        if (Shortcuts.Locked || adjusting || IsDisposed) return;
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
        syncedLyrics.StopReading();
        timer.Dispose();
        Shortcuts.Stop();
        ClearFrame();
        animation.Dispose();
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
