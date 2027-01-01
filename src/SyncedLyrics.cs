using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Windows.Foundation;
using Windows.Media.Control;
using Size = System.Drawing.Size;

internal sealed partial class SyncedLyrics
{
    private const string Timestamp = @"([0-9]{1,4}):([0-5]?[0-9])(?:[.,:]([0-9]{1,3}))?";
    private static readonly Regex TimeTag = new Regex(@"\[" + Timestamp + @"\]", RegexOptions.Compiled);
    private static readonly Regex WordTag = new Regex("<" + Timestamp + ">");
    private static readonly Regex OffsetTag = new Regex(@"\[offset:\s*([+-]?\d+)\]", RegexOptions.IgnoreCase);
    private static readonly Regex ArtistSeparator = new Regex(@",\s*|;\s*|\s+(?:feat(?:uring)?\.?|ft\.?|with|&)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MetadataPunctuation = new Regex(@"[^\p{L}\p{M}\p{N}]+");
    private const string LatinFont = "Segoe UI";
    // Bold system UI faces with smooth antialiasing, matching the YouTube Music lyric view.
    private static readonly string JapaneseFont = ResolveFont("Yu Gothic UI", "Meiryo UI");
    private static readonly string ChineseFont = ResolveFont("Microsoft JhengHei UI", "Microsoft JhengHei");
    private readonly Dictionary<string, CachedLyrics> cache = new Dictionary<string, CachedLyrics>();
    private readonly SpotifyTimeline timeline = new SpotifyTimeline();
    private readonly SemaphoreSlim networkSlots = new SemaphoreSlim(2, 2);
    private readonly Func<Track, CancellationToken, List<Line>> download;
    private readonly Func<string, List<Line>> readLocal;
    private GlobalSystemMediaTransportControlsSessionManager manager;
    private DateTime nextRead, retryAfter;
    private CancellationTokenSource lookup;
    private string lookupError;
    private string loadStatus = "";
    private string activeTrack;
    private string title, artist;
    private DateTimeOffset titleUntil, retryMetadataUntil, mixedUntil;
    private string mixedSong;
    private bool metadataPending, stopped;
    private string lyricFont = LatinFont;
    private Track latestTrack;
    private bool pending, unavailable, playing, reconnect;
    internal const int Intro = -1;
    internal const int Hidden = int.MinValue;
    private int index = Hidden;
    private List<Line> pendingRows;
    internal bool Centered = true;
    // Reading size, colour, opacity / translation equivalents / speed / countdown / reading KTV.
    internal readonly int[] Presentation = { 1, 0, 0, 1, 0, 0, 1, 0, 1 };
    internal static readonly int[] Choices = { 3, 4, 3, 3, 4, 3, 3, 2, 2 };
    private static readonly int[] LayerColors = { 0xffffff, 0x8de6ff, 0xffe399, 0xffb8db };
    private static readonly int[] LayerAlpha = { 223, 175, 128 };
    private static readonly double[] LayerScale = { 0.65, 0.78, 0.92 };
    internal int Countdown { get; private set; }
    internal static int CountIn(List<Line> rows, int next, double at, double duration)
    {
        if (next < 1 || next >= rows.Count || rows[next].Text.Length == 0) return 0;
        double wait = rows[next].Seconds - at;
        if (wait <= 0 || wait > 3 || (duration > 0 && rows[next].Seconds >= duration)) return 0;
        int last = next - 1;
        while (last >= 0 && rows[last].Text.Length == 0) last--;
        if (last < 0 || rows[next].Seconds - VisibleUntil(rows, last, duration) < 4) return 0;
        return (int)Math.Ceiling(wait);
    }
    internal bool Karaoke = true;
    // Sweep lines that only have a start time by spreading the line evenly.
    internal bool EstimateKaraoke = true;
    internal int CleanMode; // 0 normal, 1 on cue, 2 half a second early, 3 one second early

    // .NET Framework may default to SSL 3 and TLS 1.0 without an app config.
    // Kugou refuses those, so also allow TLS 1.1 and 1.2 for lyric lookups.
    static SyncedLyrics()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls11 | SecurityProtocolType.Tls12;
    }

    internal SyncedLyrics(Func<Track, CancellationToken, List<Line>> download = null,
        Func<string, List<Line>> readLocal = null)
    {
        this.download = download;
        // Engines with injected sources (tests) keep the disk out of the picture.
        UseDisk = download == null;
        this.readLocal = readLocal ?? (Func<string, List<Line>>)ReadLocal;
    }

    internal event Action Changed;
    internal bool HasLyrics { get { return Lines != null; } }
    internal bool HasTrack { get { return activeTrack != null; } }
    internal string Title { get { return title; } }
    internal string Artist { get { return artist; } }
    internal string TrackKey { get { return activeTrack; } }
    internal string Status
    {
        get
        {
            if (unavailable) return "暫時無法讀取播放器，會自動重連";
            if (timeline.Waiting) return "已偵測到換歌，等待新曲的播放進度…";
            if (!HasTrack) return IdleStatus;
            if (!playing) return "播放已暫停";
            if (Suppressed) return "影片播放中，歌詞暫時隱藏";
            if (HasLyrics)
            {
                if (latestTrack.Estimated) return "暫用估計進度，等待 Spotify 校正";
                if (index != Hidden)
                {
                    int sourceId = Lines[Math.Max(0, index)].Source;
                    string source = (sourceId == 0 ? "本機" : Providers[sourceId]) + loadStatus;
                    if (offset == 0 && Lines[0].RatePivot > 0) source += " · 分段校時";
                    else if (offset == 0 && Lines[0].AutomaticRate != 0) source += " · 漸進校時";
                    else if (offset == 0 && EffectiveOffset(Lines) != 0)
                        source += " · 自動校時 " + EffectiveOffset(Lines).ToString("+0.00;-0.00") + " 秒";
                    if (Karaoke && EstimateKaraoke && index >= 0 && Lines[index].Words == null)
                        source += " · 估算高亮";
                    if (Translation != OriginalOnly && !Lines.Any(x => !string.IsNullOrEmpty(x.Chinese)))
                        return source + (lookup != null && Translation == OnlineTranslation ? " 翻譯中" : " 僅原文");
                    return source + " 同步中";
                }
                double position = LyricPosition(latestTrack, DateTimeOffset.UtcNow);
                int next = FindLine(Lines, position) + 1;
                while (next < Lines.Count && Lines[next].Text.Length == 0) next++;
                return next == Lines.Count ? "已到歌曲尾段，等待換歌" :
                    "間奏中，約 " + Math.Ceiling((Lines[next].Seconds - position) / latestTrack.Rate) + " 秒後顯示下一句";
            }
            List<Line> lyrics;
            if (TryGetCachedLyrics(activeTrack, DateTime.UtcNow, out lyrics))
                return cache[activeTrack].Instrumental ? "來源標示為純音樂，暫停自動重查" :
                    cache[activeTrack].Rejected ? "未找到符合此錄音的同步歌詞，稍後會重試" : "找不到同步歌詞，稍後會重試";
            if (lookup != null) return "正在查詢同步歌詞…";
            if (DateTime.UtcNow < BlockedUntil(Provider)) return "歌詞服務暫時限制查詢，稍後會重試";
            if (DateTime.UtcNow < retryAfter) return lookupError ?? "歌詞服務暫時連不上";
            return "正在查詢同步歌詞…";
        }
    }
    internal List<Line> Lines { get; private set; }
    internal int LineIndex { get { return index; } }

    internal sealed class Line
    {
        internal double Seconds, AutomaticOffset, AutomaticRate, RateChange, RatePivot, RecordingLength;
        internal string Text, Chinese, Reading;
        internal string Display { get { return display ?? Text; } }
        private string display;
        internal string ReadingInput, SmartReading;
        internal bool FilteredReading, SmartReady;
        internal void PrepareDisplay(bool chinese, bool smart = false, bool japanese = false)
        {
            display = (chinese && !ContainsKana(Text) && !Regex.IsMatch(Text, "[가-힣]")) || StrongChinese(Text)
                ? Traditional(Text) : null;
            if (smart)
            {
                display = SmartOriginal(Text, japanese);
                var input = ReadingPart(Text, japanese);
                FilteredReading = input.Length == 0 || Regex.IsMatch(Text, "[A-Za-z]") ||
                    (ContainsHan(Text) && Regex.IsMatch(Text, "[가-힣]")) || (ContainsHan(Text) && !ContainsHan(input));
                if (ReadingInput != input) { ReadingInput = input; SmartReading = null; SmartReady = false; }
            }
            if (Chinese != null) Chinese = TaiwanTranslation(Chinese);
        }
        internal bool ReadingChecked, ManualReading;
        internal string LocalIdentity;
        internal string ReviewedSource;
        internal int[] ReadingEnds;
        internal Word[] Words;
        internal Line QueueCopy() { return (Line)MemberwiseClone(); }
        internal int Source;
    }

    internal sealed class Track
    {
        internal int ArtworkRevision;
        internal bool Paused;
        internal string AudioApp;
        internal object ArtworkSession;
        internal Func<System.Drawing.Bitmap> Artwork;
        internal SeekRange Seek;
        internal string Title, Artist, Album;
        internal double Position, Duration;
        internal DateTimeOffset Updated;
        internal DateTimeOffset PositionTime;
        internal bool Playing, Estimated;
        internal double Rate, Anchor, Correction;
        internal DateTimeOffset CorrectionStart;
        internal int Player;
        // Set on a search copy: the key of the song as the player reported it.
        internal string Identity;
        internal double Length { get { return Estimated ? 0 : Duration; } }
        internal string Song { get { return Title + "\n" + Artist + "\n" + Album; } }
        internal string Key { get { return Song + "\n" + Math.Round(Length); } }

        internal double PositionAt(DateTimeOffset now)
        {
            double elapsed = Math.Max(0, (now - PositionTime).TotalSeconds);
            double residual = Correction == 0 ? 0 : Correction *
                Math.Max(0, 1 - Math.Max(0, (now - CorrectionStart).TotalSeconds) / 0.45);
            return Anchor + (Playing ? elapsed * Rate + residual : 0);
        }
    }

