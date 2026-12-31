using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed partial class SyncedLyrics
{
    internal readonly int[] Spacing = { 1, 1, 1 };
    internal double Leading(int slot, double normal)
    {
        return Spacing[slot] == 1 ? normal : normal + (Spacing[slot] == 0 ? -0.08 : 0.22);
    }

    private const string Corrections = UpdateWorker.SettingsKey + @"\ReadingOverrides";
    private string CorrectionKey(string text) { return Hash(activeTrack + "\n" + text); }

    private string SavedReading(string text)
    {
        if (!UseDisk || activeTrack == null) return null;
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Corrections))
                return key == null ? null : key.GetValue(CorrectionKey(text)) as string;
        }
        catch (Exception) { return null; }
    }

    internal void EditReading(IWin32Window owner, Action refresh)
    {
        if (!HasLyrics || !UseDisk) { MessageBox.Show(owner, "請先播放有歌詞的歌曲。"); return; }
        string song = activeTrack;
        var rows = Lines.Where(x => !string.IsNullOrWhiteSpace(x.Text)).GroupBy(x => x.Text).Select(g => g.First()).ToArray();
        if (rows.Length == 0) return;
        using (var dialog = new Form { Text = "拼音校正", ClientSize = new Size(490, 155),
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false })
        {
            var list = new ComboBox { Left = 15, Top = 15, Width = 460, DropDownStyle = ComboBoxStyle.DropDownList };
            var input = new TextBox { Left = 15, Top = 55, Width = 460, MaxLength = 512 };
            var save = new Button { Left = 385, Top = 102, Width = 90, Height = 32, Text = "儲存" };
            var reset = new Button { Left = 15, Top = 102, Width = 110, Height = 32, Text = "還原自動拼音" };
            dialog.Controls.AddRange(new Control[] { list, input, save, reset });
            list.Items.AddRange(rows.Select(x => x.Display).ToArray());
            list.SelectedIndexChanged += delegate {
                var row = rows[list.SelectedIndex];
                input.Text = song == activeTrack ? SavedReading(row.Text) ?? Romanization.CorrectReading(row.Text, row.Reading) : "";
            };
            list.SelectedIndex = HasPreviewLine ? Math.Max(0, list.Items.IndexOf(Lines[index].Display)) : 0;
            EventHandler apply = delegate(object sender, EventArgs e) {
                if (song != activeTrack) { MessageBox.Show(dialog, "歌曲已切換，請重新開啟。"); return; }
                string name = CorrectionKey(rows[list.SelectedIndex].Text);
                try
                {
                    using (var key = Registry.CurrentUser.CreateSubKey(Corrections))
                        if (sender == reset || input.Text.Trim().Length == 0) key.DeleteValue(name, false);
                        else key.SetValue(name, input.Text.Trim());
                }
                catch (Exception) { MessageBox.Show(dialog, "無法寫入本機設定。"); return; }
                readingText = null;
                refresh();
                dialog.Close();
            };
            save.Click += apply;
            reset.Click += apply;
            dialog.ShowDialog(owner);
        }
    }
}

internal sealed partial class Overlay
{
    private const string ProfilePath = SettingsKey + @"\GameProfiles";
    private readonly Dictionary<string,int[]> profiles = new Dictionary<string,int[]>(StringComparer.OrdinalIgnoreCase);
    private int[] activeProfile;
    internal int Motion, Intensity = 1, FrameLimit;
    internal static readonly int[] Limits = { 0, 60, 90, 120, 144, 165, 240 };
    private readonly CaptionStyle gameCaption = new CaptionStyle();
    private bool Styled { get { return activeProfile != null && activeProfile.Length == 24; } }
    private int MotionMode { get { return Styled ? activeProfile[6] : Motion; } }
    private int Strength { get { return Styled ? activeProfile[7] : Intensity; } }
    private int ProfileRows { get { return Styled ? activeProfile[8] : syncedLyrics.RowCount; } }
    private bool HideTranslation { get { return Styled && activeProfile[9] == 0; } }
    private bool HideReading { get { return Styled && activeProfile[10] == 0; } }
    private int CurrentShadow { get { return Styled ? activeProfile[11] : shadowStyle; } }
    private static readonly string[] GameFonts = { "自動", "Microsoft JhengHei UI", "Microsoft YaHei UI", "Yu Gothic UI", "Malgun Gothic", "Segoe UI" };

    private int[] CaptureProfile(int font)
    {
        var style = CurrentStyle();
        return new[] { Left, Top, Width, Height, textSize, textOpacity, Motion, Intensity, syncedLyrics.RowCount,
            syncedLyrics.Translation == 0 ? 0 : 1, syncedLyrics.Romanize ? 1 : 0, shadowStyle, FrameLimit,
            style.Text.Left, style.Text.Right, style.Outline.Left, style.Outline.Right, style.Back.Left, style.Back.Right,
            (style.Stroke ? 1 : 0) | (style.Background ? 2 : 0) | (style.Rounded ? 4 : 0) | (style.Wave ? 8 : 0),
            backOpacity, syncedLyrics.Presentation[6], font, syncedLyrics.Centered ? 1 : 0 };
    }

