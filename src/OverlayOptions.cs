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

    private const string Corrections = @"Software\SpotifyLyricsOverlay\ReadingOverrides";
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
    private Rectangle home;
    private IntPtr previousWindow;
    private long nextProfile;
    private int pressure;
    private volatile int minimumFrame;
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    internal static bool ValidProfile(int[] values)
    {
        return values != null && values.Length == 6 && values[2] > 0 && values[2] <= 8192 &&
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
                    int[] values = new int[6];
                    var parts = (key.GetValue(name) as string ?? "").Split(',');
                    if (parts.Length == 6 && parts.Select((x,i) => int.TryParse(x, out values[i])).All(x => x) &&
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
            ApplyProfile(null);
            var values = new[] { Left, Top, Width, Height, textSize, textOpacity };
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
        var target = values == null ? home : new Rectangle(values[0], values[1], values[2], values[3]);
        Bounds = Screen.AllScreens.Any(x => x.Bounds.IntersectsWith(target)) ? target : home;
        shownDots = -1;
    }

    private void CheckProfile()
    {
        if (profiles.Count == 0 || Stopwatch.GetTimestamp() < nextProfile) return;
        nextProfile = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
        IntPtr window = GetForegroundWindow();
        if (window == previousWindow) return;
        int pid;
        int[] values = null;
        try
        {
            if (GetWindowThreadProcessId(window, out pid) != 0)
                using (var process = Process.GetProcessById(pid)) profiles.TryGetValue(process.ProcessName, out values);
        }
        catch (Exception) { window = IntPtr.Zero; }
        previousWindow = window;
        ApplyProfile(values);
    }
}