    private sealed class CachedLyrics
    {
        internal List<Line> Lines;
        internal DateTime Expires, Used;
        internal bool Instrumental, Rejected;
    }

    internal string IdleStatus
    {
        get { return IncludeBrowsers ? "等待 Spotify、YouTube Music 或瀏覽器播放" : "等待 Spotify 或 YouTube Music 播放"; }
    }

    internal bool IsPlaying { get { return playing || timeline.Waiting; } }

    // Advance previously loaded lyrics independently of slow Windows calls.
    // Wake near a timestamp without polling the media session any more often.
    internal int Tick(DateTimeOffset now)
    {
        Countdown = 0;
        if (!IsPlaying) return now < retryMetadataUntil ? 75 : 750;
        if (!HasLyrics || latestTrack == null)
        {
            if (index == Intro && (CleanMode != 0 || now >= titleUntil)) { index = Hidden; Notify(); }
            return timeline.Waiting ? 50 : 100;
        }
        double position = LyricPosition(latestTrack, now);
        int nextIndex = DisplayIndex(Lines, position, latestTrack.Length, CleanMode);
        if (pendingRows != null && nextIndex != index)
        {
            // Switch on the visible cue boundary, using the live clock rather
            // than the line number in the preview (providers split differently).
            SetTrack(latestTrack, pendingRows, null, now);
            nextIndex = index;
        }
        else if (nextIndex != index)
        {
            index = nextIndex;
            Notify();
        }
        int next = nextIndex >= 0 ? nextIndex + 1 : FindLine(Lines, position) + 1;
        if (CleanMode == 0 && nextIndex == Hidden && Presentation[7] == 1)
            Countdown = CountIn(Lines, next, position, latestTrack.Length);
        double boundary = next < Lines.Count ? Lines[next].Seconds : latestTrack.Length;
        if (nextIndex >= 0) boundary = VisibleUntil(Lines, nextIndex, latestTrack.Length);
        return boundary <= position ? 150 :
            (int)Math.Max(16, Math.Min(150, Math.Ceiling((boundary - position) * 1000 / latestTrack.Rate)));
    }

    internal void NetworkRestored()
    {
        if (lookup != null || HasLyrics || activeTrack == null) return;
        CachedLyrics entry;
        if (cache.TryGetValue(activeTrack, out entry) && !entry.Instrumental) cache.Remove(activeTrack);
        retryAfter = BlockedUntil(Provider);
        nextRead = DateTime.MinValue;
    }

    internal void Resync()
    {
        DropPreload();
        reconnect = true;
        timeline.Resync();
        nextRead = retryAfter = DateTime.MinValue;
        unavailable = false;
        lookupError = null;
        if (activeTrack != null && !HasLyrics) cache.Remove(activeTrack);
        CancelLookup();
    }

    internal async void Refresh()
    {
        if (stopped || pending || DateTime.UtcNow < nextRead) return;
        metadataPending = false;
        mediaContext = SynchronizationContext.Current;
        if (reconnect)
        {
            manager = null;
            reconnect = false;
        }
        nextRead = DateTime.UtcNow.AddMilliseconds(playing ? 190 : 300);
        pending = true;
        Track track;
        try
        {
            track = await Task.Run((Func<Track>)ReadPlayer);
            if (stopped) return;
            unavailable = false;
        }
        catch (Exception error)
        {
            if (!(error is TimeoutException || error is UnauthorizedAccessException || error is TypeLoadException ||
                error is ExternalException || error is ArgumentException || error is InvalidOperationException ||
                error is NotSupportedException || error is InvalidCastException)) throw;
            // A disconnected WinRT session or permission change must not disable
            // every subsequent poll until the user quits the overlay.
            manager = null;
            unavailable = true;
            nextRead = DateTime.UtcNow.AddSeconds(error is UnauthorizedAccessException || error is TypeLoadException ? 30 : 2);
            AcceptTimeline(null);
            return;
        }
        finally { pending = false; }
        // A notification during the read can invalidate its entire snapshot.
        if (metadataPending) { Refresh(); return; }
        cardMetadataPending = false;
        SetVideoPlaying(videoSeen);
        if (!reconnect)
        {
            await ApplyTrack(track);
            if (!stopped && latestTrack == track) PollQueue(track);
            if (!stopped && !pending && MediaWake != null && (timeline.Waiting || DateTimeOffset.UtcNow < retryMetadataUntil))
                MediaWake();
        }
    }

    internal int WakeDelay(int delay, DateTimeOffset now)
    {
        return timeline.Waiting || now < retryMetadataUntil ? Math.Min(22, delay) : delay;
    }

    internal bool AcceptTimeline(Track track)
    {
        if (!timeline.Accept(track, DateTimeOffset.UtcNow))
        {
            // Metadata can precede the matching position. Never expose a usable
            // track key, import target or duration until the clock accepts it.
            SetTrack(null, null, timeline.Waiting ? track : null);
            return false;
        }
        latestTrack = track;
        return true;
    }

    internal async Task ApplyTrack(Track track)
    {
        // Spotify may briefly clear the session or artist during a skip.
        // Avoid dropping straight to the idle 750 ms poll in that gap.
        if (track != null)
        {
            if (latestTrack != null && track.Song == latestTrack.Song && DateTimeOffset.UtcNow < retryMetadataUntil)
                nextRead = DateTime.UtcNow.AddMilliseconds(22);
            else retryMetadataUntil = DateTimeOffset.MinValue;
        }
        else if (playing) retryMetadataUntil = DateTimeOffset.UtcNow.AddMilliseconds(600);
        // Spotify can publish the next duration while still naming the old recording.
        // Suppress the obsolete lookup, but never guess the title from the queue.
        if (track != null && track.Player == SpotifyPlayer && track.Position < 2 &&
            (track.Song == mixedSong || (latestTrack != null && track.Song == latestTrack.Song &&
            latestTrack.Length > 0 && Math.Abs(track.Length - latestTrack.Length) > 3)) &&
            candidate != null && (ValidRecording(prepared, track.Length) || ValidRecording(firstReady, track.Length)))
        {
            if (mixedUntil == DateTimeOffset.MinValue) mixedUntil = DateTimeOffset.UtcNow.AddMilliseconds(750);
            if (DateTimeOffset.UtcNow < mixedUntil)
            {
                mixedSong = track.Song;
                retryMetadataUntil = mixedUntil;
                nextRead = DateTime.UtcNow.AddMilliseconds(22);
                SetTrack(null, null);
                return;
            }
        }
        mixedUntil = DateTimeOffset.MinValue;
        mixedSong = null;
        if (!AcceptTimeline(track))
        {
            if (timeline.Waiting || DateTimeOffset.UtcNow < retryMetadataUntil)
                nextRead = DateTime.UtcNow.AddMilliseconds(22);
            return;
        }
        List<Line> lyrics;
        if (preloadOwner != null && preloadOwner != track.Key)
        {
            CancelWarmup();
            nextQueueRead = DateTime.MinValue;
        }
        bool cached = TryGetCachedLyrics(track.Key, DateTime.UtcNow, out lyrics);
        if (activeTrack != track.Key && track.Player == SpotifyPlayer) ObserveSwitch(cached && lyrics != null);
        if (activeTrack != track.Key) loadStatus = lyrics == null ? "" : " · 記憶體";
        // Start local I/O before the synchronous title render on a cold switch.
        bool cold = !cached && activeTrack != track.Key;
        SetTrack(track, lyrics, deferNotify: cold);
        if (cached || lookup != null || DateTime.UtcNow < retryAfter) return;
        var pendingLookup = Lookup(track);
        if (cold) Notify();
        await pendingLookup;
    }

    private void CancelLookup()
    {
        pendingRows = null;
        if (lookup == null) return;
        // A partially translated or unrefined result should not be reused indefinitely.
        if (activeTrack != null && HasLyrics && Lines[0].Source != 0) cache.Remove(activeTrack);
        lookup.Cancel();
        lookup = null;
    }

