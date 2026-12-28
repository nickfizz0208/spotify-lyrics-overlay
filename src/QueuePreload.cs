using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

internal sealed partial class SyncedLyrics
{
    private static Condition Kind(ControlType type)
    {
        return new PropertyCondition(AutomationElement.ControlTypeProperty, type);
    }

    // Read only the queue panel. Never open it, move focus, or infer order from a playlist.
    internal static Track ReadQueue(Track current)
    {
        foreach (var process in Process.GetProcessesByName("Spotify"))
        using (process)
        {
            IntPtr handle = process.MainWindowHandle;
            if (handle == IntPtr.Zero) continue;
            var root = AutomationElement.FromHandle(handle);
            var panel = root.FindFirst(TreeScope.Descendants, new AndCondition(Kind(ControlType.Pane),
                new OrCondition(new[] { "佇列", "播放佇列", "Queue", "Play queue", "播放队列", "再生キュー", "대기열" }
                    .Select(x => (Condition)new PropertyCondition(AutomationElement.NameProperty, x)).ToArray())));
            if (panel == null) continue;
            var grids = panel.FindAll(TreeScope.Descendants, Kind(ControlType.DataGrid));
            if (grids.Count < 2) continue;
            var now = QueueRow(grids[0]);
            if (!SameQueueSong(now, current)) continue;
            return QueueRow(grids[1]);
        }
        return null;
    }

    private static Track QueueRow(AutomationElement grid)
    {
        var row = grid.FindFirst(TreeScope.Descendants, Kind(ControlType.TreeItem));
        if (row == null) return null;
        string title = row.Current.Name;
        var artist = row.FindFirst(TreeScope.Descendants, Kind(ControlType.Hyperlink));
        if (artist == null || string.IsNullOrWhiteSpace(title) || title.Length > 300) return null;
        string name = artist.Current.Name;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200) return null;
        return new Track { Title = title.Trim(), Artist = name.Trim(), Album = "", Player = SpotifyPlayer };
    }

    internal static bool SameQueueSong(Track hint, Track actual)
    {
        return hint != null && actual != null && actual.Player == SpotifyPlayer &&
            string.Equals(hint.Title, actual.Title, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(hint.Artist, actual.Artist, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(hint.Artist, ArtistSeparator.Split(actual.Artist)[0].Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private bool checkingQueue;
    private DateTime nextQueueRead, preloadExpiry;
    private string preloadOwner, preloadMode;
    private Track candidate;
    private List<Line> prepared;
    private CancellationTokenSource warmup;

    private string QueueMode()
    {
        return Provider + ":" + Translation + ":" + Romanize + ":" + Karaoke + ":" + string.Join("", SourceOrder);
    }

    private void CancelWarmup()
    {
        var old = warmup;
        warmup = null;
        if (old != null) old.Cancel();
    }

    private void DropPreload()
    {
        CancelWarmup();
        candidate = null;
        prepared = null;
        preloadOwner = null;
        nextQueueRead = DateTime.MinValue;
    }

    private List<Line> TakePreload(Track track)
    {
        if (candidate == null || preloadOwner == track.Key || !SameQueueSong(candidate, track) || track.Length <= 0) return null;
        var rows = prepared;
        bool valid = DateTime.UtcNow < preloadExpiry &&
            preloadMode == QueueMode() && ValidRecording(rows, track.Length);
        DropPreload();
        return valid ? rows : null;
    }

    internal static bool ValidRecording(List<Line> rows, double duration)
    {
        return rows != null && rows.Count > 0 && duration > 0 && rows[0].RecordingLength > 0 &&
            Math.Abs(rows[0].RecordingLength - duration) <= 3 && rows.Last().Seconds <= duration + 3;
    }

    private async void PollQueue(Track current)
    {
        if (current == null || current.Player != SpotifyPlayer || !current.Playing || !UseDisk ||
            lookup != null || checkingQueue || DateTime.UtcNow < nextQueueRead) return;
        checkingQueue = true;
        nextQueueRead = DateTime.UtcNow.AddSeconds(6);
        try
        {
            var next = await Task.Run(() => ReadQueue(current));
            if (stopped || activeTrack != current.Key || lookup != null) return;
            if (next == null || SameQueueSong(next, current))
            {
                DropPreload();
                nextQueueRead = DateTime.UtcNow.AddSeconds(8);
                return;
            }
            if (preloadOwner == current.Key && SameQueueSong(candidate, next) &&
                preloadMode == QueueMode() && DateTime.UtcNow < preloadExpiry) return;
            StartWarmup(current, next);
        }
        catch (Exception error) { Debug.WriteLine(error.GetType().Name); }
        finally { checkingQueue = false; }
    }

    private async void StartWarmup(Track current, Track next)
    {
        await WarmQueue(current, next);
    }

    internal async Task WarmQueue(Track current, Track next)
    {
        DropPreload();
        nextQueueRead = DateTime.UtcNow.AddSeconds(6);
        preloadOwner = current.Key;
        candidate = next;
        preloadMode = QueueMode();
        preloadExpiry = DateTime.UtcNow.AddMinutes(1);
        if (cache.Any(p => p.Value.Lines != null && p.Key.StartsWith(next.Title + "\n" + next.Artist + "\n", StringComparison.Ordinal))) return;
        var request = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        warmup = request;
        var token = request.Token;
        try
        {
            if (DateTime.UtcNow < BlockedUntil(Provider)) return;
            var batch = new CatalogBatch((id, ct, show, skip) => FromSource(id, next, ct, skip, show));
            await networkSlots.WaitAsync(token);
            List<Line> rows;
            try { rows = await Task.Run(() => download == null ? Fetch(next, token, delegate { }, batch) : download(next, token), token); }
            finally { networkSlots.Release(); }
            if (rows == null || rows.Count == 0 || rows[0].RecordingLength <= 0 || rows.Any(x => x.Source == 0)) return;
            token.ThrowIfCancellationRequested();
            if (warmup != request || preloadMode != QueueMode()) return;
            if (Translation != OriginalOnly) FillRepeated(rows);
            // A skip during pronunciation or translation can already use the timed original.
            prepared = rows.Select(x => x.QueueCopy()).ToList();
            if (Romanize)
            {
                bool japanese = JapaneseArtist(next.Artist) || rows.Any(x => ContainsKana(x.Text));
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    if (warmup != request || preloadMode != QueueMode()) return;
                    var work = BackgroundReading(row.Text, japanese, row.Reading);
                    if (work == null) break;
                    var reading = await work;
                    row.Reading = row.ReviewedSource = reading.Item1;
                    row.ReadingEnds = reading.Item2;
                    row.ReadingChecked = true;
                }
            }
            token.ThrowIfCancellationRequested();
            if (warmup != request || preloadMode != QueueMode()) return;
            if (Translation == OnlineTranslation && rows.Any(x => x.Chinese == null))
            {
                prepared = rows.Select(x => x.QueueCopy()).ToList();
                // Isolate translation callbacks and cue position from the playing song.
                var worker = new SyncedLyrics { Translation = OnlineTranslation };
                await worker.TranslateMissing(rows, token, TranslateBatch);
            }
            token.ThrowIfCancellationRequested();
            if (warmup != request || preloadMode != QueueMode()) return;
            prepared = rows;
            preloadExpiry = DateTime.UtcNow.AddMinutes(15);
        }
        catch (Exception error) { Debug.WriteLine(error.GetType().Name); }
        finally
        {
            if (warmup == request) warmup = null;
            request.Dispose();
        }
    }
}
