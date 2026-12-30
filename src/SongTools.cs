using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class SyncedLyrics
{
    private static string LocalRevisionPath(Track track, string identity)
    {
        return Path.Combine(StoreRoot, "LocalEdits", Hash(track.Key + "\n" + identity) + ".lyrics.gz");
    }

    internal List<Line> LocalRevision(Track track, List<Line> original)
    {
        string identity = original[0].LocalIdentity;
        if (identity == null) return original;
        int variant;
        var rows = ReadLyricsFile(LocalRevisionPath(track, identity), true, out variant, null, true);
        if (rows == null) return original;
        rows[0].LocalIdentity = identity;
        return rows;
    }

    private bool StillCurrent(Track track, List<Line> expected)
    {
        return !stopped && latestTrack != null && latestTrack.Key == track.Key &&
            activeTrack == track.Key && Lines == expected && lookup == null && pendingRows == null;
    }

    internal bool ApplySelection(Track track, List<Line> expected, List<Line> rows, bool keep)
    {
        if (!StillCurrent(track, expected) || rows == null || rows.Count == 0 || !UseDisk) return false;
        string identity = expected != null && expected[0].Source == 0 ? expected[0].LocalIdentity : null;
        if (rows.Any(r => (r.Source == 0) != (identity != null)) ||
            (identity == null && Provider != Automatic && rows[0].Source != Provider)) return false;
        if (keep && (track.Length <= 0 || (identity == null && QueryFor(track) != track) ||
            !WriteLyricsFile(track, rows, 0, DateTime.UtcNow, true, identity))) return false;
        rows[0].LocalIdentity = identity;
        RememberVariant(track.Key, 0);
        Remember(track.Key, rows, DateTime.UtcNow);
        loadStatus = keep ? " · 本機校正" : " · 手動套用";
        SetTrack(latestTrack, rows, replaceNow: true);
        return true;
    }

    private static DataGridView SongGrid(params string[] labels)
    {
        var grid = new DataGridView { Dock = DockStyle.Fill, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = Color.White,
            RowTemplate = { Height = 30 }, ColumnHeadersHeight = 32 };
        foreach (string label in labels)
        {
            int i = grid.Columns.Add(label, label);
            grid.Columns[i].SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        return grid;
    }

    private static Button ToolButton(FlowLayoutPanel bar, string title, Action click)
    {
        var button = new Button { Text = title, AutoSize = true, Height = 32 };
        button.Click += delegate { click(); };
        bar.Controls.Add(button);
        return button;
    }

    internal void CompareVersions(IWin32Window owner)
    {
        var track = latestTrack;
        var expected = Lines;
        if (track == null || lookup != null || pendingRows != null || track.Length <= 0 ||
            (expected != null && expected[0].Source == 0))
        {
            MessageBox.Show(owner, "請等曲目與歌詞查詢完成。本機 LRC 優先，不會上網比較。");
            return;
        }
        Track query = QueryFor(track);
        int provider = Provider, translation = Translation;
        using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        using (var form = new Form { Text = "比較版本 · " + Title, Width = 940, Height = 610,
            StartPosition = FormStartPosition.CenterParent, MinimumSize = new Size(620, 420) })
        {
            var grid = SongGrid("來源", "首句（秒）", "行數", "原始逐字", "譯文覆蓋", "品質 / 100", "同步依據");
            grid.ReadOnly = true;
            grid.MultiSelect = false;
            grid.Dock = DockStyle.Top;
            grid.Height = 183;
            var preview = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, Font = form.Font };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50 };
            var status = new Label { Dock = DockStyle.Top, Height = 46, Text = "正在查詢…　品質依錄音版本、時間、完整度、原始逐字和譯文評估。" };
            form.Controls.AddRange(new Control[] { preview, grid, status, bar });
            Func<List<Line>> selected = () => grid.CurrentRow == null ? null : grid.CurrentRow.Tag as List<Line>;
            var ratings = new Dictionary<List<Line>, Quality>();
            Func<List<Line>,string[]> describe = lines =>
            {
                bool japanese = JapaneseArtist(track.Artist) || lines.Any(x => ContainsKana(x.Text));
                return new[] { ratings[lines].Summary, "" }.Concat(lines.Select(r =>
                    string.Format("{0,7:F2}    {1}   {2}", r.Seconds, r.Display,
                        SmartLanguage ? UsefulTranslation(r, japanese) : r.Chinese))).ToArray();
            };
            // SelectionChanged fires before CurrentRow moves to the clicked cell.
            grid.CurrentCellChanged += delegate
            {
                var rows = selected();
                preview.Lines = rows == null ? new string[0] : describe(rows);
            };
            Action<bool> choose = keep =>
            {
                var rows = selected();
                if (rows == null) return;
                if (keep && MessageBox.Show(form, "取代這首歌的永久校正？", form.Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                if (Provider != provider || Translation != translation || !ApplySelection(track, expected, rows, keep))
                { MessageBox.Show(form, "無法套用，請確認曲目、來源與手動搜尋設定。"); return; }
                form.Close();
            };
            ToolButton(bar, "暫時套用", () => choose(false));
            ToolButton(bar, "永久保留", () => choose(true));
            ToolButton(bar, "關閉", form.Close);
            form.FormClosing += delegate { cancel.Cancel(); };
            form.Shown += async delegate
            {
                var token = cancel.Token;
                try
                {
                    var shown = new Dictionary<int,List<Line>>();
                    var order = provider == Automatic ? ComparisonOrder() : new[] { provider };
                    for (int pass = 0; pass < 2; pass++)
                    foreach (int id in order)
                    {
                        if (token.IsCancellationRequested || !StillCurrent(track, expected)) break;
                        if (pass > 0 && (id == Lrclib || !shown.ContainsKey(id))) continue;
                        int skip = pass;
                        List<Line> rows;
                        try
                        {
                            rows = await Task.Run(() => StripCredits(FromSource(id, query, token, skip), query), token);
                        }
                        catch (Exception error)
                        {
                            if (ServiceError(error)) continue;
                            throw;
                        }
                        if (token.IsCancellationRequested || form.IsDisposed || !StillCurrent(track, expected)) break;
                        if (rows == null || rows.Count == 0 || rows.Last().Seconds > track.Length + 3) continue;
                        if (pass > 0 && rows.Count == shown[id].Count && rows.Zip(shown[id],
                            (a,b) => a.Text == b.Text && a.Seconds == b.Seconds && a.Chinese == b.Chinese &&
                            a.Reading == b.Reading && a.Words == null && b.Words == null).All(same => same)) continue;
                        shown[id] = rows;
                        bool chinese = !JapaneseArtist(track.Artist) && ChineseLyrics(rows);
                        bool japanese = JapaneseArtist(track.Artist) || rows.Any(x => ContainsKana(x.Text));
                        foreach (var row in rows) row.PrepareDisplay(chinese, SmartLanguage, japanese);
                        var first = rows.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Text));
                        if (first == null) continue;
                        var initial = await Task.Run(() => RateVersion(rows, track.Length, new List<Line>[0], japanese));
                        if (form.IsDisposed || !StillCurrent(track, expected)) break;
                        ratings[rows] = initial;
                        int n = grid.Rows.Add(Providers[id] + (pass == 0 ? "" : " ②"), first.Seconds.ToString("F2"), rows.Count,
                            TimedShare(rows).ToString("P0"), initial.NeedsTranslation ? initial.TranslationCoverage.ToString("P0") : "不適用",
                            initial.Total, "證據不足");
                        grid.Rows[n].Tag = rows;
                        if (n == 0) preview.Lines = describe(rows);
                    }
                    if (form.IsDisposed) return;
                    if (!StillCurrent(track, expected)) { status.Text = "曲目已變更，請重新開啟。"; return; }
                    if (grid.Rows.Count == 0) { status.Text = "目前沒有其他可用版本。"; return; }
                    var versions = ratings.Keys.ToList();
                    bool artist = JapaneseArtist(track.Artist);
                    var final = await Task.Run(() => versions.ToDictionary(v => v,
                        v => RateVersion(v, track.Length, versions, artist)));
                    if (form.IsDisposed) return;
                    if (!StillCurrent(track, expected)) { status.Text = "曲目已變更，請重新開啟。"; return; }
                    ratings = final;
                    int high = ratings.Values.Max(x => x.Total);
                    foreach (DataGridViewRow item in grid.Rows)
                    {
                        var info = ratings[(List<Line>)item.Tag];
                        item.Cells[5].Value = info.Total + (info.Total == high && versions.Count > 1 ? " ★" : "");
                        item.Cells[6].Value = info.References == 0 ? "證據不足" : info.References + " 個來源";
                        item.Cells[5].ToolTipText = info.Summary;
                    }
                    if (selected() != null) preview.Lines = describe(selected());
                    status.Text = "★ 為目前最高分。同步依跨來源時間比對，並非實測準確率。選取版本可看分項，不會自動套用。";
                }
                catch (Exception) { if (!form.IsDisposed) status.Text = "查詢已中止，仍可選擇已取得的版本。"; }
            };
            form.ShowDialog(owner);
        }
    }

    internal static Line Revise(Line source, double time, string original, string translation, string reading)
    {
        var row = source.QueueCopy();
        double delta = time - source.Seconds;
        row.Seconds = time;
        if (original != source.Display)
        {
            row.Text = original;
            row.Words = null;
            row.ReadingEnds = null;
            if (reading == source.Reading) reading = null;
            row.ReadingChecked = row.ManualReading = false;
            row.ReviewedSource = null;
        }
        else if (delta != 0 && row.Words != null)
            row.Words = ShiftWords(row.Words, delta);
        row.Chinese = string.IsNullOrWhiteSpace(translation) ? null : translation;
        if ((reading ?? "") != (row.Reading ?? "") || original != source.Display)
        {
            row.Reading = string.IsNullOrWhiteSpace(reading) ? null : reading;
            row.ManualReading = row.ReadingChecked = row.Reading != null;
            row.ReviewedSource = row.Reading;
            row.ReadingEnds = null;
        }
        row.PrepareDisplay(false);
        return row;
    }

    internal void EditCues(IWin32Window owner)
    {
        Track track = latestTrack;
        var expected = Lines;
        if (track == null || !HasLyrics || lookup != null || pendingRows != null || track.Length <= 0)
        { MessageBox.Show(owner, "請先播放有歌詞的歌曲並等待載入完成。"); return; }
        var initial = expected.Select(x => x.QueueCopy()).ToList();
        using (var form = new Form { Text = "逐句校正 · " + Title, Width = 960, Height = 580,
            MinimumSize = new Size(720, 420), StartPosition = FormStartPosition.CenterParent })
        {
            var grid = SongGrid("時間（秒）", "原文", "翻譯", "拼音");
            grid.Columns[0].FillWeight = 40;
            grid.MultiSelect = true;
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 78 };
            var tip = new Label { Dock = DockStyle.Top, Height = 34,
                Text = "雙擊修改。Ctrl 或 Shift 可多選整段。修改原文後該句會取消原逐字時間。原始 LRC 不會被覆寫。" };
            form.Controls.AddRange(new Control[] { grid, tip, bar });
            var history = new List<object[][]>();
            Func<object[][]> snapshot = () => grid.Rows.Cast<DataGridViewRow>().Select(r =>
                new object[] { r.Tag, r.Cells[0].Value, r.Cells[1].Value, r.Cells[2].Value, r.Cells[3].Value }).ToArray();
            Action remember = () =>
            {
                if (history.Count >= 20) history.RemoveAt(0);
                history.Add(snapshot());
            };
            Action<object[][]> show = data =>
            {
                grid.Rows.Clear();
                foreach (var values in data)
                {
                    int i = grid.Rows.Add(values[1], values[2], values[3], values[4]);
                    grid.Rows[i].Tag = values[0];
                }
            };
            var baseline = initial.Select(x => new object[] { x, x.Seconds.ToString("0.###"), x.Display, x.Chinese, x.Reading }).ToArray();
            show(baseline);
            if (index >= 0 && index < grid.RowCount) grid.CurrentCell = grid.Rows[index].Cells[0];
            grid.CellBeginEdit += delegate { remember(); };
            var step = new NumericUpDown { Minimum = 0.01m, Maximum = 60, Value = 0.1m,
                DecimalPlaces = 2, Increment = 0.05m, Width = 77 };
            bar.Controls.Add(step);
            Action<int> shift = sign =>
            {
                if (!grid.EndEdit() || grid.SelectedRows.Count == 0) return;
                remember();
                foreach (DataGridViewRow r in grid.SelectedRows)
                {
                    decimal time;
                    if (decimal.TryParse(Convert.ToString(r.Cells[0].Value), out time))
                        r.Cells[0].Value = (time + sign * step.Value).ToString("0.###");
                }
            };
            ToolButton(bar, "提前", () => shift(-1));
            ToolButton(bar, "延後", () => shift(1));
            ToolButton(bar, "刪除選取", delegate
            {
                grid.EndEdit();
                remember();
                foreach (var r in grid.SelectedRows.Cast<DataGridViewRow>().ToArray()) grid.Rows.Remove(r);
            });
            ToolButton(bar, "復原", delegate
            {
                grid.EndEdit();
                if (history.Count == 0) return;
                show(history.Last());
                history.RemoveAt(history.Count - 1);
            });
            ToolButton(bar, "還原開啟時版本", delegate { remember(); show(baseline); });
            ToolButton(bar, "儲存校正", delegate
            {
                if (!grid.EndEdit()) return;
                var edited = new List<Line>();
                foreach (DataGridViewRow r in grid.Rows)
                {
                    double time;
                    if (!double.TryParse(Convert.ToString(r.Cells[0].Value), NumberStyles.Float, CultureInfo.CurrentCulture, out time) ||
                        double.IsNaN(time) || time < 0 || time > track.Length + 3 ||
                        (edited.Count > 0 && time <= edited.Last().Seconds))
                    {
                        grid.CurrentCell = r.Cells[0];
                        MessageBox.Show(form, "時間必須依序遞增，且在曲長範圍內。"); return;
                    }
                    edited.Add(Revise((Line)r.Tag, time, Convert.ToString(r.Cells[1].Value),
                        Convert.ToString(r.Cells[2].Value), Convert.ToString(r.Cells[3].Value)));
                }
                if (!edited.Any(r => !string.IsNullOrWhiteSpace(r.Text)))
                { MessageBox.Show(form, "至少保留一行有效歌詞。"); return; }
                if (MessageBox.Show(form, "儲存至本機並取代這首歌的校正版本？", form.Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                if (!ApplySelection(track, expected, edited, true))
                { MessageBox.Show(form, "無法儲存，請確認目前曲目、手動搜尋設定及資料夾權限。"); return; }
                form.Close();
            });
            ToolButton(bar, "取消", form.Close);
            form.ShowDialog(owner);
        }
    }
}