    private bool CurrentCenter { get { return Styled ? activeProfile[23] == 1 : syncedLyrics.Centered; } }
    private Rectangle home;
    private int previousPid;
    private long nextProfile;
    private int pressure;
    private readonly GameLoad gameLoad = new GameLoad();
    private long nextLoad;
    internal bool AdaptiveGame = true;
    private void SampleLoad()
    {
        long now = Stopwatch.GetTimestamp();
        if (testSource != IntPtr.Zero || now < nextLoad) return;
        nextLoad = now + Stopwatch.Frequency * 2;
        gameLoad.Poll(AdaptiveGame && (Shortcuts.GameMode || activeProfile != null ||
            DesktopUpdates.ForegroundIsFullscreen()));
    }
    private volatile int minimumFrame;
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    internal static bool ValidProfile(int[] values)
    {
        if (values == null || (values.Length != 6 && values.Length != 24)) return false;
        if (values.Length == 24 && (values[6] < 0 || values[6] > 3 || values[7] < 0 || values[7] > 2 ||
            !SyncedLyrics.RowChoices.Contains(values[8]) || (uint)values[9] > 1 || (uint)values[10] > 1 ||
            (uint)values[11] > 2 || (uint)values[12] >= Limits.Length ||
            values.Skip(13).Take(6).Any(rgb => (uint)rgb > 0xffffff) || (uint)values[19] > 15 ||
            (uint)values[20] >= TextOpacities.Length || (uint)values[21] > 2 ||
            (uint)values[22] >= GameFonts.Length || (uint)values[23] > 1)) return false;
        return values[2] > 0 && values[2] <= 8192 &&
            values[3] > 0 && values[3] <= 4320 && values[4] >= 0 && values[4] < TextScales.Length &&
            values[5] >= 0 && values[5] < TextOpacities.Length;
    }

