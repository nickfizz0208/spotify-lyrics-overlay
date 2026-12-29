using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class Overlay
{
    private PlaybackMetrics metrics;

    internal sealed class PlaybackMetrics
    {
        private readonly double[] intervals = new double[120];
        private readonly double[] paints = new double[120];
        private int count, cursor;
        private long last, changed;
        internal long FirstLine = -1;

        internal void Switch()
        {
            changed = Stopwatch.GetTimestamp();
            FirstLine = -1;
            last = 0;
        }

        internal void Record(long start, long elapsed, bool sliding, bool sung)
        {
            if (sung && changed != 0)
            {
                FirstLine = (start + elapsed - changed) * 1000 / Stopwatch.Frequency;
                changed = 0;
            }
            if (sliding && last != 0 && start > last)
            {
                intervals[cursor] = (start - last) * 1000.0 / Stopwatch.Frequency;
                paints[cursor] = elapsed * 1000.0 / Stopwatch.Frequency;
                cursor = (cursor + 1) % intervals.Length;
                count = Math.Min(count + 1, intervals.Length);
            }
            last = sliding ? start : 0;
        }

        internal string Report()
        {
            if (count == 0) return "等待換行…";
            var gaps = intervals.Take(count).OrderBy(x => x).ToArray();
            var draws = paints.Take(count).OrderBy(x => x).ToArray();
            int p95 = (count * 95 - 1) / 100;
            return string.Format("最近 {0} 個換行幀間隔   {1:F1} FPS\r\n間隔 P50 / P95   {2:F2} / {3:F2} ms\r\n繪圖 P95   {4:F2} ms",
                count, 1000 / gaps.Average(), gaps[count / 2], gaps[p95], draws[p95]);
        }
    }

    internal void ShowMetrics(IWin32Window owner)
    {
        using (var dialog = new Form { Text = "效能診斷", Width = 490, Height = 300, StartPosition = FormStartPosition.CenterParent })
        using (var timer = new Timer { Interval = 500 })
        {
            var label = new Label { Dock = DockStyle.Fill, Padding = new Padding(16), UseMnemonic = false };
            dialog.Controls.Add(label);
            metrics = new PlaybackMetrics();
            EventHandler refresh = delegate
            {
                label.Text = metrics.Report() + "\r\n偵測切歌至首句（含前奏）  " +
                    (metrics.FirstLine < 0 ? "等待切歌或首句" : metrics.FirstLine + " ms") +
                    "\r\n\r\n" + syncedLyrics.Status + "\r\n" + syncedLyrics.QueueStatus;
            };
            timer.Tick += refresh;
            try { refresh(null, EventArgs.Empty); timer.Start(); dialog.ShowDialog(owner); }
            finally { timer.Stop(); metrics = null; }
        }
    }
}

internal sealed partial class SyncedLyrics
{
    private static string CorrectionFolder { get { return Path.Combine(StoreRoot, "Corrections"); } }

    private sealed class Pin
    {
        internal string Path, Label;
        public override string ToString() { return Label; }
    }

    private Pin InspectPin(string path, string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[A-F0-9]{64}\.lyrics\.gz\z")) return null;
        string key = null;
        int variant;
        var rows = ReadLyricsFile(path, true, out variant, id => key = id);
        if (rows == null || variant != 0 || (key != null && Hash(key) + ".lyrics.gz" != name)) return null;
        string label = key == null ? "舊版 · " + name.Substring(0, 8) + " · " + rows[0].Text :
            string.Join(" · ", key.Split('\n').Take(3));
        return new Pin { Path = path, Label = label.Substring(0, Math.Min(160, label.Length)) };
    }

    // Preserve the hashed filename, validate the exact staged bytes and never
    // replace an existing correction or backup during a bulk transfer.
    internal int CopyPins(string folder, bool import)
    {
        string from = import ? folder : CorrectionFolder, to = import ? CorrectionFolder : folder;
        Directory.CreateDirectory(to);
        int copied = 0;
        foreach (string path in Directory.EnumerateFiles(from, "*.lyrics.gz"))
        {
            string name = Path.GetFileName(path), target = Path.Combine(to, name);
            if (File.Exists(target) || new FileInfo(path).Length > 1024 * 1024 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            string temp = Path.Combine(to, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(path, temp);
                if (InspectPin(temp, name) == null) continue;
                File.Move(temp, target);
                copied++;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return copied;
    }

    internal void ManageCorrections(IWin32Window owner)
    {
        using (var dialog = new Form { Text = "管理校正", Width = 580, Height = 380, StartPosition = FormStartPosition.CenterParent })
        {
            var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48 };
            var remove = new Button { Text = "取消保留", AutoSize = true };
            var save = new Button { Text = "匯出全部", AutoSize = true };
            var load = new Button { Text = "匯入資料夾", AutoSize = true };
            bar.Controls.AddRange(new Control[] { remove, save, load });
            dialog.Controls.Add(list);
            dialog.Controls.Add(bar);
            Func<Task> refresh = async () =>
            {
                bar.Enabled = false;
                try
                {
                    var pins = await Task.Run(() =>
                    {
                        Directory.CreateDirectory(CorrectionFolder);
                        return Directory.EnumerateFiles(CorrectionFolder, "*.lyrics.gz")
                            .Select(path => InspectPin(path, Path.GetFileName(path))).Where(p => p != null)
                            .OrderBy(p => p.Label).ToArray();
                    });
                    if (!dialog.IsDisposed) list.DataSource = pins;
                }
                catch (Exception) { if (!dialog.IsDisposed) MessageBox.Show(dialog, "無法讀取校正資料夾。"); }
                finally { if (!dialog.IsDisposed) bar.Enabled = true; }
            };
            dialog.Shown += async delegate { await refresh(); };
            remove.Click += async delegate
            {
                var pin = list.SelectedItem as Pin;
                if (pin == null || MessageBox.Show(dialog, "取消保留「" + pin.Label + "」？目前播放及一般快取不變。",
                    "取消保留", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                try { File.Delete(pin.Path); }
                catch (Exception) { MessageBox.Show(dialog, "無法取消保留。"); }
                await refresh();
            };
            EventHandler transfer = async (sender, args) =>
            {
                bool importing = sender == load;
                using (var picker = new FolderBrowserDialog { Description = importing ? "選擇校正備份資料夾" : "選擇備份位置（含歌曲資訊與歌詞）" })
                {
                    if (picker.ShowDialog(dialog) != DialogResult.OK) return;
                    string folder = picker.SelectedPath;
                    bar.Enabled = false;
                    try
                    {
                        int count = await Task.Run(() => CopyPins(folder, importing));
                        if (!dialog.IsDisposed) MessageBox.Show(dialog, (importing ? "已匯入 " : "已匯出 ") + count +
                            " 首。略過重複或無效的檔案。");
                    }
                    catch (Exception) { if (!dialog.IsDisposed) MessageBox.Show(dialog, "無法完成複製，請檢查資料夾權限。"); }
                    if (!dialog.IsDisposed) await refresh();
                }
            };
            save.Click += transfer;
            load.Click += transfer;
            dialog.ShowDialog(owner);
        }
    }
}
