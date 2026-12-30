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
        }
        catch (Exception) { }
    }

    internal void ManageProfile(IWin32Window owner, bool remove)
    {
        if (testSource != IntPtr.Zero) return;
        using (var picker = new OpenFileDialog { Filter = "遊戲執行檔|*.exe", Title = remove ? "移除遊戲設定" : "儲存目前浮窗設定" })
        {
            if (picker.ShowDialog(owner) != DialogResult.OK) return;
            string name = Path.GetFileNameWithoutExtension(picker.FileName);
            previousPid = 0;
            ApplyProfile(null);
            int font = 0;
            if (!remove)
            {
                using (var options = new Form { Text = name + " · 遊戲設定", ClientSize = new Size(425, 202),
                    StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                    MaximizeBox = false, MinimizeBox = false })
                {
                    var fonts = new ComboBox { Left = 16, Top = 90, Width = 380, DropDownStyle = ComboBoxStyle.DropDownList };
                    fonts.Items.AddRange(GameFonts);
                    fonts.SelectedIndex = profiles.ContainsKey(name) && profiles[name].Length == 24 ? profiles[name][22] : 0;
                    var ok = new Button { Left = 290, Top = 145, Width = 105, Height = 34, Text = "儲存", DialogResult = DialogResult.OK };
                    options.Controls.AddRange(new Control[] { new Label { Left = 16, Top = 12, Width = 395, Height = 74,
                        Text = "套用目前的位置、大小、行數、外觀、動畫及更新率。翻譯與拼音沿用目前的顯示偏好，仍受全域開關限制。\r\n選擇遊戲用字型" }, fonts, ok });
                    if (options.ShowDialog(owner) != DialogResult.OK) return;
                    font = fonts.SelectedIndex;
                }
            }
            var values = CaptureProfile(font);
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(ProfilePath))
                    if (remove) { key.DeleteValue(name, false); profiles.Remove(name); }
                    else { key.SetValue(name, string.Join(",", values)); profiles[name] = values; }
                MessageBox.Show(owner, name + (remove ? " 設定已移除" : " 設定已儲存"));
            }
            catch (Exception) { MessageBox.Show(owner, "無法更新遊戲設定。"); }
        }
    }

    private void ApplyProfile(int[] values)
    {
        if (activeProfile == values) return;
        if (activeProfile == null) home = Bounds;
        activeProfile = values;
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

    internal bool SetAutoGameMode(bool enabled)
    {
        Shortcuts.AutoGameMode = enabled;
        previousPid = 0;
        nextProfile = 0;
        if (!enabled) UpdateGameInput(null, false);
        else CheckProfile();
        SaveShortcuts();
        return enabled;
    }

    private void UpdateGameInput(string name, bool configured)
    {
        bool before = Shortcuts.GameMode;
        if (!Shortcuts.UpdateForeground(name, configured))
            Hint("遊戲模式已關閉", "無法恢復滑鼠編輯，請重新指定快捷鍵。");
        if (before == Shortcuts.GameMode) return;
        mousePressed = false;
        editGeneration++;
        RefreshEditCommands();
    }

    private void CheckProfile()
    {
        if ((!Shortcuts.AutoGameMode && profiles.Count == 0) || Stopwatch.GetTimestamp() < nextProfile) return;
        nextProfile = Stopwatch.GetTimestamp() + Stopwatch.Frequency / (Shortcuts.AutoGameMode ? 5 : 2);
        string name;
        if (!ReadGameWindow(GetForegroundWindow(), ref previousPid, out name)) return;
        int[] values = null;
        if (name != null) profiles.TryGetValue(name, out values);
        UpdateGameInput(name, values != null);
        ApplyProfile(values);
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
