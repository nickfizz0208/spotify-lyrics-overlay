using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Control;

// Windows media sessions the overlay follows, and the playback keys it sends back.
internal sealed partial class SyncedLyrics
{
    internal const int NoPlayer = -1, SpotifyPlayer = 0, YouTubeMusicPlayer = 1, BrowserPlayer = 2;
    internal const int PreviousTrack = 0, TogglePlayback = 1, NextTrack = 2;
    // The installed YouTube Music web app reports its own session, observed on
    // Windows 11 as "Chrome._crx_cinhimbnkkghhklpknlkffjgod". Match the stable
    // prefix so other Chromium browsers with the same app id also qualify.
    private const string YouTubeMusicApp = "_crx_cinhimbnkk";
    private static readonly string[] Browsers = { "chrome", "msedge", "brave", "opera", "vivaldi", "firefox", "arc" };
    private static readonly Regex VideoTag = new Regex(
        @"\s*[\(\[（【「『]\s*[^\)\]）】」』]*?(?:official|music\s*video|lyrics?\s*video|lyrics?|visuali[sz]er|audio|" +
        @"\bm/?v\b|\bhd\b|\bhq\b|\b4k\b|官方|完整版|高音質|高畫質|歌詞|動態歌詞|中字|字幕)[^\)\]）】」』]*[\)\]）】」』]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VideoTail = new Regex(
        @"\s*(?:[|｜]\s*[^|｜]*(?:official|\bm/?v\b|music\s*video|官方)[^|｜]*|-\s*YouTube(?:\s*Music)?|\bOfficial\s+(?:Music\s+)?Video)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TopicChannel = new Regex(@"\s*-\s*Topic\s*$|\s*VEVO\s*$|\s*Official\s*$|\s*官方(?:頻道)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Off by default: an ordinary browser tab may be any video, not a song.
    internal bool IncludeBrowsers;
    // Optional: fade the lyrics out while a browser tab plays a video next to the music.
    internal bool HideDuringVideo;
    private volatile bool videoSeen;
    private bool videoPlaying;
    internal bool Suppressed { get { return HideDuringVideo && videoPlaying; } }

    // A playing browser session that is not the one whose lyrics are shown.
    // Installed music apps such as the YouTube Music PWA never count as video.
    internal static bool IsCompetingVideo(string app, bool playing, string followed)
    {
        return playing && !string.Equals(app, followed, StringComparison.Ordinal) &&
            PlayerKind(app, true) == BrowserPlayer;
    }

    internal void SetVideoPlaying(bool value)
    {
        if (videoPlaying == value) return;
        videoPlaying = value;
        Notify();
    }
    private volatile string followedApp;
    private volatile string pinnedApp;
    internal volatile int PlayerMode;
    internal bool SetPlayerMode(int mode)
    {
        string app = followedApp;
        if (mode == 3 && string.IsNullOrEmpty(app)) return false;
        pinnedApp = mode == 3 ? app : null;
        PlayerMode = mode;
        Resync();
        return true;
    }

    internal static bool AllowedPlayer(int mode, string pinned, int kind, string app)
    {
        return mode == 0 || (mode == 1 && kind == SpotifyPlayer) ||
            (mode == 2 && kind == YouTubeMusicPlayer) ||
            (mode == 3 && !string.IsNullOrEmpty(pinned) && app == pinned);
    }
    internal int Player { get { return latestTrack == null ? NoPlayer : latestTrack.Player; } }
    internal static readonly string[] PlayerNames = { "Spotify", "YouTube Music", "瀏覽器" };

    internal static int PlayerKind(string app, bool browsers)
    {
        if (string.IsNullOrEmpty(app)) return NoPlayer;
        if (app.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0) return SpotifyPlayer;
        // The YouTube Music PWA, and desktop clients such as th-ch/youtube-music.
        if (app.IndexOf(YouTubeMusicApp, StringComparison.OrdinalIgnoreCase) >= 0 ||
            app.IndexOf("youtube-music", StringComparison.OrdinalIgnoreCase) >= 0 ||
            app.IndexOf("youtubemusic", StringComparison.OrdinalIgnoreCase) >= 0 ||
            app.IndexOf("th-ch.", StringComparison.OrdinalIgnoreCase) >= 0) return YouTubeMusicPlayer;
        if (!browsers) return NoPlayer;
        foreach (string browser in Browsers)
            if (app.IndexOf(browser, StringComparison.OrdinalIgnoreCase) >= 0) return BrowserPlayer;
        return NoPlayer;
    }

    // Spotify metadata is used verbatim to keep existing cache and LRC keys.
    // Video players often decorate the title, which defeats the lyric search.
    internal static void CleanMetadata(int player, ref string title, ref string artist)
    {
        if (player == SpotifyPlayer) return;
        string cleanArtist = TopicChannel.Replace(artist, "").Trim();
        if (cleanArtist.Length > 0) artist = cleanArtist;
        string cleanTitle = VideoTail.Replace(VideoTag.Replace(title, ""), "").Trim();
        // "Artist - Song" uploads: drop the prefix only when it names the same artist.
        int dash = cleanTitle.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && Comparable(cleanTitle.Substring(0, dash)) == Comparable(artist) && Comparable(artist).Length > 0)
            cleanTitle = cleanTitle.Substring(dash + 3).Trim();
        if (cleanTitle.Length > 0) title = cleanTitle;
    }