    private void LoadProfiles()
    {
        if (testSource != IntPtr.Zero) return;
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(ProfilePath))
                if (key != null) foreach (string name in key.GetValueNames())
                {
                    var parts = (key.GetValue(name) as string ?? "").Split(',');
                    if (parts.Length != 6 && parts.Length != 24) continue;
                    int[] values = new int[parts.Length];
                    if ( parts.Select((x,i) => int.TryParse(x, out values[i])).All(x => x) &&
                        ValidProfile(values)) profiles[name] = values;
                }
            using (var keys = Registry.CurrentUser.OpenSubKey(KeyPath))
                if (keys != null) foreach (string game in profiles.Keys)
                {
                    int value = keys.GetValue(game) as int? ?? 0;
                    if (value > 0 && value <= 0xfff && ShortcutMap.Keyboard.Contains((Keys)(value & 255))) profileKeys[game] = value;
                }
        }
        catch (Exception) { }
    }

    internal event Action ProfileChanged;
    internal string[] ProfileNames { get { return profiles.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray(); } }

    internal string ProfileSummary(string name)
    {
        int[] v;
        if (!profiles.TryGetValue(name, out v)) return "";
        return (activeProfile == v ? "套用中" : "未套用") + " · " + v[2] + " × " + v[3] +
            (v.Length == 6 ? " · 舊版設定" : " · " + GameFonts[v[22]]);
    }

    internal bool ManageProfile(IWin32Window owner, string name, bool remove)
    {
        if (testSource != IntPtr.Zero) return false;
        if (name == null)
        {
            using (var picker = new OpenFileDialog { Filter = "遊戲執行檔|*.exe", Title = "新增遊戲設定" })
            {
                if (picker.ShowDialog(owner) != DialogResult.OK) return false;
                name = Path.GetFileNameWithoutExtension(picker.FileName);
            }
        }
        if (string.IsNullOrWhiteSpace(name)) return false;
        int[] saved;
        profiles.TryGetValue(name, out saved);
        int[] values = null;
        if (remove)
        {
            if (saved == null || MessageBox.Show(owner, "移除「" + name + "」的專屬設定？", "遊戲設定",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        }
        else
        {
            using (var options = new Form { Text = name + " · 遊戲設定", ClientSize = new Size(445, 245),
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false })
            {
                var basis = new ComboBox { Left = 16, Top = 68, Width = 412, DropDownStyle = ComboBoxStyle.DropDownList };
                if (saved != null) basis.Items.Add("保留已儲存的設定");
                basis.Items.Add("使用目前全域浮窗的位置、大小、外觀、行數和動畫");
                basis.SelectedIndex = 0;
                var fonts = new ComboBox { Left = 16, Top = 145, Width = 412, DropDownStyle = ComboBoxStyle.DropDownList };
                fonts.Items.AddRange(GameFonts);
                fonts.SelectedIndex = saved != null && saved.Length == 24 ? saved[22] : 0;
                var ok = new Button { Left = 320, Top = 194, Width = 108, Height = 34, Text = "儲存", DialogResult = DialogResult.OK };
                options.Controls.AddRange(new Control[] {
                    new Label { Left = 16, Top = 14, Width = 412, Height = 50, Text = saved == null ? "新增遊戲設定" :
                        ProfileSummary(name) + "\r\n位置 (" + saved[0] + ", " + saved[1] + ")" +
                        (saved.Length == 24 ? " · " + saved[8] + " 行 · " + (saved[12] == 0 ? "自動更新率" : Limits[saved[12]] + " FPS") : "") },
                    basis, new Label { Left = 16, Top = 108, Width = 412, Height = 36, Text = "遊戲用字型（舊版改字型時，其餘新增欄位沿用全域設定）" }, fonts, ok });
                if (options.ShowDialog(owner) != DialogResult.OK) return false;
                bool keep = saved != null && basis.SelectedIndex == 0;
                if (keep && saved.Length == 6 && fonts.SelectedIndex == 0) return false;
                if (keep && saved.Length == 24) values = (int[])saved.Clone();
                else
                {
                    values = CaptureProfile(fonts.SelectedIndex);
                    if (activeProfile != null) { values[0] = home.X; values[1] = home.Y; values[2] = home.Width; values[3] = home.Height; }
                    if (keep) Array.Copy(saved, values, 6);
                }
                values[22] = fonts.SelectedIndex;
            }
        }
        if (WriteProfile(name, values)) return true;
        MessageBox.Show(owner, "無法更新遊戲設定，原有資料已保留。");
        return false;
    }

    internal bool WriteProfile(string name, int[] values)
    {
        if (testSource != IntPtr.Zero || string.IsNullOrWhiteSpace(name) || (values != null && !ValidProfile(values))) return false;
        int[] prior;
        profiles.TryGetValue(name, out prior);
        try
        {
            if (values == null && profileKeys.ContainsKey(name) && SetProfileKey(name, 0) != null) return false;
            using (var key = Registry.CurrentUser.CreateSubKey(ProfilePath))
            {
                if (prior == null && (values == null || key.GetValue(name) != null)) return false;
                if (values == null) { key.DeleteValue(name, false); profiles.Remove(name); }
                else { key.SetValue(name, string.Join(",", values)); profiles[name] = values; }
            }
        }
        catch (Exception) { return false; }
        previousPid = 0;
        nextProfile = 0;
        if (prior != null && activeProfile == prior)
        {
            if (values == null) UpdateGameInput(null, false);
            ApplyProfile(values);
        }
        return true;
    }

    private void ApplyProfile(int[] values)
    {
        if (activeProfile == values) return;
        if (activeProfile == null) home = Bounds;
        activeProfile = values;
        if (ProfileChanged != null) ProfileChanged();
        if (Styled)
        {
            gameCaption.Text = new CaptionInk(values[13], values[14]);
            gameCaption.Outline = new CaptionInk(values[15], values[16]);
            gameCaption.Back = new CaptionInk(values[17], values[18]);
            gameCaption.Stroke = (values[19] & 1) != 0;
            gameCaption.Background = (values[19] & 2) != 0;
            gameCaption.Rounded = (values[19] & 4) != 0;
            gameCaption.Wave = (values[19] & 8) != 0;
            gameCaption.BackOpacity = TextOpacities[values[20]];
            gameCaption.NoShadow = values[11] == 2;
        }
        ClearFrame();
        var target = values == null ? home : new Rectangle(values[0], values[1], values[2], values[3]);
        Bounds = Screen.AllScreens.Any(x => x.Bounds.IntersectsWith(target)) ? target : home;
        shownDots = -1;
    }

    private readonly Dictionary<string, int> profileKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private const string KeyPath = SettingsKey + @"\GameModeKeys";
    internal int ProfileKey(string name)
    {
        int value;
        return name != null && profileKeys.TryGetValue(name, out value) ? value : 0;
    }

    internal string SetProfileKey(string name, int value)
    {
        if (testSource != IntPtr.Zero || !profiles.ContainsKey(name)) return "找不到此設定。";
        string error = Shortcuts.GameKeyError(value);
        if (error != null) return error;
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
                if (value == 0) key.DeleteValue(name, false);
                else key.SetValue(name, value);
        }
        catch (Exception) { return "無法儲存快捷鍵。"; }
        if (value == 0) profileKeys.Remove(name);
        else profileKeys[name] = value;
        previousPid = 0;
        nextProfile = 0;
        CheckProfile();
        return null;
    }

    internal bool SetDetection(bool detect, bool enabled)
    {
        Shortcuts.SetDetection(detect, enabled);
        previousPid = 0;
        nextProfile = 0;
        UpdateGameInput(null, false);
        CheckProfile();
        SaveShortcuts();
        return enabled;
    }

    private bool verifiedGame;
    private void UpdateGameInput(string name, bool configured)
    {
        bool before = Shortcuts.GameMode;
        if (!Shortcuts.UseGameKey(configured ? ProfileKey(name) : 0))
            Hint("遊戲模式快捷鍵衝突", "請在浮窗設定中檢查遊戲專屬鍵和全域鍵。");
        if (!Shortcuts.UpdateForeground(name, configured, verifiedGame))
            Hint("遊戲模式已關閉", "無法恢復滑鼠編輯，請重新指定快捷鍵。");
        if (before == Shortcuts.GameMode) return;
        mousePressed = false;
        editGeneration++;
        RefreshEditCommands();
    }

    private bool WatchGames { get { return Shortcuts.AutoGameMode || Shortcuts.DetectGames || profileKeys.Count != 0; } }

    private void CheckProfile()
    {
        if ((!WatchGames && profiles.Count == 0) || Stopwatch.GetTimestamp() < nextProfile) return;
        nextProfile = Stopwatch.GetTimestamp() + Stopwatch.Frequency / (WatchGames ? 5 : 2);
        string name;
        IntPtr foreground = GetForegroundWindow();
        if (!ReadGameWindow(foreground, ref previousPid, out name)) return;
        int[] values = null;
        if (name != null) profiles.TryGetValue(name, out values);
        verifiedGame = Shortcuts.DetectGames && name != null && PackagedGame(previousPid);
        if (foreground != GetForegroundWindow())
        {
            previousPid = 0;
            nextProfile = 0;
            UpdateGameInput(null, false);
            ApplyProfile(null);
            return;
        }
        UpdateGameInput(name, values != null);
        ApplyProfile(values);
    }

    // Use the foreground process's Windows package identity, never a nearby loose XML file.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFullName(Microsoft.Win32.SafeHandles.SafeProcessHandle process, ref uint length, System.Text.StringBuilder name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref uint length, System.Text.StringBuilder path);
    [DllImport("kernel32.dll", EntryPoint = "OpenProcess")]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenGameProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    private static extern bool QueryGameImage(Microsoft.Win32.SafeHandles.SafeProcessHandle process, int flags, System.Text.StringBuilder path, ref uint length);

    private static bool PackagedGame(int pid)
    {
        try
        {
            using (var handle = OpenGameProcess(0x1000, false, pid))
            {
                if (handle.IsInvalid) return false;
                var name = new System.Text.StringBuilder(256);
                uint n = 256;
                if (GetPackageFullName(handle, ref n, name) != 0) return false;
                var root = new System.Text.StringBuilder(1024);
                var exe = new System.Text.StringBuilder(1024);
                n = 1024;
                if (GetPackagePathByFullName(name.ToString(), ref n, root) != 0) return false;
                n = 1024;
                if (!QueryGameImage(handle, 0, exe, ref n)) return false;
                using (var file = File.OpenRead(Path.Combine(root.ToString(), "MicrosoftGame.config")))
                    return GameManifest(file, root.ToString(), exe.ToString());
            }
        }
        catch (Exception) { return false; }
    }

    internal static bool GameManifest(Stream file, string root, string exe)
    {
        var xml = new System.Xml.XmlDocument { XmlResolver = null };
        using (var reader = System.Xml.XmlReader.Create(file, new System.Xml.XmlReaderSettings {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144 }))
            xml.Load(reader);
        var title = xml.SelectSingleNode("/Game/TitleId");
        uint id;
        if (title == null || !uint.TryParse(title.InnerText, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out id) || id == 0) return false;
        string prefix = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        if (!exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (System.Xml.XmlElement entry in xml.SelectNodes("/Game/ExecutableList/Executable"))
        {
            string path = entry.GetAttribute("Name");
            if (path.Length > 0 && !Path.IsPathRooted(path) &&
                string.Equals(Path.GetFullPath(Path.Combine(prefix, path)), exe, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static bool ReadGameWindow(IntPtr window, ref int previousPid, out string name)
    {
        int pid;
        name = null;
        if (GetWindowThreadProcessId(window, out pid) != 0)
        {
            if (pid == previousPid && pid != 0) return false;
            try
            {
                using (var process = Process.GetProcessById(pid)) name = process.ProcessName;
            }
            catch (Exception) { pid = 0; name = null; }
        }
        else pid = 0;
        previousPid = pid;
        return true;
    }
}
