using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Control;

// Windows media sessions the overlay follows, and the playback keys it sends back.
internal sealed partial class SyncedLyrics
{
    internal const int NoPlayer = -1, SpotifyPlayer = 0, YouTubeMusicPlayer = 1, BrowserPlayer = 2;
    internal const int PreviousTrack = 0, TogglePlayback = 1, NextTrack = 2;
    // Chromium derives an installed web app's id from its manifest, so the
    // YouTube Music PWA keeps this id in Chrome and Edge.
    private const string YouTubeMusicApp = "cinhimbnkkaeohfgghhklpknlkffjgod";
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
    private volatile string followedApp;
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

    // Prefer the session already shown, then any playing session, then the first paused one.
    private static GlobalSystemMediaTransportControlsSession SelectSession(
        GlobalSystemMediaTransportControlsSessionManager sessions, bool browsers, string preferred,
        out GlobalSystemMediaTransportControlsSessionPlaybackInfo playback, out int player)
    {
        GlobalSystemMediaTransportControlsSession session = null;
        playback = null;
        player = NoPlayer;
        foreach (var candidate in sessions.GetSessions())
        {
            string app = candidate.SourceAppUserModelId;
            int kind = PlayerKind(app, browsers);
            if (kind == NoPlayer) continue;
            var info = candidate.GetPlaybackInfo();
            if (info == null || info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed ||
                info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped) continue;
            bool active = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (session != null && !active && app != preferred) continue;
            session = candidate;
            playback = info;
            player = kind;
            if (preferred != null && app == preferred) break;
            if (active && preferred == null) break;
        }
        return session;
    }

    private Track ReadPlayer()
    {
        if (manager == null) manager = Await(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
        GlobalSystemMediaTransportControlsSessionPlaybackInfo playback;
        int player;
        // As before, a playing session wins over a paused one.
        var session = SelectSession(manager, IncludeBrowsers, null, out playback, out player);
        if (session == null) { followedApp = null; return null; }
        var properties = Await(session.TryGetMediaPropertiesAsync());
        var timeline = session.GetTimelineProperties();
        if (properties == null || timeline == null || string.IsNullOrWhiteSpace(properties.Title) ||
            string.IsNullOrWhiteSpace(properties.Artist)) return null;
        followedApp = session.SourceAppUserModelId;
        string title = properties.Title.Trim(), artist = properties.Artist.Trim();
        CleanMetadata(player, ref title, ref artist);
        double duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
        return new Track
        {
            Title = title, Artist = artist,
            Album = (properties.AlbumTitle ?? "").Trim(),
            Position = Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds),
            Duration = duration > 0 && duration < 86400 ? duration : 0,
            Updated = timeline.LastUpdatedTime,
            Playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            Rate = playback.PlaybackRate.GetValueOrDefault(1),
            Player = player,
        };
    }

    // Send a transport command to the player whose lyrics are on screen.
    internal async Task<bool> SendCommand(int command)
    {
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
                var session = SelectSession(sessions, browsers, preferred, out playback, out player);
                if (session == null) return false;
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
        return sent;
    }
}