    private static string Comparable(string value)
    {
        return MetadataPunctuation.Replace(value, "").ToLowerInvariant();
    }

    // Higher wins; ties keep Windows' order. A playing session beats a paused
    // one, and a dedicated player beats a browser tab, so a video in another
    // tab cannot take over the YouTube Music app or Spotify.
    internal static int SessionRank(int player, bool playing, bool preferred)
    {
        if (preferred) return 4;
        return (playing ? 2 : 0) + (player == BrowserPlayer ? 0 : 1);
    }

    // Commands go to the session already shown; reads follow the ranking above.
    private static GlobalSystemMediaTransportControlsSession SelectSession(
        GlobalSystemMediaTransportControlsSessionManager sessions, bool browsers, string preferred,
        out GlobalSystemMediaTransportControlsSessionPlaybackInfo playback, out int player,
        Action<string> playingBrowser = null, int mode = 0, string pinned = null, string current = null)
    {
        GlobalSystemMediaTransportControlsSession session = null;
        playback = null;
        player = NoPlayer;
        int best = -1;
        foreach (var candidate in sessions.GetSessions())
        {
            string app = candidate.SourceAppUserModelId;
            int kind = PlayerKind(app, browsers || playingBrowser != null);
            bool browser = playingBrowser != null && kind == BrowserPlayer;
            if (!browsers && browser) kind = NoPlayer;
            if (kind == NoPlayer && !browser) continue;
            var info = candidate.GetPlaybackInfo();
            if (info == null || info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed ||
                info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped) continue;
            bool active = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (browser && active) playingBrowser(app);
            if (kind == NoPlayer || !AllowedPlayer(mode, pinned, kind, app)) continue;
            int rank = 2 * SessionRank(kind, active, preferred != null && app == preferred) + (app == current ? 1 : 0);
            if (rank <= best) continue;
            best = rank;
            session = candidate;
            playback = info;
            player = kind;
        }
        return session;
    }

    private readonly object watchLock = new object();
    private GlobalSystemMediaTransportControlsSession watched;
    private volatile SynchronizationContext mediaContext;
    private int wakePosted;
    internal Action MediaWake;

