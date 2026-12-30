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

    private List<Track> snapshot;
    private DateTime snapshotUntil;
    private int snapshotIndex;

    internal static Track NextInOrder(List<Track> order, Track current, ref int index)
    {
        if (order == null || index < 0 || index >= order.Count) return null;
        if (!SameQueueSong(order[index], current))
        {
            if (index + 1 >= order.Count || !SameQueueSong(order[index+1], current)) return null;
            index++;
        }
        return index + 1 < order.Count ? order[index+1] : null;
    }

    // Read only the queue panel. Never open it, move focus, or infer order from a playlist.
    private Track ReadQueue(Track current)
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
            var order = new List<Track> { now };
            var items = grids[1].FindAll(TreeScope.Descendants, Kind(ControlType.TreeItem));
            for (int i = 0; i < Math.Min(items.Count, 5); i++)
            {
                var item = QueueItem(items[i]);
                if (item == null) break;
                order.Add(item);
            }
            snapshot = order;
            snapshotIndex = 0;
            snapshotUntil = DateTime.UtcNow.AddMinutes(20);
            break;
        }
        return DateTime.UtcNow < snapshotUntil ? NextInOrder(snapshot, current, ref snapshotIndex) : null;
    }

    private static Track QueueRow(AutomationElement grid)
    {
        var row = grid.FindFirst(TreeScope.Descendants, Kind(ControlType.TreeItem));
        return QueueItem(row);
    }

    private static Track QueueItem(AutomationElement row)
    {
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
            !string.IsNullOrWhiteSpace(hint.Title) && !string.IsNullOrWhiteSpace(actual.Title) &&
            (string.Equals(hint.Title, actual.Title, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Simplified(hint.Title), Simplified(actual.Title), StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(hint.Artist, actual.Artist, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(hint.Artist) && !string.IsNullOrWhiteSpace(actual.Artist) &&
                ArtistKey(hint.Artist) == ArtistKey(ArtistSeparator.Split(actual.Artist)[0].Trim())));
    }

    private bool checkingQueue;
    private DateTime lastSwitch;
    private int quickSkips, recentHits, observed;
    private double networkMs;

    internal static int QueueDepth(int skips, int hits, int count, double latency)
    {
        if (latency > 4500 || (count >= 4 && hits * 5 >= count * 4)) return 1;
        return skips >= 2 && latency < 2200 ? 3 : 2;
    }

    private void ObserveSwitch(bool hit)
    {
        var now = DateTime.UtcNow;
        quickSkips = (now - lastSwitch).TotalSeconds < 18 ? Math.Min(3, quickSkips + 1) : 0;
        lastSwitch = now;
        if (observed >= 8) { recentHits /= 2; observed /= 2; }
        observed++;
        if (hit) recentHits++;
    }
    private int queueGeneration;

    internal static bool SameQueueRecording(Track a, Track b)
    {
        return SameQueueSong(a, b) && (a.Length <= 0 || b.Length <= 0 || Math.Abs(a.Length - b.Length) <= 3) &&
            (string.IsNullOrWhiteSpace(a.Album) || string.IsNullOrWhiteSpace(b.Album) ||
             string.Equals(a.Album, b.Album, StringComparison.OrdinalIgnoreCase));
    }
    private DateTime nextQueueRead, preloadExpiry;
    private string preloadOwner, preloadMode;
    private Track candidate, following;
    private SyncedLyrics backup;

    internal string QueueStatus
    {
        get { return candidate == null ? "未預載" : (prepared == null ? (warmup == null ? "待確認" : "準備中") : "第 1 首就緒") +
            (backup != null && backup.prepared != null ? " · 第 2 首就緒" : "") +
            (backup != null && backup.backup != null && backup.backup.prepared != null ? " · 第 3 首就緒" : ""); }
    }
    private List<Line> prepared, firstReady;
    private CancellationTokenSource warmup;

    private string QueueMode()
    {
        return SmartLanguage + ":" + QualitySelection + ":" + Provider + ":" + Translation + ":" + Romanize + ":" + Karaoke + ":" + string.Join("", SourceOrder);
    }

    private void CancelWarmup()
    {
        if (backup != null) backup.CancelWarmup();
        queueGeneration++;
        var old = warmup;
        warmup = null;
        if (old != null) old.Cancel();
    }

    private void DropPreload()
    {
        CancelWarmup();
        candidate = following = null;
        backup = null;
        prepared = firstReady = null;
        preloadOwner = null;
        nextQueueRead = DateTime.MinValue;
    }

    private List<Line> TakePreload(Track track, out bool partial)
    {
        partial = false;
        if (backup != null && preloadMode == QueueMode() &&
            !SameQueueRecording(candidate, track))
        {
            var skipped = backup.TakePreload(track, out partial);
            if (skipped != null) DropPreload();
            return skipped;
        }
        if (candidate == null || preloadOwner == track.Key || !SameQueueRecording(candidate, track) || track.Length <= 0) return null;
        var rows = ChoosePrepared(prepared, firstReady, track.Length, out partial);
        bool valid = DateTime.UtcNow < preloadExpiry && preloadMode == QueueMode();
        var ready = backup;
        DropPreload();
        if (valid && ready != null && ready.prepared != null && ready.preloadExpiry > DateTime.UtcNow)
        {
            candidate = ready.candidate;
            prepared = ready.prepared;
            preloadMode = ready.preloadMode;
            preloadExpiry = ready.preloadExpiry;
            backup = ready.backup;
            if (backup != null) backup.preloadOwner = track.Key;
            following = ready.following;
            preloadOwner = track.Key;
        }
        return valid ? rows : null;
    }

    internal static List<Line> ChoosePrepared(List<Line> final, List<Line> early, double duration, out bool partial)
    {
        partial = !ValidRecording(final, duration) && ValidRecording(early, duration);
        return partial ? early : ValidRecording(final, duration) ? final : null;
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
            int generation = queueGeneration;
            Track second = null, third = null;
            var next = await Task.Run(() =>
            {
                var first = SpotifyQueueApi.Read(current, song => second = song, song => third = song);
                if (first != null) return first;
                first = ReadQueue(current);
                if (first != null && snapshotIndex + 2 < snapshot.Count) second = snapshot[snapshotIndex + 2];
                if (first != null && snapshotIndex + 3 < snapshot.Count) third = snapshot[snapshotIndex + 3];
                return first;
            });
            if (generation != queueGeneration || stopped || activeTrack != current.Key || lookup != null) return;
            int depth = QueueDepth(quickSkips, recentHits, observed, networkMs);
            await UpdateQueue(current, next, depth < 2 ? null : second, depth == 3 ? third : null);
        }
        catch (Exception error) { Debug.WriteLine(error.GetType().Name); }
        finally { checkingQueue = false; }
    }

    internal async Task UpdateQueue(Track current, Track next, Track second, Track third = null)
    {
        await UpdatePair(current, next, second);
        var slot = backup;
        if (stopped || slot == null || slot.warmup != null || lookup != null ||
            current.Key != preloadOwner || !SameQueueRecording(candidate, next) ||
            !SameQueueRecording(slot.candidate, second) || preloadMode != QueueMode()) return;
        if (third != null && (SameQueueSong(third, current) || SameQueueSong(third, next) ||
            SameQueueSong(third, second) || networkMs > 4500 || slot.networkMs > 4500)) third = null;
        await slot.UpdatePair(current, second, third);
    }

    private async Task UpdatePair(Track current, Track next, Track second)
    {
        if (next == null || SameQueueSong(next, current))
        {
            DropPreload();
            nextQueueRead = DateTime.UtcNow.AddSeconds(8);
            return;
        }
        if (preloadOwner == current.Key && SameQueueRecording(candidate, next) &&
            preloadMode == QueueMode() && DateTime.UtcNow < preloadExpiry)
        {
            if ((second == null && following == null) || SameQueueRecording(following, second)) return;
            if (backup != null) backup.CancelWarmup();
            backup = null;
            following = second;
            if (warmup == null) await WarmSecond(current, candidate);
            return;
        }
        await WarmPair(current, next, second);
    }

    internal async Task WarmPair(Track current, Track next, Track second)
    {
        var first = WarmQueue(current, next);
        following = second;
        await first;
        await WarmSecond(current, next);
    }

    private async Task WarmSecond(Track current, Track next)
    {
        // Sequential, one speculative request group at a time. Keep each slot's
        // cancellation, early preview and translation callbacks independent.
        if (stopped || candidate != next || preloadOwner != current.Key || following == null ||
            backup != null || SameQueueSong(next, following) || SameQueueSong(current, following) ||
            preloadMode != QueueMode() || lookup != null || DateTime.UtcNow < BlockedUntil(Provider)) return;
        backup = new SyncedLyrics(download, readLocal) { Provider = Provider, Translation = Translation,
            SmartLanguage = SmartLanguage, QualitySelection = QualitySelection,
                    Romanize = Romanize, Karaoke = Karaoke, SourceOrder = SourceOrder, UseDisk = UseDisk,
            cooldowns = cooldowns, serviceCosts = serviceCosts, outageCount = outageCount, slots = slots };
        await backup.WarmQueue(current, following);
    }

    internal async Task WarmQueue(Track current, Track next)
    {
        DropPreload();
        nextQueueRead = DateTime.UtcNow.AddSeconds(6);
        preloadOwner = current.Key;
        candidate = next;
        preloadMode = QueueMode();
        preloadExpiry = DateTime.UtcNow.AddMinutes(1);
        List<Line> cachedRows;
        if (TryGetCachedLyrics(next.Key, DateTime.UtcNow, out cachedRows) && cachedRows != null) return;
        var request = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        warmup = request;
        var token = request.Token;
        try
        {
            if (UseDisk && next.Length > 0)
            {
                bool available = await Task.Run(() =>
                {
                    int variant;
                    return readLocal(next.Key) != null || readLocal(next.Song + "\n0") != null ||
                        ReadCorrection(next) != null || ReadStored(next, out variant) != null || variant > 0;
                }, token);
                if (available || warmup != request || token.IsCancellationRequested) return;
            }
            if (DateTime.UtcNow < BlockedUntil(Provider)) return;
            var batch = new CatalogBatch((id, ct, show, skip) => FromSource(id, next, ct, skip, show));
            // UI ownership is shared with ApplyTrack. Never let a late preview
            // overwrite a newer queue entry or the fully selected recording.
            IProgress<List<Line>> early = new Progress<List<Line>>(lines =>
            {
                if (warmup == request && !token.IsCancellationRequested && prepared == null &&
                    lines != null && lines.Count > 0 && lines[0].RecordingLength > 0 && preloadMode == QueueMode())
                    firstReady = lines;
            });
            await networkSlots.WaitAsync(token);
            var watch = Stopwatch.StartNew();
            List<Line> rows;
            try { rows = await Task.Run(() => download == null ? Fetch(next, token, early.Report, batch) : download(next, token), token); }
            finally
            {
                networkSlots.Release();
                if (!token.IsCancellationRequested)
                    networkMs = networkMs == 0 ? watch.Elapsed.TotalMilliseconds :
                        networkMs * .6 + watch.Elapsed.TotalMilliseconds * .4;
            }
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
                    if (!japanese && !System.Text.RegularExpressions.Regex.IsMatch(row.Text, "[가-힣]")) continue;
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
                await worker.TranslateMissing(rows, token, TranslateBatch, next);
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