    private async Task Lookup(Track track)
    {
        var request = new CancellationTokenSource();
        bool qualityMode = QualitySelection;
        lookup = request;
        CancellationToken token = request.Token;
        string key = track.Key;
        // The user may have corrected the title or artist used for this song.
        Track query = QueryFor(track);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        bool instrumental = false;
        int rejected = 0;
        loadStatus = "";
        var batch = new CatalogBatch((id, ct, show, skip) =>
            FromSource(id, query, ct, skip, show, () => instrumental = true, () => Interlocked.Exchange(ref rejected, 1)));
        try
        {
            // Imported LRCs remain available offline and during a server cooldown.
            bool fromDisk = false, corrected = false;
            int storedVariant = 0;
            List<Line> lyrics = await Task.Run(() =>
            {
                var local = readLocal(key) ?? (track.Length > 0 ? readLocal(track.Song + "\n0") : null);
                if (local != null || !UseDisk) return UseDisk && local != null ? LocalRevision(track, local) : local;
                token.ThrowIfCancellationRequested();
                var saved = query == track ? ReadCorrection(track) : null;
                if (saved != null) { corrected = true; return saved; }
                var rows = ReadStored(track, out storedVariant);
                fromDisk = rows != null;
                return rows;
            }, token);
            token.ThrowIfCancellationRequested();
            if ((fromDisk || corrected) && track.Player == SpotifyPlayer) recentHits = Math.Min(observed, recentHits + 1);
            if (storedVariant > 0) RememberVariant(key, storedVariant);
            if (lyrics == null && query == track && VariantFor(key) == 0)
            {
                bool partial;
                lyrics = TakePreload(track, out partial);
                if (lyrics != null)
                {
                    loadStatus = " · 預載 " + timer.ElapsedMilliseconds + " ms";
                    if (partial)
                    {
                        // Keep the early result visible, but do not promote it to disk.
                        Remember(key, lyrics, DateTime.UtcNow);
                        SetTrack(latestTrack, lyrics);
                        lyrics = null;
                    }
                }
            }
            if (lyrics == null)
            {
                await networkSlots.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    DateTime blocked = BlockedUntil(Provider);
                    if (DateTime.UtcNow < blocked)
                    {
                        retryAfter = blocked;
                        return;
                    }
                    // Post only snapshots to the UI. Remember keeps the next player poll
                    // from clearing them. CancelLookup evicts unfinished entries.
                    bool accepting = true;
                    IProgress<List<Line>> preview = new Progress<List<Line>>(rows =>
                    {
                        if (!accepting || lookup != request || latestTrack == null || latestTrack.Key != key || HasLyrics) return;
                        if (rows == null) return;
                        loadStatus = " · 首筆 " + timer.ElapsedMilliseconds + " ms";
                        Remember(key, rows, DateTime.UtcNow);
                        SetTrack(latestTrack, rows);
                    });
                    try
                    {
                        lyrics = await Task.Run(() => download != null ? download(query, token) :
                            Fetch(query, token, preview.Report, batch), token);
                    }
                    finally { accepting = false; }
                }
                finally { networkSlots.Release(); }
            }

            // Requests for A can finish after A -> B -> A, or after an import.
            if (lookup != request || latestTrack == null || latestTrack.Key != key) return;
            if (lyrics == null && HasLyrics) return;
            if (lyrics != null && loadStatus.Length == 0)
                loadStatus = (corrected ? " · 本機校正 " : fromDisk ? " · 快取 " : " · 首筆 ") + timer.ElapsedMilliseconds + " ms";
            if (lyrics != null && Translation != OriginalOnly) FillRepeated(lyrics);
            Remember(key, lyrics, DateTime.UtcNow, instrumental, Volatile.Read(ref rejected) != 0);
            SetTrack(latestTrack, lyrics);
            // Publish originals immediately. An import or track switch invalidates this request.
            if (corrected || lyrics == null || lyrics[0].Source == 0) return;
            bool replacedIntro = false;
            if (Provider == Automatic && download == null && offset == 0 && VariantFor(key) == 0 &&
                query == track && SourceOrder.SequenceEqual(AutomaticOrder) && PossibleSingleEdit(track, lyrics))
            {
                var revised = await Task.Run(() => CheckSingleEdit(lyrics, track, batch, token, Translation != OriginalOnly), token);
                if (lookup != request || latestTrack == null || latestTrack.Key != key) return;
                if (revised != lyrics && offset == 0)
                {
                    replacedIntro = true;
                    lyrics = revised;
                    loadStatus = " · 已核對單曲版";
                    Remember(key, lyrics, DateTime.UtcNow);
                    SetTrack(latestTrack, lyrics, replaceNow: true);
                }
            }
            if (!fromDisk && !replacedIntro && Provider == Automatic)
            {
                // Lyrics without word timing borrow it from NetEase (unless the
                // translation search already visited it) or Kugou's KRC. Keep
                // displaying the lines while both refinements run.
                bool supplement = Karaoke && TimedShare(lyrics) < 0.9;
                // NetEase comes right after Kugou, so any later choice has already visited it.
                bool visited = lyrics[0].Source == NetEase || lyrics[0].Source == QQMusic || lyrics[0].Source == Lrclib;
                var words = supplement ? Task.Run(() => OptionalWords(batch, token, visited), token) : null;
                var refined = await Task.Run(() => ImproveTiming(lyrics, query, token, batch), token);
                if (lookup != request || latestTrack == null || latestTrack.Key != key) return;
                if (refined != lyrics)
                {
                    lyrics = refined;
                    Remember(key, lyrics, DateTime.UtcNow);
                    SetTrack(latestTrack, lyrics);
                }
                if (words != null)
                {
                    var timed = await words;
                    if (lookup != request || latestTrack == null || latestTrack.Key != key) return;
                    if (lyrics[0].RatePivot == 0 && lyrics[0].AutomaticOffset == 0 && lyrics[0].AutomaticRate == 0) MatchTiming(lyrics, timed);
                    FillExtras(lyrics, timed, Translation != OriginalOnly);
                    // Prefer a fully word-timed version of the same recording over a guess,
                    // unless the user picked this version on purpose.
                    var better = VariantFor(key) > 0 || lyrics[0].RatePivot > 0 || lyrics[0].AutomaticOffset != 0 || lyrics[0].AutomaticRate != 0 ? lyrics : PreferTimed(lyrics, StripCredits(timed, query), Translation != OriginalOnly);
                    if (better != lyrics)
                    {
                        lyrics = better;
                        Remember(key, lyrics, DateTime.UtcNow);
                        SetTrack(latestTrack, lyrics);
                    }
                    Tick(DateTimeOffset.UtcNow);
                    Notify();
                }
            }
            if (Translation != OriginalOnly && FillRepeated(lyrics)) Notify();
            int missing = lyrics.Count(x => x.Chinese == null);
            if (Translation == OnlineTranslation && missing > 0 && (download == null || !fromDisk))
                await TranslateMissing(lyrics, token, TranslateBatch, query);
            if (fromDisk && !replacedIntro && missing == lyrics.Count(x => x.Chinese == null)) return;
            if (UseDisk && lookup == request && latestTrack != null && latestTrack.Key == key)
            {
                var finished = lyrics;
                int chosen = VariantFor(key);
                await Task.Run(() => WriteLyricsFile(track, finished, chosen, DateTime.UtcNow, false,
                    cancellation: token, qualityMode: qualityMode), token);
            }
        }
        catch (OperationCanceledException) { if (!token.IsCancellationRequested) throw; }
        catch (Exception error)
        {
            if (!(error is WebException || error is IOException || error is InvalidDataException ||
                error is ArgumentException || error is InvalidOperationException || error is TimeoutException ||
                error is FormatException || error is OverflowException || error is UnauthorizedAccessException)) throw;
            var response = error as RequestStatusException;
            DateTime now = DateTime.UtcNow;
            if (download != null && response != null) RecordFailure(Provider, response);
            if (lookup != request) return;
            var until = BlockedUntil(Provider);
            retryAfter = until > now ? until : now.AddSeconds(30);
            var native = error.InnerException as System.ComponentModel.Win32Exception;
            lookupError = response != null ? "歌詞服務暫時連不上（HTTP " + (int)response.StatusCode + "）" :
                native != null ? "歌詞服務暫時連不上（Windows HTTP " + native.NativeErrorCode + "）" : null;
        }
        finally
        {
            if (lookup == request) { lookup = null; Notify(); }
            request.Dispose();
        }
    }

    private static DateTime RetryUntil(string header, DateTime now)
    {
        int seconds;
        DateTimeOffset until;
        if (int.TryParse(header, out seconds)) return now.AddSeconds(Math.Max(30, seconds));
        if (DateTimeOffset.TryParse(header, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out until)
            && until.UtcDateTime > now.AddSeconds(30)) return until.UtcDateTime;
        return now.AddSeconds(30);
    }

    internal bool TryGetCachedLyrics(string key, DateTime now, out List<Line> lyrics)
    {
        lyrics = null;
        CachedLyrics entry;
        if (!cache.TryGetValue(key, out entry)) return false;
        if (entry.Expires <= now)
        {
            cache.Remove(key);
            return false;
        }
        entry.Used = now;
        lyrics = entry.Lines;
        return true;
    }

    internal void Remember(string key, List<Line> lyrics, DateTime now, bool instrumental = false, bool rejected = false)
    {
        cache.Remove(key);
        int total = (lyrics == null ? 0 : lyrics.Count) + cache.Values.Sum(x => x.Lines == null ? 0 : x.Lines.Count);
        while (cache.Count > 0 && (cache.Count >= 64 || total > 8000))
        {
            var oldest = cache.OrderBy(pair => pair.Value.Expires > now).ThenBy(pair => pair.Value.Used).First();
            if (oldest.Value.Lines != null) total -= oldest.Value.Lines.Count;
            cache.Remove(oldest.Key);
        }
        cache[key] = new CachedLyrics
        {
            Lines = lyrics, Used = now, Rejected = rejected && lyrics == null, Instrumental = instrumental && lyrics == null,
            Expires = lyrics == null ? now.AddMinutes(instrumental ? 30 : 1) : DateTime.MaxValue
        };
    }

    internal bool Import(string key, string path)
    {
        if (key == null || activeTrack != key || latestTrack == null || latestTrack.Key != key) return false;
        try
        {
            string contents = ReadLrcFile(path);
            List<Line> lyrics = contents == null ? null : Parse(contents);
            if (lyrics == null) return false;
            lyrics[0].LocalIdentity = Hash(contents);
            string target = LocalPath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, contents, Encoding.UTF8);
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            CancelLookup();
            loadStatus = "";
            Remember(key, lyrics, DateTime.UtcNow);
            SetTrack(latestTrack, lyrics);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static List<Line> ReadLocal(string key)
    {
        try
        {
            string path = LocalPath(key);
            string contents = File.Exists(path) ? ReadLrcFile(path) : null;
            if (contents == null) return null;
            var rows = Parse(contents);
            if (rows != null) rows[0].LocalIdentity = Hash(contents);
            return rows;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string ReadLrcFile(string path)
    {
        using (var file = File.OpenRead(path))
        {
            if (file.Length > 512 * 1024) return null;
            using (var reader = new StreamReader(file, Encoding.UTF8, true)) return reader.ReadToEnd();
        }
    }

    private static string LocalPath(string key)
    {
        using (var sha = SHA256.Create())
        {
            string name = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "") + ".lrc";
#if ISOLATED_TESTS
            return Path.Combine(StoreRoot, "Lyrics", name);
#else
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SpotifyLyricsOverlay", "Lyrics", name);
#endif
        }
    }

    private void SetTrack(Track track, List<Line> lyrics, Track pendingTitle = null, DateTimeOffset? clock = null, bool deferNotify = false, bool replaceNow = false)
    {
        if (track == null || !track.Playing || activeTrack != track.Key) Countdown = 0;
        if (track == null) latestTrack = null;
        // Each song keeps its own timing correction.
        string key = track == null ? null : track.Key;
        if (activeTrack != key) offset = OffsetFor(track);
        int nextIndex = Hidden;
        var metadata = track ?? pendingTitle;
        bool isPlaying = metadata != null && metadata.Playing;
        bool newTitle = metadata == null ? title != null : metadata.Title != title || metadata.Artist != artist;
        if (newTitle && metadata != null) titleUntil = DateTimeOffset.UtcNow.AddSeconds(6);
        if (CleanMode == 0 && isPlaying && lyrics == null && DateTimeOffset.UtcNow < titleUntil)
            nextIndex = Intro;
        if (activeTrack != key)
        {
            CancelLookup();
            retryAfter = DateTime.MinValue;
            lookupError = null;
        }
        if (isPlaying && lyrics != null)
        {
            double at = Calibrated(track.PositionAt(clock ?? DateTimeOffset.UtcNow), lyrics);
            nextIndex = DisplayIndex(lyrics, at, track.Length, CleanMode);
            if (!replaceNow && activeTrack == key && Lines != null && Lines != lyrics && index >= 0 &&
                Lines[index].Source != 0 && lyrics[0].Source != 0 &&
                DisplayIndex(Lines, at, track.Length, CleanMode) == index &&
                (nextIndex < 0 || lyrics[nextIndex].Text != Lines[index].Text ||
                 Math.Abs(lyrics[nextIndex].Seconds - Lines[index].Seconds) > 0.35))
            {
                pendingRows = lyrics;
                // Different punctuation is harmless for translation, but keep
                // the original glyphs and highlight geometry until the boundary.
                var current = Lines[index];
                if (nextIndex >= 0 && PairedCue(current, Lines, lyrics) == nextIndex &&
                    Compact(current.Text).Length > 0 && Compact(current.Text) == Compact(lyrics[nextIndex].Text))
                {
                    var other = lyrics[nextIndex];
                    bool redraw = false;
                    if (current.Chinese == null && other.Chinese != null)
                    {
                        current.Chinese = other.Chinese;
                        redraw = true;
                    }
                    if ((current.Reading == null || current.ReadingChecked) && other.Reading != null && !other.ReadingChecked)
                    {
                        current.ReadingEnds = null;
                        current.Reading = other.Reading;
                        current.ReadingChecked = false;
                        redraw = true;
                    }
                    if (redraw) Notify();
                }
                return;
            }
        }
        // A media update can publish the new cue before the next timer tick.
        if (nextIndex != Hidden || lyrics == null) Countdown = 0;
        pendingRows = null;
        bool changedTrack = newTitle || activeTrack != key || Lines != lyrics;
        if (!changedTrack && index == nextIndex && playing == isPlaying) return;
        activeTrack = key;
        playing = isPlaying;
        title = metadata == null ? null : metadata.Title;
        artist = metadata == null ? null : metadata.Artist;
        if (changedTrack)
        {
            var sample = new StringBuilder().AppendLine(title).AppendLine(artist);
            if (lyrics != null)
                foreach (var row in lyrics)
                {
                    if (sample.Length >= 8192) break;
                    sample.Append(row.Text, 0, Math.Min(row.Text.Length, 8192 - sample.Length));
                }
            string content = sample.ToString();
            readingTrack = null;
            lyricFont = ChooseFont(content);
            japaneseSong = ContainsKana(content) || JapaneseArtist(artist);
            if (lyrics != null)
            {
                bool chinese = !japaneseSong && !Regex.IsMatch(content, "[가-힣]");
                foreach (var row in lyrics) row.PrepareDisplay(chinese, SmartLanguage, japaneseSong);
            }
        }
        Lines = lyrics;
        index = nextIndex;
        if (!deferNotify) Notify();
    }

    private void Notify()
    {
        PrepareReading();
        if (Changed != null) Changed();
    }

    private static T Await<T>(IAsyncOperation<T> result)
    {
        try
        {
            if (result.Status == AsyncStatus.Started)
            {
                // Complete as soon as GSMTC responds. The callback can safely arrive
                // after timeout because it owns no disposable wait handle.
                var ready = new TaskCompletionSource<bool>();
                result.Completed = delegate { ready.TrySetResult(true); };
                ready.Task.Wait(1000);
            }
            if (result.Status == AsyncStatus.Error) throw result.ErrorCode;
            if (result.Status != AsyncStatus.Completed) throw new TimeoutException();
            return result.GetResults();
        }
        finally
        {
            if (result.Status == AsyncStatus.Started) result.Cancel();
            else result.Close();
        }
    }

    internal static List<Line> Download(Track track, CancellationToken token)
    {
        return FindLyrics(track, token, Get<Record>, Get<List<Record>>);
    }

    internal static List<Line> FindLyrics(Track track, CancellationToken token,
        Func<string, Record> get, Func<string, List<Record>> search, Action instrumental = null, bool preferOriginal = true, Action rejected = null)
    {
        token.ThrowIfCancellationRequested();
        string titleQuery = "track_name=" + Uri.EscapeDataString(track.Title);
        string lead = ArtistSeparator.Split(track.Artist)[0].Trim();
        string artist = lead;
        // Keep Spotify's original text for the overlay, cache and imported LRC keys.
        // Query the catalog using the spelling typically paired with the title.
        bool japaneseOriginal = preferOriginal && JapaneseOriginal(track);
        string alternate = null;
        if (ArtistKey(lead) == "sakanaction")
        {
            bool japanese = Regex.IsMatch(track.Title, @"[\u3040-\u30ff\u3400-\u9fff]");
            artist = japanese ? "サカナクション" : "sakanaction";
            alternate = japanese ? "sakanaction" : "サカナクション";
        }
        List<Line> reading = null;
        if (track.Length >= 1 && track.Length <= 3600)
        {
            string signature = titleQuery + "&artist_name=" +
                Uri.EscapeDataString(lead == track.Artist ? artist : track.Artist);
            if (!string.IsNullOrEmpty(track.Album)) signature += "&album_name=" + Uri.EscapeDataString(track.Album);
            signature += "&duration=" + Math.Round(track.Length).ToString(CultureInfo.InvariantCulture);
            Record exact = null;
            try { exact = get("/get?" + signature); }
            catch (WebException error)
            {
                // An incomplete signature or slow exact match need not prevent
                // the catalog search. Leave service-wide failures to the backoff.
                var status = error as RequestStatusException;
                if (error.Status != WebExceptionStatus.Timeout &&
                    (status == null || status.StatusCode != HttpStatusCode.BadRequest ||
                     !string.IsNullOrEmpty(status.RetryAfter))) throw;
            }
            token.ThrowIfCancellationRequested();
            // Only an explicit exact-match flag can extend a miss. Keep looking
            // for usable timed lyrics here and in the other permitted catalogs.
            if (instrumental != null && exact != null && exact.instrumental &&
                !string.IsNullOrWhiteSpace(exact.trackName) && !string.IsNullOrWhiteSpace(exact.artistName) &&
                NormalizeMetadata(exact.trackName) == NormalizeMetadata(track.Title) &&
                ArtistKey(exact.artistName) == ArtistKey(track.Artist) &&
                Math.Abs(exact.duration - track.Length) <= 2 &&
                (string.IsNullOrEmpty(track.Album) || NormalizeMetadata(exact.albumName) == NormalizeMetadata(track.Album)))
                instrumental();
            var exactLyrics = BestLyrics(new[] { exact }, track.Title, track.Artist, track.Album, track.Length);
            if (exactLyrics != null)
            {
                if (preferOriginal && ReadingOnly(exactLyrics)) reading = exactLyrics;
                else if (!japaneseOriginal || !LatinSubstitute(exactLyrics)) return exactLyrics;
            }
        }

        string searchByArtist = "/search?track_name=" + Uri.EscapeDataString(CatalogTitle(track.Title, lead)) + "&artist_name=";
        var candidates = search(searchByArtist + Uri.EscapeDataString(artist));
        token.ThrowIfCancellationRequested();
        var lyrics = BestLyrics(candidates, track.Title, track.Artist, track.Album, track.Length, japaneseOriginal);
        if (lyrics != null && reading != null)
        {
            // Borrow only verifiable readings, never a translation or a different timeline.
            foreach (var line in lyrics)
            {
                if (line.Reading != null || !ContainsKana(line.Text)) continue;
                int i = PairedCue(line, lyrics, reading);
                if (i >= 0 && Compact(Romanization.ReadKana(line.Text)) == Compact(reading[i].Text))
                    line.Reading = reading[i].Text;
            }
        }
        if (lyrics != null) return lyrics;
        if (rejected != null && candidates != null && candidates.Count != 0) rejected();
        if (alternate != null)
        {
            candidates = search(searchByArtist + Uri.EscapeDataString(alternate));
            token.ThrowIfCancellationRequested();
            return BestLyrics(candidates, track.Title, track.Artist, track.Album, track.Length, japaneseOriginal);
        }

        // A localized artist string can exclude the right recording from both queries.
        // Never relax the artist check using just a title or an estimated timeline.
        string album = NormalizeMetadata(track.Album);
        if (track.Length < 1) return null;
        if (SpecificAlbum(album, NormalizeMetadata(track.Title)))
        {
            var byAlbum = search("/search?" + titleQuery + "&album_name=" + Uri.EscapeDataString(track.Album));
            token.ThrowIfCancellationRequested();
            var localized = MatchLocalizedArtist(byAlbum, track, japaneseOriginal);
            if (localized != null) return localized;
            if (rejected != null && byAlbum != null && byAlbum.Count != 0) rejected();
        }
        string relaxed = DiscoveryTitle(CatalogTitle(track.Title, lead));
        if (relaxed == null || string.IsNullOrWhiteSpace(lead)) return null;
        token.ThrowIfCancellationRequested();
        var extra = search("/search?track_name=" + Uri.EscapeDataString(relaxed));
        token.ThrowIfCancellationRequested();
        if (extra == null || extra.Count == 0) return null;
        var eligible = extra.Where(r => r != null && DiscoveryArtist(lead, r.artistName) &&
            Math.Abs(r.duration - track.Length) <= 2 && SameRecordingTitle(track.Title, r.trackName, track.Artist, track.Length)).ToList();
        var names = eligible.Select(r => ArtistKey(r.artistName)).Distinct().ToList();
        var recovered = names.Count == 1 ? BestLyrics(eligible, track.Title, names[0], track.Album, track.Length, japaneseOriginal) : null;
        if (recovered != null && !(preferOriginal && ReadingOnly(recovered))) return recovered;
        if (rejected != null) rejected();
        return null;
    }

    internal static T Get<T>(string endpoint)
    {
        const int maxBytes = 2 * 1024 * 1024;
        string agent = "SpotifyLyricsOverlay/" + OverlayRelease.CurrentVersion +
            " (https://github.com/" + OverlayRelease.Repository + ")";
        using (var response = new WindowsHttpResponse(new Uri("https://lrclib.net/api" + endpoint),
            agent, "application/json", 4500))
        using (var contents = new MemoryStream())
        {
            if (response.StatusCode == HttpStatusCode.NotFound) return default(T);
            response.EnsureSuccess();
            long length = response.ContentLength;
            if (length > maxBytes) throw new InvalidDataException("歌詞服務的回應過大。");
            OverlayRelease.CopyLimited(response.Read, contents, maxBytes, (int)Math.Max(0, length), null,
                System.Diagnostics.Stopwatch.StartNew());
            var serializer = new JavaScriptSerializer { MaxJsonLength = maxBytes };
            return serializer.Deserialize<T>(Encoding.UTF8.GetString(contents.ToArray()));
        }
    }

    private static string NormalizeMetadata(string value)
    {
        return MetadataPunctuation.Replace(Simplified((value ?? "").Normalize(NormalizationForm.FormKC)).ToLowerInvariant(), " ").Trim();
    }

    // Missing guest metadata is common, but two explicit conflicting credits
    // cannot safely be treated as the same recording.
    private static readonly Regex GuestCredit = new Regex(
        @"(?:[\(\[]\s*(?:feat(?:uring)?\.?|ft\.?|with)\s+([^\[\]()]+)[\)\]]|\s+(?:feat(?:uring)?\.?|ft\.?)\s+([^\[\]()–—-]+))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string GuestKey(string title)
    {
        var match = GuestCredit.Match((title ?? "").Normalize(NormalizationForm.FormKC));
        return match.Success ? ArtistKey(match.Groups[1].Value + match.Groups[2].Value) : "";
    }

    internal static bool SameRecordingTitle(string wanted, string candidate, string artist, double duration)
    {
        string a = SongKey(wanted, artist), b = SongKey(candidate, artist);
        if (a.Length == 0 || b.Length == 0) return false;
        string first = GuestKey(wanted), second = GuestKey(candidate);
        if (first.Length > 0 && second.Length > 0 && first != second) return false;
        if (a == b) return true;
        // Kana transliteration is a fallback only with a known duration and artist.
        if (duration <= 0 || string.IsNullOrWhiteSpace(artist) || a.Length > 128 || b.Length > 128) return false;
        // Require both sides of a bilingual alias, never discard an arbitrary edition suffix.
        if (wanted.Length <= 160 && candidate.Length <= 160)
        {
            const string pair = @"^([^()（）]+)[(（]([^()（）]+)[)）]\s*$";
            var x = Regex.Match(wanted, pair);
            var y = Regex.Match(candidate, pair);
            if (x.Success && y.Success)
            {
                string left = NormalizeMetadata(x.Groups[1].Value), right = NormalizeMetadata(x.Groups[2].Value);
                if (Regex.IsMatch(left, @"^[a-z0-9 ]+$") != Regex.IsMatch(right, @"^[a-z0-9 ]+$") &&
                    left.Length > 0 && right.Length > 0 &&
                    left == NormalizeMetadata(y.Groups[2].Value) && right == NormalizeMetadata(y.Groups[1].Value)) return true;
            }
        }
        string kana = ContainsKana(a) ? a : b;
        string latin = kana == a ? b : a;
        return Regex.IsMatch(kana, @"^[ぁ-ヺー ]+$") && Regex.IsMatch(latin, @"^[a-z ]{4,}$") &&
            Romanization.ReadKana(kana).Replace(" ", "") == latin.Replace(" ", "");
    }

    private static string SearchTitle(string title)
    {
        // Remove a trailing guest credit only. Preserve live/remix and TV edits.
        return GuestCredit.Replace((title ?? "").Normalize(NormalizationForm.FormKC), "").Trim();
    }

    internal static string SongKey(string title, string artist)
    {
        string clean = Regex.Replace(SearchTitle(title), @"\b(?:[A-Za-z]\.){2,}", m => m.Value.Replace(".", ""));
        string key = NormalizeMetadata(Regex.Replace(clean, @"(?<=\p{L})['’ʼ](?=\p{L})", ""));
        string lead = ArtistKey(ArtistSeparator.Split(artist ?? "")[0]);
        // Normalize equivalent language labels without conflating recordings of the same duration.
        key = Regex.Replace(key, @"\b(korean|japanese|english|chinese) ver(?:sion)?$", "$1 version");
        key = Regex.Replace(key, @"\b(?:kr|kor) ver(?:sion)?$", "korean version");
        key = Regex.Replace(key, @"\b(?:cn|zh|chn|mandarin) ver(?:sion)?$", "chinese version");
        key = Regex.Replace(key, @"\b(?:en|eng) ver(?:sion)?$", "english version");
        key = Regex.Replace(key, @" (?:日本語版|日文版|日语版)$", " japanese version");
        key = Regex.Replace(key, @" (?:한국어판|韩文版|韩语版)$", " korean version");
        key = Regex.Replace(key, @" (?:中文版|国语版)$", " chinese version");
        key = Regex.Replace(key, @"\b(?:jp|jpn) ver(?:sion)?$", "japanese version");
        // Keep TV edits, opening/ending cuts and alternate recordings distinct.
        key = Regex.Replace(key, @"\btv (?:size|edit|ver|version)\b", "tv size");
        key = Regex.Replace(key, @"\b(?:opening|op) (?:theme|ver|version)$", "op");
        key = Regex.Replace(key, @"\b(?:ending|ed) (?:theme|ver|version)$", "ed");
        key = Regex.Replace(key, @"\bfull (?:ver|version|size)$", "full");
        if (lead == "taeyeon" && (key == "四季" || key == "四季 four seasons" || key == "사계 四季")) return "사계";
        if (lead == "taeyeon" && (key == "four seasons" || key == "사계 four seasons" || key == "four seasons 사계")) return "사계";
        if (lead == "taeyeon" && (key == "spark" || key == "불티 spark" || key == "spark 불티")) return "불티";
        if (lead == "iu" && key == "autumn morning") return "가을 아침";
        if (lead == "iu" && (key == "밤편지 through the night" || key == "through the night 밤편지")) return "밤편지";
        if (lead == "iu" && key == "through the night") return "밤편지";
        if (lead == "bts" && key == "spring day") return "봄날";
        if (lead == "lisa" && key == "gurenge") return NormalizeMetadata("紅蓮華");
        if (lead == "lisa" && key == "homura") return "炎";
        if (lead == "eve" && (key == "kaikai kitan" || key == "kaikaikitan")) return NormalizeMetadata("廻廻奇譚");
        if (lead == "gen hoshino" && key == "comedy") return NormalizeMetadata("喜劇");
        if (lead == "king gnu" && key == "hakujitsu") return "白日";
        if (lead == "yoasobi")
        {
            if (key == "idol" || key == "aidoru" || key == "あいどる") return "アイドル";
            if (key == "gunjou" || key == "gunjo" || key == "gunjō" || key == "ぐんじょう") return "群青";
            if (key == "kaibutsu") return "怪物";
            if (key == "yuusha" || key == "yusha") return "勇者";
            if (key == "shukufuku") return "祝福";
            if (key == "tabun") return "たぶん";
            if (key == "yoru ni kakeru" || key == "yorunikakeru" || key == "よるにかける") return NormalizeMetadata("夜に駆ける");
        }
        if (lead == "sakanaction")
        {
            if (key == "shin takarajima" || key == "しんたからじま") return NormalizeMetadata("新宝島");
            if (key == "kaiju" || key == "かいじゅう") return NormalizeMetadata("怪獣");
        }
        if (lead == "kenshi yonezu")
        {
            if (key == "peace sign" || key == "piisu sain") return "ピースサイン";
            if (key == "kanden") return NormalizeMetadata("感電");
            if (key == "uma to shika") return NormalizeMetadata("馬と鹿");
        }
        return key;
    }

    // Retrieval only: keep edition words and interior punctuation. Never use
    // this spelling for identity, local files, or recording validation.
    private static string DiscoveryTitle(string title)
    {
        string value = title.Trim('「', '」', '『', '』', '“', '”', '"', '《', '》', ' ', '…');
        value = Regex.Replace(value, @"(?:\.{2,}|…+)$", "").Trim();
        return value != title && Compact(value).Length >= 2 ? value : null;
    }

    private static bool DiscoveryArtist(string wanted, string found)
    {
        if (string.IsNullOrWhiteSpace(found) || string.IsNullOrWhiteSpace(wanted)) return false;
        if (ArtistKey(wanted) == ArtistKey(found)) return true;
        string key = Compact(wanted).ToLowerInvariant();
        return key.Length >= 4 && Regex.IsMatch(key, @"^[a-z]+$") &&
            Regex.IsMatch(found.Trim(), @"^[ぁ-ゖァ-ヶー]+$") && Compact(Romanization.ReadKana(found.Trim())).ToLowerInvariant() == key;
    }

    internal static string CatalogTitle(string title, string artist)
    {
        string clean = SearchTitle(title);
        string key = SongKey(clean, artist);
        if (NameScript(key) == "Latin" || key == NormalizeMetadata(clean)) return clean;
        foreach (var original in new[] { "夜に駆ける", "新宝島", "怪獣", "感電", "馬と鹿", "紅蓮華", "廻廻奇譚", "喜劇" })
            if (key == NormalizeMetadata(original)) return original;
        return key;
    }

    private static readonly Dictionary<string,string> LocalNames = new Dictionary<string,string> {
        { "gen hoshino", "星野源" }, { "ronghao li", "李荣浩" },
        { "official hige dandism", "Official髭男dism" },
        { "henry lau", "刘宪华" },
        { "kenshi yonezu", "米津玄師" }, { "hikaru utada", "宇多田ヒカル" },
        { "sakanaction", "サカナクション" }, { "fujii kaze", "藤井風" },
        { "sheena ringo", "椎名林檎" }, { "aimyon", "あいみょん" },
        { "yorushika", "ヨルシカ" }, { "radwimps", "ラッドウィンプス" },
        { "taeyeon", "태연" }, { "iu", "아이유" }, { "bts", "방탄소년단" },
        { "blackpink", "블랙핑크" }, { "newjeans", "뉴진스" }, { "twice", "트와이스" },
        { "aespa", "에스파" }, { "ive", "아이브" }, { "red velvet", "레드벨벳" },
        { "le sserafim", "르세라핌" }, { "seventeen", "세븐틴" }, { "stray kids", "스트레이 키즈" }
    };

    private static string LocalArtist(string key)
    {
        string value;
        return LocalNames.TryGetValue(key, out value) ? value : null;
    }

    private static readonly Dictionary<string,string> NameKeys =
        LocalNames.ToDictionary(x => NormalizeMetadata(x.Value), x => x.Key);

    private static string ArtistKey(string value)
    {
        string name = NormalizeMetadata(value);
        string canonical;
        if (NameKeys.TryGetValue(name, out canonical)) return canonical;
        // Some catalogs display both scripts, e.g. 태연 (TAEYEON).
        var pair = Regex.Match((value ?? "").Normalize(NormalizationForm.FormKC),
            @"^([^()]+)\s*\(([^()]+)\)$");
        if (pair.Success)
        {
            string one = NormalizeMetadata(pair.Groups[1].Value), two = NormalizeMetadata(pair.Groups[2].Value);
            if ((NameKeys.TryGetValue(one, out canonical) && canonical == two) ||
                (NameKeys.TryGetValue(two, out canonical) && canonical == one)) return canonical;
        }
        if (name == "official胡子男dism" || name == "official鬍子男dism" || name == "official higedandism") return "official hige dandism";
        if (name == "henry刘宪华" || name == "henry 刘宪华" || name == "헨리") return "henry lau";
        if (name == "金泰妍" || name == "太妍" || name == "泰妍") return "taeyeon";
        if (name == "hoshino gen" || name == "星野 源") return "gen hoshino";
        if (name == "kaze fujii") return "fujii kaze";
        if (name == "ringo sheena" || name == "shiina ringo") return "sheena ringo";
        if (name == "魚韻" || name == "鱼韵" || name == "サカナクション") return "sakanaction";
        if (name == "米津玄師" || name == "米津玄师" || name == "yonezu kenshi") return "kenshi yonezu";
        if (name == "宇多田ヒカル" || name == "utada hikaru") return "hikaru utada";
        return name;
    }

    // Only explicit versions and known original recordings carry a language constraint.
    // An artist or a Latin player title alone cannot establish the sung language.
    private static bool JapaneseOriginal(Track track)
    {
        if (track == null || string.IsNullOrEmpty(track.Title)) return false;
        string key = SongKey(track.Title, track.Artist);
        if (key.EndsWith(" japanese version", StringComparison.Ordinal)) return true;
        string lead = ArtistKey(ArtistSeparator.Split(track.Artist ?? "")[0]);
        return (lead == "gen hoshino" && key == NormalizeMetadata("喜劇")) ||
            (lead == "yoasobi" && (key == "アイドル" || key == NormalizeMetadata("夜に駆ける"))) ||
            (lead == "king gnu" && key == "白日");
    }

    private static bool LatinSubstitute(List<Line> rows)
    {
        // Keep bilingual originals intact, including English passages.
        if (rows == null) return false;
        bool latin = false;
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Text)) continue;
            if (ContainsKana(row.Text) || ContainsHan(row.Text) || Regex.IsMatch(row.Text, "[가-힣]")) return false;
            if (!latin) latin = Regex.IsMatch(row.Text, "[a-zA-Z]");
        }
        return latin;
    }

    private static bool JapaneseArtist(string artist)
    {
        string key = ArtistKey(ArtistSeparator.Split(artist ?? "")[0]);
        // A Chinese catalog name alone is not evidence that the performance is Japanese.
        return key == "yoasobi" || key == "king gnu" || key == "official hige dandism" ||
            key == "kenshi yonezu" || key == "hikaru utada" || key == "sakanaction" ||
            key == "fujii kaze" || key == "sheena ringo" || key == "aimyon" ||
            key == "yorushika" || key == "radwimps";
    }

    private static bool SpecificAlbum(string album, string title)
    {
        return album.Length > 0 && album != title && album != "unknown album" &&
            album != "unknown" && album != "n a" && album != "null" && album != "single";
    }

    private static string NameScript(string name)
    {
        if (Regex.IsMatch(name, @"[\u3040-\u30ff]")) return "Kana";
        if (Regex.IsMatch(name, @"[\uac00-\ud7af]")) return "Hangul";
        if (Regex.IsMatch(name, @"[\u3400-\u9fff]")) return "Han";
        return Regex.IsMatch(name, "[a-z]") ? "Latin" : null;
    }

    private static List<Line> MatchLocalizedArtist(List<Record> candidates, Track track, bool japaneseOriginal)
    {
        if (candidates == null) return null;
        var direct = BestLyrics(candidates, track.Title, track.Artist, track.Album, track.Length, japaneseOriginal);
        if (direct != null) return direct;
        string song = NormalizeMetadata(track.Title), album = NormalizeMetadata(track.Album);
        var matches = candidates.Where(row => row != null && NormalizeMetadata(row.trackName) == song &&
            NormalizeMetadata(row.albumName) == album && Math.Abs(row.duration - track.Length) <= 1).ToList();
        var artists = matches.Select(row => ArtistKey(row.artistName)).Distinct().ToList();
        if (artists.Count != 1 || artists[0].Length == 0 || song.Length == 0) return null;
        string source = NameScript(NormalizeMetadata(track.Artist)), target = NameScript(artists[0]);
        if (source == null || target == null || source == target ||
            LocalArtist(ArtistKey(ArtistSeparator.Split(track.Artist ?? "")[0])) != null) return null;
        return BestLyrics(matches, track.Title, artists[0], track.Album, track.Length, japaneseOriginal);
    }

    internal static List<Line> BestLyrics(IEnumerable<Record> candidates, string title, string artist, string album, double duration,
        bool japaneseOriginal = false)
    {
        if (candidates == null) return null;
        string artistName = ArtistKey(artist), albumName = NormalizeMetadata(album);
        string leadArtist = ArtistKey(ArtistSeparator.Split(artist)[0]);
        var matching = candidates.Where(record => record != null && !record.instrumental &&
            !string.IsNullOrWhiteSpace(record.syncedLyrics) && SameRecordingTitle(title, record.trackName, artist, duration) &&
            (duration <= 0 || Math.Abs(record.duration - duration) <= 3))
            .Select(record => new
            {
                Record = record,
                SameArtist = ArtistKey(record.artistName) == artistName,
                SameAlbum = albumName.Length > 0 && NormalizeMetadata(record.albumName) == albumName,
                SameLead = leadArtist.Length > 0 && ArtistKey(ArtistSeparator.Split(record.artistName ?? "")[0]) == leadArtist,
            })
            .Where(match => match.SameArtist || (match.SameLead && (duration > 0 || match.SameAlbum)))
            .OrderByDescending(match => match.SameAlbum)
            .ThenByDescending(match => match.SameArtist)
            .ThenBy(match => duration > 0 ? Math.Abs(match.Record.duration - duration) : 0);
        // Compare completeness only within the best metadata tier.
        List<Line> best = null;
        double bestScore = -1;
        bool sameAlbum = false, sameArtist = false;
        double bestDelta = 0;
        bool bestReading = false;
        foreach (var match in matching)
        {
            double delta = duration > 0 ? Math.Abs(match.Record.duration - duration) : 0;
            if (best != null && (match.SameAlbum != sameAlbum || match.SameArtist != sameArtist ||
                delta > bestDelta + 0.5)) break;
            List<Line> lyrics = Parse(match.Record.syncedLyrics);
            if (lyrics == null || (duration > 0 && lyrics.Last().Seconds > duration + 3)) continue;
            var sung = lyrics.Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();
            if (sung.Count == 0) continue;
            if (japaneseOriginal && LatinSubstitute(sung)) continue;
            if (best == null) bestDelta = delta;
            double span = sung.Last().Seconds - sung[0].Seconds;
            double score = Math.Min(1, span / Math.Max(1, duration)) * 60 +
                Math.Min(20, sung.Count) + 20 * TimedShare(lyrics) - delta;
            bool readingOnly = ReadingOnly(lyrics);
            if (best != null && (bestReading == readingOnly ? score <= bestScore : readingOnly)) continue;
            bestReading = readingOnly;
            foreach (var row in lyrics) row.RecordingLength = match.Record.duration;
            best = lyrics;
            bestScore = score;
            sameAlbum = match.SameAlbum;
            sameArtist = match.SameArtist;
        }
        return best;
    }

    public sealed class Record
    {
        public string trackName { get; set; }
        public string artistName { get; set; }
        public string albumName { get; set; }
        public double duration { get; set; }
        public bool instrumental { get; set; }
        public string syncedLyrics { get; set; }
    }

    internal static List<Line> Parse(string lyrics)
    {
        int offset = 0;
        Match adjustment = OffsetTag.Match(lyrics);
        if (adjustment.Success) int.TryParse(adjustment.Groups[1].Value, out offset);
        var result = new List<Line>();
        foreach (string entry in lyrics.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            MatchCollection tags = TimeTag.Matches(entry);
            if (tags.Count == 0) continue;
            Match last = tags[tags.Count - 1];
            string raw = entry.Substring(last.Index + last.Length).Replace("\u200b", "").Replace("\ufeff", "");
            string text = WordTag.Replace(raw, "").Trim();
            Word[] words = EnhancedWords(raw, TagTime(tags[0]), text);
            foreach (Match tag in tags)
            {
                double origin = TagTime(tag) + offset / 1000.0;
                result.Add(new Line { Seconds = Math.Max(0, origin), Text = text, Words = ShiftWords(words, origin) });
            }
        }
        if (!result.Any(line => line.Text.Length > 0)) return null;
        // When timestamps collide, a trailing empty marker must not hide a sung line.
        return result.GroupBy(line => line.Seconds)
            .Select(group => group.LastOrDefault(line => line.Text.Length > 0) ?? group.First())
            .OrderBy(line => line.Seconds).ToList();
    }

    internal static int FindLine(List<Line> lines, double position)
    {
        int low = 0, high = lines.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (lines[middle].Seconds <= position) low = middle + 1;
            else high = middle;
        }
        return low - 1;
    }

    internal static int DisplayIndex(List<Line> lyrics, double position, double duration, int clean = 0)
    {
        if (duration > 0 && position >= duration) return Hidden;
        int firstLyric = lyrics.FindIndex(entry => entry.Text.Length > 0);
        if (firstLyric < 0) return Hidden;
        int current = FindLine(lyrics, position);
        if (current >= firstLyric && lyrics[current].Text.Length != 0 &&
            position < VisibleUntil(lyrics, current, duration)) return current;
        if (clean == 0) return current < firstLyric ? Intro : Hidden;
        if (clean > 1)
        {
            int next = FindLine(lyrics, position + (clean - 1) * .5);
            if (next > current && lyrics[next].Text.Length > 0)
            {
                while (next > current + 1 && lyrics[next - 1].Text.Length > 0) next--;
                return next;
            }
        }
        return Hidden;
    }

    // A line timestamp marks its start, not a fixed singing duration. Some ballads
    // have consecutive 12–15 second phrases. Respect explicit breaks and only
    // infer a break for a gap substantially longer than the nearby vocal pace.
    internal static double VisibleUntil(List<Line> lines, int i, double duration)
    {
        Line line = lines[i];
        bool last = i + 1 == lines.Count;
        double end = last ? duration : lines[i + 1].Seconds;
        if (last && duration <= 0) return double.PositiveInfinity;
        double gap = end - line.Seconds;
        if (gap < 16 || (!last && lines[i + 1].Text.Length == 0)) return end;

        if (line.Words != null)
        {
            Word final = line.Words[line.Words.Length - 1];
            double sung = final.End > final.Start ? final.End : final.Start + 2;
            return Math.Min(end, Math.Max(line.Seconds + 6, sung + 0.75));
        }
        double hold = 6;
        for (int j = Math.Max(0, i - 2); j <= i + 2 && j + 1 < lines.Count; j++)
        {
            if (j == i || lines[j].Text.Length == 0) continue;
            double span = lines[j + 1].Seconds - lines[j].Seconds;
            if (span > 0 && span < 16) hold = Math.Max(hold, span);
        }
        if (gap < hold * 1.55) return end;
        return line.Seconds + hold;
    }

    internal Bitmap Render(Size size, float textScale)
    {
        return RenderForProfile(size, textScale, RowCount, false, false, null, Centered);
    }

    internal Bitmap RenderForProfile(Size size, float textScale, int count, bool hideTranslation,
        bool hideReading, string font, bool centered)
    {
        bool original = Centered;
        try
        {
            Centered = centered;
            return RenderVisible(size, textScale, count, hideTranslation, hideReading, font ?? lyricFont);
        }
        finally { Centered = original; }
    }

    private Bitmap RenderVisible(Size size, float textScale, int count, bool hideTranslation, bool hideReading, string family)
    {
        if (index == Hidden)
        {
            if (Countdown == 0 || !playing || Lines == null) return null;
            return RenderRows(size, new[] { new string('●', 4 - Countdown) + new string('○', Countdown - 1) },
                textScale * 0.7f, false, family);
        }
        if (index == Intro) return RenderRows(size, new[] { japaneseSong ? title : Traditional(title), japaneseSong ? artist : Traditional(artist) }, textScale, true, family);

        Line line = Lines[index];
        int center = count / 2;
        var text = new string[count];
        for (int i = 0; i < text.Length; i++) text[i] = "";
        text[center] = line.Display;
        // Neighbours appear only while each one stays on screen until the next starts,
        // so an instrumental break hides everything beyond it.
        for (int k = 1; k <= center; k++)
        {
            int previous = index - k;
            if (previous < 0 || VisibleUntil(Lines, previous, latestTrack.Length) < Lines[previous + 1].Seconds) break;
            text[center - k] = Lines[previous].Display;
        }
        for (int k = 1; k <= center; k++)
        {
            int next = index + k;
            if (next >= Lines.Count || VisibleUntil(Lines, next - 1, latestTrack.Length) < Lines[next].Seconds) break;
            text[center + k] = Lines[next].Display;
        }
        // Without real word timing the sweep is only a guess, so it is optional.
        bool sweep = Karaoke && (line.Words != null || EstimateKaraoke);
        return RenderRows(size, text, textScale, false, family, hideTranslation ? null : CurrentTranslation,
            sweep ? line : null, hideReading ? null : CurrentReading);
    }

    internal int HighlightDelay(KaraokeMask mask, DateTimeOffset now, bool game)
    {
        if (latestTrack == null || !playing) return 150;
        return mask.HighlightDelay(LyricPosition(latestTrack, now), latestTrack.Rate, game);
    }

    internal bool AdvanceHighlight(Bitmap frame, DateTimeOffset now)
    {
        if (!Karaoke || index < 0 || latestTrack == null || !playing || frame == null) return false;
        var mask = frame.Tag as KaraokeMask;
        return mask != null && mask.Line == Lines[index] && mask.Advance(frame, LyricPosition(latestTrack, now));
    }

    // Settings-only layout. Keep the real primary renderer, including wrap,
    // KTV and translation, without changing RowCount or playback state.
    internal bool HasPreviewLine { get { return Lines != null && index >= 0 && index < Lines.Count; } }
    internal string PreviewNext
    {
        get
        {
            if (!HasPreviewLine) return "The tide is turning";
            return index + 1 < Lines.Count && VisibleUntil(Lines, index, latestTrack.Length) >= Lines[index + 1].Seconds
                ? Lines[index + 1].Display : "";
        }
    }
    internal Bitmap RenderMiniature(Size size, float scale)
    {
        if (!HasPreviewLine)
            return RenderRows(size, new[] { "Morning by the sea" }, scale, false, LatinFont,
                Translation == OriginalOnly ? null : "海邊的清晨");
        Line line = Lines[index];
        return RenderRows(size, new[] { line.Display }, scale, false, lyricFont, CurrentTranslation,
            Karaoke && (line.Words != null || EstimateKaraoke) ? line : null, CurrentReading);
    }

    internal Bitmap RenderPreview(Size size, float textScale)
    {
        var sample = new[] { "前兩句歌詞", "音樂開始播放", "歌詞會顯示在這裡", "下一句接著出現", "再下一句歌詞" };
        var rows = sample.Skip(2 - RowCount / 2).Take(RowCount).ToArray();
        return RenderRows(size, rows, textScale, false, ChineseFont,
            Translation == OriginalOnly ? null : "繁中譯文會跟著目前這句");
    }

    internal static string ChooseFont(string text)
    {
        int kana = 0, hangul = 0, han = 0;
        foreach (char character in text)
        {
            if ((character >= '\u3041' && character <= '\u30ff') ||
                (character >= '\uff66' && character <= '\uff9f')) kana++;
            else if ((character >= '\uac00' && character <= '\ud7af') ||
                (character >= '\u1100' && character <= '\u11ff')) hangul++;
            else if ((character >= '\u3400' && character <= '\u9fff') ||
                (character >= '\uf900' && character <= '\ufaff')) han++;
        }
        if (kana > 0 && kana >= hangul) return JapaneseFont;
        if (hangul > 0) return "Malgun Gothic";
        return han > 0 ? ChineseFont : LatinFont;
    }

    private static string ResolveFont(string preferred, string alternative)
    {
        using (var font = new Font(preferred, 12, FontStyle.Regular, GraphicsUnit.Pixel))
            return font.Name == preferred ? preferred : alternative;
    }

    private Bitmap RenderRows(Size size, string[] text, float textScale, bool intro, string family,
        string translation = null, Line active = null, string reading = null)
    {
        // Lyrics use 1, 3 or 5 rows with the current line in the middle.
        int count = intro ? 2 : text.Length, center = count / 2;
        bool single = !intro && count == 1;
        bool bilingual = !string.IsNullOrWhiteSpace(translation) || !string.IsNullOrWhiteSpace(reading);
        if (translation != null && translation.Length > 1024)
            translation = translation.Substring(0, char.IsHighSurrogate(translation[1023]) ? 1023 : 1024) + "…";
        // Bound work on very long imported lines. Always leave the active row
        // readable even if one of its neighbours would otherwise shrink it to zero.
        for (int i = 0; i < text.Length; i++)
            if (text[i].Length > 1024)
            {
                int limit = char.IsHighSurrogate(text[i][1023]) ? 1023 : 1024;
                text[i] = text[i].Substring(0, limit) + "…";
            }
        int requested = (int)Math.Round(Math.Max(16, Math.Min(32, size.Height / 12f)) * 1.25f * textScale);
        int minimum = Math.Min(requested, 12);
        // Stop shrinking a long current line at a readable size and wrap it
        // onto a second row instead of drawing one tiny strip across the window.
        int floor = Math.Min(requested, Math.Max(minimum, (int)Math.Round(requested * 0.72)));
        bool wrap = false;
        const FontStyle weight = FontStyle.Bold;
        using (var measuring = new Bitmap(1, 1))
        using (var measure = Graphics.FromImage(measuring))
        using (var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = Centered ? StringAlignment.Center : StringAlignment.Near,
            FormatFlags = intro ? 0 : StringFormatFlags.NoWrap,
            Trimming = StringTrimming.None,
        })
        using (var clipped = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = Centered ? StringAlignment.Center : StringAlignment.Near,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter,
        })
        {
            measure.TextRenderingHint = TextRenderingHint.AntiAlias;
            float room = size.Width - 20;
            for (int pixels = requested; pixels > 0;)
            {
                using (var primary = new Font(family, pixels, weight, GraphicsUnit.Pixel))
                using (var context = intro || single ? null : new Font(family, Math.Max(1, (int)Math.Round(pixels * 2.0 / 3)),
                    weight, GraphicsUnit.Pixel))
                using (var secondary = intro || bilingual ? new Font(intro ? family : ChineseFont, Math.Max(1, (int)Math.Round(pixels * (intro ? 0.78 : LayerScale[Presentation[3]]))),
                    weight, GraphicsUnit.Pixel) : null)
                using (var phonetic = string.IsNullOrWhiteSpace(reading) ? null : new Font(LatinFont,
                    Math.Max(1, (int)Math.Round(pixels * LayerScale[Presentation[0]])), weight, GraphicsUnit.Pixel))
                {
                    float longest = 0, originalWidth = 0;
                    string[] rows = null, translated = null, pronunciation = null;
                    if (intro)
                    {
                        longest = Math.Max(measure.MeasureString(text[0], primary, PointF.Empty, format).Width,
                            measure.MeasureString(text[1], secondary, PointF.Empty, format).Width);
                    }
                    else
                    {
                        rows = Wrapped(text[center], primary, measure, format, wrap, room, ref longest);
                        originalWidth = longest;
                        if (bilingual)
                        {
                            var extraRows = new List<string>();
                            if (phonetic != null)
                                pronunciation = Wrapped(reading, phonetic, measure, format, wrap, room, ref longest);
                            if (!string.IsNullOrWhiteSpace(translation))
                                extraRows.AddRange(Wrapped(translation, secondary, measure, format, wrap, room, ref longest));
                            translated = extraRows.ToArray();
                        }
                        // Neighbours never force the current line smaller. They are elided instead.
                        for (int i = 0; i < text.Length; i++)
                            if (i != center)
                                longest = Math.Max(longest, Math.Min(room,
                                    measure.MeasureString(text[i], context, PointF.Empty, format).Width));
                    }
                    int width = (int)Math.Ceiling(longest) + 12;
                    float lineHeight = primary.GetHeight(measure);
                    int slot = (int)Math.Ceiling(lineHeight * Leading(0, 1.55));
                    int titleHeight = 0, artistHeight = 0, artistTop = 0;
                    int step = (int)Math.Ceiling(lineHeight * Leading(0, 1.08));
                    int wrapExtra = rows != null ? step * (rows.Length - 1) : 0;
                    int translationStep = bilingual ? (int)Math.Ceiling(secondary.GetHeight(measure) * Leading(2, 1.12)) : 0;
                    int readingStep = phonetic == null ? 0 : (int)Math.Ceiling(phonetic.GetHeight(measure) * Leading(1, 1.12));
                    int readingHeight = pronunciation == null ? 0 : readingStep * pronunciation.Length;
                    int gap = readingHeight > 0 && translated.Length > 0 ? Math.Max(2, pixels / 10) : 0;
                    int extra = wrapExtra + readingHeight + gap + (bilingual ? translationStep * translated.Length : 0);
                    int height = slot * count + extra;
                    if (intro)
                    {
                        width = Math.Min(width, size.Width - 8);
                        var layout = new SizeF(width - 12, 32767);
                        titleHeight = (int)Math.Ceiling(measure.MeasureString(text[0], primary, layout, format).Height);
                        artistHeight = (int)Math.Ceiling(measure.MeasureString(text[1], secondary, layout, format).Height);
                        artistTop = 3 + titleHeight + 5;
                        height = artistTop + artistHeight + 6;
                    }
                    bool wide = width > size.Width - 8;
                    bool trim = !intro && pixels == minimum && wide;
                    if (trim)
                    {
                        width = size.Width - 8;
                        wide = false;
                    }
                    if (wide || height > size.Height - 8)
                    {
                        if (!intro && !wrap && wide && (pixels <= floor || bilingual && pixels <= requested * 0.9))
                        {
                            wrap = true;
                            pixels = requested;
                            continue;
                        }
                        double fit = Math.Min((size.Width - 8.0) / width, (size.Height - 8.0) / height);
                        int fitted = Math.Min(pixels - 1, (int)(pixels * fit));
                        if (intro) pixels--;
                        else if (!wrap && wide && pixels > floor) pixels = Math.Max(bilingual ? Math.Max(floor, (int)(requested * 0.9)) : floor, fitted);
                        else pixels = pixels > minimum ? Math.Max(minimum, fitted) : fitted;
                        continue;
                    }
                    var frame = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                    if (!intro)
                    {
                        int w = Math.Min(width, (int)Math.Ceiling(originalWidth) + 12);
                        int inset = Math.Max(0, (int)Math.Round((slot - lineHeight) / 2) - 2);
                        var plate = new Rectangle(Centered ? (width - w) / 2 : 0, center * slot + inset,
                            w, slot + wrapExtra - inset * 2 - (bilingual ? 2 : 0));
                        LyricsFrame.SetRows(frame, slot, primary.Size, single ? primary.Size : context.Size, Centered, count, plate);
                    }
                    var bands = new List<Rectangle>();
                    var readingBands = new List<Rectangle>();
                    using (var graphics = Graphics.FromImage(frame))
                    using (var dim = new SolidBrush(Color.FromArgb(intro ? 190 : 158, Color.White)))
                    using (var far = new SolidBrush(Color.FromArgb(105, Color.White)))
                    using (var roman = new SolidBrush(Color.FromArgb(LayerAlpha[Presentation[2]], CaptionInk.ColorOf(LayerColors[Presentation[1]]))))
                    using (var soft = new SolidBrush(Color.FromArgb(LayerAlpha[Presentation[5]], CaptionInk.ColorOf(LayerColors[Presentation[4]]))))
                    {
                        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
                        if (intro)
                        {
                            graphics.DrawString(text[0], primary, Brushes.White, new RectangleF(6, 3, width - 12,
                                titleHeight + 1), format);
                            graphics.DrawString(text[1], secondary, dim, new RectangleF(6, artistTop, width - 12,
                                artistHeight + 1), format);
                        }
                        else
                        {
                            for (int i = 0; i < text.Length; i++)
                            {
                                Font font = i == center ? primary : context;
                                Brush brush = i == center ? Brushes.White : Math.Abs(i - center) == 1 ? dim : far;
                                int padding = (int)Math.Round((slot - font.GetHeight(graphics)) / 2);
                                int top = i * slot + padding + (i > center ? extra : 0);
                                if (i != center)
                                {
                                    DrawFitted(graphics, text[i], font, brush, top, slot - padding, width, format, clipped, trim);
                                    continue;
                                }
                                int rowTop = center * slot;
                                for (int r = 0; r < rows.Length; r++)
                                {
                                    DrawFitted(graphics, rows[r], font, brush, top + r * step, slot - padding,
                                        width, format, clipped, trim);
                                    // Each visual row gets its own sweep band, clear of the next row and the translation.
                                    int bandTop = r == 0 ? rowTop : top + r * step;
                                    int bandBottom = r + 1 < rows.Length ? top + (r + 1) * step :
                                        rowTop + wrapExtra + (bilingual ? slot - padding : slot);
                                    bandBottom = Math.Min(bandBottom, height);
                                    bands.Add(new Rectangle(0, bandTop, width, Math.Max(1, bandBottom - bandTop)));
                                }
                                if (bilingual)
                                {
                                    int below = top + wrapExtra + slot - padding * 2 + 2;
                                    if (pronunciation != null)
                                    {
                                        foreach (string phrase in pronunciation)
                                        {
                                            DrawFitted(graphics, phrase, phonetic, roman, below, readingStep, width, format, clipped, trim);
                                            readingBands.Add(new Rectangle(0, below, width, Math.Min(height - below, readingStep)));
                                            below += readingStep;
                                        }
                                        below += gap;
                                    }
                                    for (int r = 0; r < translated.Length; r++)
                                        DrawFitted(graphics, translated[r], secondary, soft, below + r * translationStep,
                                            translationStep + padding, width, format, clipped, trim);
                                }
                            }
                        }
                    }
                    if (active != null && !trim && active.Text.Length <= 1024 && bands.Count > 0)
                    {
                        double end = VisibleUntil(Lines, index, latestTrack.Length);
                        int[] breaks = rows.Length > 1 ? RowBreaks(active.Display, rows) : null;
                        if (rows.Length == 1 || breaks != null)
                            KaraokeMask.Attach(frame, bands.ToArray(), breaks, active, end, measure, primary,
                                LyricPosition(latestTrack, DateTimeOffset.UtcNow));
                        var mask = frame.Tag as KaraokeMask;
                        if (mask != null && pronunciation != null && Presentation[8] == 1)
                            mask.AttachReading(frame, readingBands.ToArray(), reading, RowBreaks(reading, pronunciation),
                                measure, phonetic, LyricPosition(latestTrack, DateTimeOffset.UtcNow), LayerColors[Presentation[1]]);
                    }
                    return frame;
                }
            }
        }
        return null;
    }

    // One row when it fits or wrapping is off, otherwise two balanced rows.
    private static string[] Wrapped(string value, Font font, Graphics measure, StringFormat format, bool wrap,
        float room, ref float longest)
    {
        float width = measure.MeasureString(value, font, PointF.Empty, format).Width;
        string[] rows = null;
        if (wrap && width > room)
        {
            // For mixed scripts, a character midpoint can leave most of the ink on one side.
            int low = 0, high = value.Length;
            while (high - low > 1)
            {
                int mid = (low + high) / 2;
                int at = char.IsLowSurrogate(value[mid]) ? mid - 1 : mid;
                float left = measure.MeasureString(value.Substring(0, at), font, PointF.Empty, format).Width;
                if (left < width / 2) low = mid;
                else high = mid;
            }
            rows = LineWrap.Split(value, high);
        }
        if (rows == null)
        {
            longest = Math.Max(longest, width);
            return new[] { value };
        }
        foreach (string row in rows)
            longest = Math.Max(longest, measure.MeasureString(row, font, PointF.Empty, format).Width);
        return rows;
    }

    private void DrawFitted(Graphics graphics, string value, Font font, Brush brush, int top, int height, int width,
        StringFormat format, StringFormat clipped, bool trim)
    {
        if (trim || graphics.MeasureString(value, font, PointF.Empty, format).Width > width - 12)
            graphics.DrawString(value, font, brush, new RectangleF(6, top, width - 12, height), clipped);
        else graphics.DrawString(value, font, brush, new PointF(Centered ? width / 2f : 6, top), format);
    }

    // Locate where each wrapped row starts in the original line for the sweep.
    internal static int[] RowBreaks(string text, string[] rows)
    {
        var breaks = new int[rows.Length - 1];
        int at = 0;
        for (int r = 0; r < rows.Length; r++)
        {
            int found = text.IndexOf(rows[r], at, StringComparison.Ordinal);
            if (found < 0 || (r == 0 && found != 0)) return null;
            if (r > 0) breaks[r - 1] = found;
            at = found + rows[r].Length;
        }
        return breaks;
    }
}