    // Subscription is an optimization. Disconnected sessions still use polling.
    private void Watch(GlobalSystemMediaTransportControlsSession session)
    {
        lock (watchLock)
        {
            if (stopped || watched == session) return;
            if (watched != null)
            {
                try { watched.MediaPropertiesChanged -= MetadataChanged; }
                catch (COMException) { }
                catch (InvalidOperationException) { }
                catch (UnauthorizedAccessException) { }
                try { watched.PlaybackInfoChanged -= PlaybackChanged; }
                catch (COMException) { }
                catch (InvalidOperationException) { }
                catch (UnauthorizedAccessException) { }
                watched = null;
            }
            if (session == null) return;
            try
            {
                session.MediaPropertiesChanged += MetadataChanged;
                watched = session;
                session.PlaybackInfoChanged += PlaybackChanged;
            }
            catch (COMException) { }
            catch (InvalidOperationException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void PlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        // Playback and metadata often arrive together. Share one posted wake.
        MetadataChanged(sender, null);
    }

    private void MetadataChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        var context = mediaContext;
        if (context == null || Interlocked.Exchange(ref wakePosted, 1) != 0) return;
        try
        {
            context.Post(delegate
            {
                Interlocked.Exchange(ref wakePosted, 0);
                if (stopped || unavailable || MediaWake == null || sender != watched) return;
                retryMetadataUntil = DateTimeOffset.UtcNow.AddMilliseconds(420);
                artworkRevision++;
                cardMetadataPending = true;
                metadataPending = true;
                nextRead = DateTime.MinValue;
                MediaWake();
            }, null);
        }
        catch (InvalidOperationException) { Interlocked.Exchange(ref wakePosted, 0); }
    }

    internal void StopReading()
    {
        lock (watchLock)
        {
            Watch(null);
            stopped = true;
            DropPreload();
            mediaContext = null;
            MediaWake = null;
        }
        CancelLookup();
    }

    private volatile int artworkRevision;
    private bool cardMetadataPending;
    internal Track CardTrack { get { return metadataPending || cardMetadataPending ? null : latestTrack; } }
    internal bool CardTrackPending { get { return timeline.Waiting || DateTimeOffset.UtcNow < retryMetadataUntil; } }
    internal volatile bool WantArtwork;

    private static Func<System.Drawing.Bitmap> Artwork(GlobalSystemMediaTransportControlsSessionMediaProperties properties)
    {
        try
        {
            var thumbnail = properties.Thumbnail;
            if (thumbnail == null) return null;
            return delegate
            {
                using (var input = Await(thumbnail.OpenReadAsync()))
                {
                    if (input.Size == 0 || input.Size > 4194304) return null;
                    var bytes = new byte[(int)input.Size];
                    using (var reader = new Windows.Storage.Streams.DataReader(input))
                    {
                        if (Await<uint>(reader.LoadAsync((uint)bytes.Length)) != bytes.Length) return null;
                        reader.ReadBytes(bytes);
                    }
                    using (var stream = new System.IO.MemoryStream(bytes))
                    using (var image = System.Drawing.Image.FromStream(stream))
                        return new System.Drawing.Bitmap(image, 160, 160);
                }
            };
        }
        catch (Exception) { return null; }
    }

    private Track ReadPlayer()
    {
        if (manager == null) manager = Await(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
        GlobalSystemMediaTransportControlsSessionPlaybackInfo playback;
        int player;
        // Observe competing video during ranking, using the same playback
        // snapshot. Two distinct active browsers always imply a competitor.
        string firstBrowser = null;
        bool multiple = false;
        var session = SelectSession(manager, IncludeBrowsers, null, out playback, out player, app =>
        {
            if (firstBrowser == null) firstBrowser = app;
            else if (app != firstBrowser) multiple = true;
        }, PlayerMode, pinnedApp, followedApp);
        Watch(session);
        string followed = session == null ? null : session.SourceAppUserModelId;
        videoSeen = multiple || (firstBrowser != null && IsCompetingVideo(firstBrowser, true, followed));
        if (session == null) { followedApp = null; return null; }
        var properties = Await(session.TryGetMediaPropertiesAsync());
        var timeline = session.GetTimelineProperties();
        if (properties == null || timeline == null || string.IsNullOrWhiteSpace(properties.Title) ||
            string.IsNullOrWhiteSpace(properties.Artist)) return null;
        followedApp = followed;
        string title = properties.Title.Trim(), artist = properties.Artist.Trim();
        CleanMetadata(player, ref title, ref artist);
        double duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
        var song = new Track
        {
            AudioApp = WantArtwork && player == SpotifyPlayer ? followed : null,
            ArtworkRevision = artworkRevision,
            ArtworkSession = WantArtwork ? session : null,
            Artwork = WantArtwork ? Artwork(properties) : null,
            Title = title, Artist = artist,
            Album = (properties.AlbumTitle ?? "").Trim(),
            Position = Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds),
            Duration = duration > 0 && duration < 86400 ? duration : 0,
            Updated = timeline.LastUpdatedTime,
            Playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            Paused = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused,
            Rate = playback.PlaybackRate.GetValueOrDefault(1),
            Player = player,
        };
        if (WantArtwork && song.Length > 0)
        {
            try
            {
                song.Seek = Range(session, playback, timeline);
                if (song.Seek != null) song.Seek.Send = target => SeekCurrent(song, session, target);
            }
            catch (Exception) { song.Seek = null; }
        }
        return song;
    }

    internal sealed class SeekRange
    {
        internal object Session;
        internal long Start, End, Min, Max;
        internal Func<long, bool> Send;
        internal double Clamp(double fraction)
        {
            return Math.Max((Min - Start) / (double)(End - Start),
                Math.Min((Max - Start) / (double)(End - Start), fraction));
        }
        internal long Target(double fraction)
        {
            return Math.Max(Min, Math.Min(Max, Start + (long)Math.Round(Clamp(fraction) * (End - Start))));
        }
    }

    private static SeekRange Range(GlobalSystemMediaTransportControlsSession session,
        GlobalSystemMediaTransportControlsSessionPlaybackInfo playback,
        GlobalSystemMediaTransportControlsSessionTimelineProperties timeline)
    {
        if (playback == null || playback.Controls == null || !playback.Controls.IsPlaybackPositionEnabled) return null;
        long start = timeline.StartTime.Ticks, end = timeline.EndTime.Ticks;
        long min = Math.Max(start, timeline.MinSeekTime.Ticks), max = Math.Min(end, timeline.MaxSeekTime.Ticks);
        if (max <= min || end - start <= 0 || end - start >= TimeSpan.TicksPerDay) return null;
        return new SeekRange { Session = session, Start = start, End = end, Min = min, Max = max };
    }

    private bool SeekCurrent(Track song, GlobalSystemMediaTransportControlsSession session, long target)
    {
        if (session != watched) return false;
        var properties = Await(session.TryGetMediaPropertiesAsync());
        if (properties == null) return false;
        string title = (properties.Title ?? "").Trim(), artist = (properties.Artist ?? "").Trim();
        CleanMetadata(song.Player, ref title, ref artist);
        if (title != song.Title || artist != song.Artist || (properties.AlbumTitle ?? "").Trim() != song.Album) return false;
        var range = Range(session, session.GetPlaybackInfo(), session.GetTimelineProperties());
        var current = CardTrack;
        if (range == null || range.Start != song.Seek.Start || range.End != song.Seek.End ||
            current == null || current.Key != song.Key || current.Seek == null || current.Seek.Session != session ||
            session != watched || stopped || Volatile.Read(ref wakePosted) != 0) return false;
        return Await(session.TryChangePlaybackPositionAsync(Math.Max(range.Min, Math.Min(range.Max, target))));
    }

    internal async Task<bool> SeekCard(Track song, double fraction)
    {
        try
        {
            var range = song.Seek;
            return await Task.Run(() => range.Send(range.Target(fraction)));
        }
        catch (Exception) { return false; }
        finally { nextRead = DateTime.MinValue; }
    }

    // Send a transport command to the player whose lyrics are on screen.
#if ISOLATED_TESTS
    internal Func<int, Task<bool>> TestTransport { get; set; }
#endif
    internal Task<bool> SendCommand(int command) { return SendCommand(command, null); }

    internal async Task<bool> SendCommand(int command, Track cardSong)
    {
#if ISOLATED_TESTS
        if (TestTransport != null) return await TestTransport(command);
#endif
        string preferred = followedApp;
        bool browsers = IncludeBrowsers;
        bool sent;
        try
        {
            sent = await Task.Run(() =>
            {
                // Use a private manager reference; the poller may replace the shared one.
                var sessions = manager ?? Await(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                GlobalSystemMediaTransportControlsSessionPlaybackInfo playback;
                int player;
                var session = SelectSession(sessions, browsers, preferred, out playback, out player, null, PlayerMode, pinnedApp);
                if (session == null || (cardSong != null && session != cardSong.ArtworkSession)) return false;
                if (cardSong != null && command == TogglePlayback &&
                    cardSong.Playing != (playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing))
                    return false;
                IAsyncOperation<bool> result = command == PreviousTrack ? session.TrySkipPreviousAsync() :
                    command == NextTrack ? session.TrySkipNextAsync() : session.TryTogglePlayPauseAsync();
                return Await(result);
            });
        }
        catch (Exception error)
        {
            if (!(error is TimeoutException || error is UnauthorizedAccessException || error is ExternalException ||
                error is ArgumentException || error is InvalidOperationException || error is NotSupportedException ||
                error is InvalidCastException)) throw;
            return false;
        }
        // Read the new state promptly instead of waiting for the next throttle window.
        nextRead = DateTime.MinValue;
        if (sent && command != TogglePlayback)
        {
            metadataPending = pending;
            retryMetadataUntil = DateTimeOffset.UtcNow.AddMilliseconds(650);
            if (MediaWake != null) MediaWake();
        }
        return sent;
    }
}
